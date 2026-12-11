#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

/// <summary>
/// Projects the normalized committed video window into one immutable WebVTT
/// rendition. The session video timeline is the only sequence, continuity,
/// and duration authority.
/// </summary>
internal sealed class TvGuideSubtitleSegmenter : IDisposable
{
    internal const int TrackIndex = 2;
    private const int DeletionGraceSegments = 2;
    private const long MpegTsTimestampModulus = 1L << 33;
    private static readonly byte[] EmptySegment = Encoding.UTF8.GetBytes("WEBVTT\n\n");

    private readonly string _videoPlaylistPath;
    private readonly string _subtitleDirectory;
    private readonly string _subtitlePlaylistPath;
    private readonly TvGuideHlsPlaylistTimeline _videoTimeline;
    private readonly Func<string, CancellationToken, Task<long?>> _probeFirstVideoPts;
    private readonly ILogger _logger;
    private readonly CancellationToken _sessionCancellationToken;
    private readonly long? _expectedFirstSequence;
    private readonly SemaphoreSlim _synchronization = new(1, 1);
    private readonly object _epochGate = new();
    private readonly ConcurrentDictionary<long, PublishedSegment> _publishedSegments = new();
    private CaptionEpochState? _activeEpoch;
    private CaptionEpochState? _pendingEpoch;
    private long _highestObservedSequence = -1;
    private int _disposed;

    internal TvGuideSubtitleSegmenter(
        string generationDirectory,
        Func<string, CancellationToken, Task<long?>> probeFirstVideoPts,
        ILogger logger,
        CancellationToken sessionCancellationToken,
        long? expectedFirstSequence = null,
        TvGuideHlsPlaylistTimeline? videoTimeline = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generationDirectory);
        ArgumentNullException.ThrowIfNull(probeFirstVideoPts);
        ArgumentNullException.ThrowIfNull(logger);

        _videoPlaylistPath = TvGuideHlsPlaylist.GetVariantPlaylistPath(
            generationDirectory,
            TvGuideHlsPlaylist.CleanVariantName);
        _subtitleDirectory = Path.Combine(generationDirectory, "subtitles_2");
        _subtitlePlaylistPath = Path.Combine(_subtitleDirectory, "playlist.m3u8");
        _videoTimeline = videoTimeline ?? new TvGuideHlsPlaylistTimeline();
        _probeFirstVideoPts = probeFirstVideoPts;
        _logger = logger;
        _sessionCancellationToken = sessionCancellationToken;
        _expectedFirstSequence = expectedFirstSequence;
    }

    internal string PlaylistPath => _subtitlePlaylistPath;

    internal void BeginEpoch(TvGuideCaptionEpoch epoch)
    {
        ArgumentNullException.ThrowIfNull(epoch);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_epochGate)
        {
            // Keep the current epoch active until the video playlist commits the
            // next discontinuity. This lets a final segment from the prior FFmpeg
            // process be mirrored correctly even if it appears just after the
            // process-exit synchronization. A process that emits no segment is
            // naturally skipped when its still-pending epoch is replaced.
            _pendingEpoch = new CaptionEpochState(epoch);
        }
    }

    internal async Task<bool> SynchronizeAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _sessionCancellationToken);
        await _synchronization.WaitAsync(linkedCancellation.Token).ConfigureAwait(false);
        try
        {
            if (!_videoTimeline.TryReadSnapshot(_videoPlaylistPath, out var snapshot))
            {
                return File.Exists(_subtitlePlaylistPath);
            }

            if (snapshot.Entries[^1].Sequence < _highestObservedSequence)
            {
                // A reader that raced an atomic video-playlist replacement must
                // never move the subtitle rendition's committed edge backward.
                return File.Exists(_subtitlePlaylistPath);
            }

            var hasEpoch = false;
            lock (_epochGate)
            {
                hasEpoch = _activeEpoch is not null || _pendingEpoch is not null;
            }

            if (!hasEpoch)
            {
                return File.Exists(_subtitlePlaylistPath);
            }

            Directory.CreateDirectory(_subtitleDirectory);

            foreach (var videoEntry in snapshot.Entries)
            {
                linkedCancellation.Token.ThrowIfCancellationRequested();
                if (_publishedSegments.ContainsKey(videoEntry.Sequence))
                {
                    continue;
                }

                // A sequence below the committed edge belongs to an earlier epoch
                // and may only be absent because it aged out of the retained index.
                if (videoEntry.Sequence <= _highestObservedSequence)
                {
                    continue;
                }

                var currentEpoch = ResolveEpoch(videoEntry);
                if (currentEpoch is null)
                {
                    return File.Exists(_subtitlePlaylistPath);
                }

                if (_highestObservedSequence >= 0
                    && videoEntry.Sequence != _highestObservedSequence + 1
                    && !videoEntry.DiscontinuityBefore)
                {
                    MarkTimelineLost(
                        currentEpoch,
                        "TvGuide captions missed video sequences before {Sequence}; publishing gaps until the next program epoch",
                        videoEntry.Sequence);
                }

                var segmentStart = currentEpoch.NextLocalTime;
                var segmentEnd = segmentStart + TimeSpan.FromSeconds(videoEntry.DurationSeconds);
                if (currentEpoch.FirstVideoSegmentPath is null)
                {
                    currentEpoch.FirstMediaSequence = videoEntry.Sequence;
                    currentEpoch.FirstVideoSegmentPath = Path.Combine(
                        Path.GetDirectoryName(_videoPlaylistPath)!,
                        videoEntry.SegmentName);
                    // Start the one epoch probe while the first TS file is
                    // certainly retained, without placing it on video readiness.
                    currentEpoch.TimestampTask = ProbeEpochTimestampAsync(
                        currentEpoch.FirstVideoSegmentPath);
                }

                byte[] subtitleBytes;
                try
                {
                    subtitleBytes = await RenderSegmentAsync(
                            currentEpoch,
                            segmentStart,
                            segmentEnd,
                            linkedCancellation.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogEpochFailureOnce(currentEpoch, ex, "caption segment rendering");
                    subtitleBytes = EmptySegment;
                }

                var subtitleName = $"segment_{videoEntry.Sequence.ToString(CultureInfo.InvariantCulture)}.vtt";
                var subtitlePath = Path.Combine(_subtitleDirectory, subtitleName);
                await WriteImmutableFileAsync(subtitlePath, subtitleBytes, linkedCancellation.Token)
                    .ConfigureAwait(false);
                if (!_publishedSegments.TryAdd(
                    videoEntry.Sequence,
                    new PublishedSegment(
                        videoEntry.Sequence,
                        subtitleName,
                        subtitlePath,
                        videoEntry)))
                {
                    throw new InvalidOperationException("A subtitle sequence was committed more than once.");
                }
                _highestObservedSequence = videoEntry.Sequence;
                currentEpoch.NextLocalTime = segmentEnd;
            }

            var currentEntries = snapshot.Entries
                .Where(entry => _publishedSegments.ContainsKey(entry.Sequence))
                .ToArray();
            if (currentEntries.Length != snapshot.Entries.Count)
            {
                return File.Exists(_subtitlePlaylistPath);
            }

            // Never publish a playlist whose current video window is incomplete.
            // This makes a missed old window fail closed instead of inventing
            // timeline data.
            if (currentEntries[0].Sequence != snapshot.MediaSequence)
            {
                return File.Exists(_subtitlePlaylistPath);
            }

            // A subtitle-only history changes the rendition's continuity
            // counter when an old discontinuity has already rolled out of the
            // video window. hls.js then waits for an init PTS for a continuity
            // context the main rendition no longer has and stops processing
            // WebVTT fragments. Project this exact stable snapshot after the
            // shared session ledger repairs FFmpeg's rolled-out sequence.
            var projectedEntries = currentEntries
                .Select(entry => _publishedSegments[entry.Sequence])
                .ToArray();

            var playlist = BuildPlaylist(
                snapshot.TargetDuration,
                snapshot.DiscontinuitySequence,
                projectedEntries);
            await WriteAtomicFileAsync(_subtitlePlaylistPath, playlist, linkedCancellation.Token)
                .ConfigureAwait(false);
            DeleteExpiredSegments(snapshot.MediaSequence);
            return true;
        }
        finally
        {
            _synchronization.Release();
        }
    }

    private CaptionEpochState? ResolveEpoch(TvGuideHlsPlaylistEntry videoEntry)
    {
        lock (_epochGate)
        {
            if (_activeEpoch is null)
            {
                _activeEpoch = _pendingEpoch;
                _pendingEpoch = null;
                if (_activeEpoch is not null
                    && _expectedFirstSequence is long expectedFirstSequence
                    && videoEntry.Sequence != expectedFirstSequence)
                {
                    MarkTimelineLost(
                        _activeEpoch,
                        "TvGuide captions first observed video sequence {Sequence} after the epoch origin was lost; publishing gaps until the next program epoch",
                        videoEntry.Sequence);
                }

                return _activeEpoch;
            }

            if (!videoEntry.DiscontinuityBefore)
            {
                return _activeEpoch;
            }

            if (_pendingEpoch is null)
            {
                MarkTimelineLost(
                    _activeEpoch,
                    "TvGuide captions observed an unbound video discontinuity at sequence {Sequence}; publishing gaps until the next program epoch",
                    videoEntry.Sequence);
                return _activeEpoch;
            }

            _activeEpoch = _pendingEpoch;
            _pendingEpoch = null;
            return _activeEpoch;
        }
    }

    private void MarkTimelineLost(CaptionEpochState epoch, string message, long sequence)
    {
        epoch.TimelineLost = true;
        if (epoch.TimelineLossLogged)
        {
            return;
        }

        epoch.TimelineLossLogged = true;
        _logger.LogWarning(message, sequence);
    }

    internal bool TryGetPlaylistPath(out string path)
    {
        path = _subtitlePlaylistPath;
        return File.Exists(path);
    }

    internal bool TryGetSegmentPath(long sequence, out string path)
    {
        path = string.Empty;
        if (sequence < 0
            || !_publishedSegments.TryGetValue(sequence, out var segment)
            || !File.Exists(segment.Path))
        {
            return false;
        }

        path = segment.Path;
        return true;
    }

    private async Task<byte[]> RenderSegmentAsync(
        CaptionEpochState epoch,
        TimeSpan segmentStart,
        TimeSpan segmentEnd,
        CancellationToken cancellationToken)
    {
        if (epoch.TimelineLost)
        {
            return EmptySegment;
        }

        // Every segment on a healthy timeline needs the same timestamp map,
        // including gaps. This keeps one explicit clock contract across an
        // empty lead-in and avoids hls.js 1.6.x's legacy mapping fallback for
        // WebVTT segments that omit the header.
        var timestamp = await GetEpochTimestampAsync(epoch, cancellationToken).ConfigureAwait(false);
        if (timestamp is null)
        {
            return EmptySegment;
        }

        if (!epoch.Epoch.Preparation.IsCompleted)
        {
            if (!epoch.LateLogged)
            {
                epoch.LateLogged = true;
                _logger.LogDebug(
                    "Caption normalization is late for item {ItemId}; publishing immutable gaps until it completes",
                    epoch.Epoch.ItemId);
            }

            return TvGuideSubtitleVtt.RenderSegment(
                TvGuideWebVttDocument.Empty,
                segmentStart,
                segmentEnd,
                timestamp);
        }

        TvGuideWebVttDocument document;
        try
        {
            document = await epoch.Epoch.Preparation.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogEpochFailureOnce(epoch, ex, "caption normalization or parsing");
            document = TvGuideWebVttDocument.Empty;
        }

        return TvGuideSubtitleVtt.RenderSegment(document, segmentStart, segmentEnd, timestamp);
    }

    private async Task<long?> GetEpochTimestampAsync(
        CaptionEpochState epoch,
        CancellationToken cancellationToken)
    {
        if (epoch.TimestampTask is null)
        {
            if (epoch.FirstVideoSegmentPath is null)
            {
                return null;
            }

            epoch.TimestampTask = ProbeEpochTimestampAsync(epoch.FirstVideoSegmentPath);
        }

        var timestamp = await epoch.TimestampTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (timestamp is null)
        {
            if (!epoch.TimestampFailureLogged)
            {
                epoch.TimestampFailureLogged = true;
                _logger.LogWarning(
                    "Caption timestamp probing was unavailable for item {ItemId}; publishing gaps for this program",
                    epoch.Epoch.ItemId);
            }

            return null;
        }

        var normalized = timestamp.Value % MpegTsTimestampModulus;
        normalized = normalized < 0 ? normalized + MpegTsTimestampModulus : normalized;
        if (!epoch.TimestampReadyLogged)
        {
            epoch.TimestampReadyLogged = true;
            _logger.LogDebug(
                "TvGuide caption epoch for item {ItemId} begins at video sequence {Sequence} with MPEG-TS timestamp {Timestamp}",
                epoch.Epoch.ItemId,
                epoch.FirstMediaSequence,
                normalized);
        }

        return normalized;
    }

    private async Task<long?> ProbeEpochTimestampAsync(string segmentPath)
    {
        try
        {
            return await _probeFirstVideoPts(segmentPath, _sessionCancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_sessionCancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                "TvGuide caption timestamp probing failed ({ExceptionType})",
                ex.GetType().Name);
            return null;
        }
    }

    private byte[] BuildPlaylist(
        int targetDuration,
        long discontinuitySequence,
        IReadOnlyList<PublishedSegment> entries)
    {
        var builder = new StringBuilder()
            .AppendLine("#EXTM3U")
            .AppendLine("#EXT-X-VERSION:6")
            .Append("#EXT-X-TARGETDURATION:")
            .AppendLine(targetDuration.ToString(CultureInfo.InvariantCulture))
            .Append("#EXT-X-MEDIA-SEQUENCE:")
            .AppendLine(entries[0].Sequence.ToString(CultureInfo.InvariantCulture))
            .Append("#EXT-X-DISCONTINUITY-SEQUENCE:")
            .AppendLine(discontinuitySequence.ToString(CultureInfo.InvariantCulture));

        foreach (var publishedSegment in entries)
        {
            var entry = publishedSegment.VideoEntry;
            if (entry.DiscontinuityBefore)
            {
                builder.AppendLine("#EXT-X-DISCONTINUITY");
            }

            if (entry.ProgramDateTime is not null)
            {
                // Copy the producer's exact anchor rather than independently
                // calculating one. The subtitle rendition must share the main
                // playlist's wall-clock timeline across rollover and epochs.
                builder.Append("#EXT-X-PROGRAM-DATE-TIME:")
                    .AppendLine(entry.ProgramDateTime);
            }

            builder.Append("#EXTINF:")
                .Append(entry.DurationSeconds.ToString("0.000000", CultureInfo.InvariantCulture))
                .AppendLine(",")
                .AppendLine(publishedSegment.Name);
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private void DeleteExpiredSegments(long mediaSequence)
    {
        var firstRetained = Math.Max(0, mediaSequence - DeletionGraceSegments);
        foreach (var pair in _publishedSegments
                     .Where(pair => pair.Key < firstRetained)
                     .ToArray())
        {
            _publishedSegments.TryRemove(pair.Key, out _);
            try
            {
                File.Delete(pair.Value.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Unable to delete an expired TvGuide subtitle segment");
            }
        }
    }

    private static async Task WriteImmutableFileAsync(
        string path,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            return;
        }

        var temporaryPath = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, path, overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // A prior synchronization already committed the same immutable URI.
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    private static async Task WriteAtomicFileAsync(
        string path,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var temporaryPath = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The generation-directory cleanup owns any orphaned temporary file.
        }
    }

    private void LogEpochFailureOnce(CaptionEpochState epoch, Exception exception, string operation)
    {
        if (epoch.FailureLogged)
        {
            return;
        }

        epoch.FailureLogged = true;
        _logger.LogWarning(
            "TvGuide {Operation} failed for item {ItemId} ({ExceptionType}); publishing caption gaps for this program",
            operation,
            epoch.Epoch.ItemId,
            exception.GetType().Name);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _synchronization.Dispose();
        }
    }

    private sealed class CaptionEpochState
    {
        internal CaptionEpochState(TvGuideCaptionEpoch epoch)
        {
            Epoch = epoch;
        }

        internal TvGuideCaptionEpoch Epoch { get; }

        internal TimeSpan NextLocalTime { get; set; }

        internal string? FirstVideoSegmentPath { get; set; }

        internal long? FirstMediaSequence { get; set; }

        internal Task<long?>? TimestampTask { get; set; }

        internal bool LateLogged { get; set; }

        internal bool FailureLogged { get; set; }

        internal bool TimestampFailureLogged { get; set; }

        internal bool TimestampReadyLogged { get; set; }

        internal bool TimelineLost { get; set; }

        internal bool TimelineLossLogged { get; set; }
    }

    private sealed record PublishedSegment(
        long Sequence,
        string Name,
        string Path,
        TvGuideHlsPlaylistEntry VideoEntry);
}
