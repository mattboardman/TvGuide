#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

public sealed class SubtitleNormalizer : IDisposable
{
    private const int MaxCacheEntries = 64;
    private const long MaxCacheBytes = 32L * 1024 * 1024;
    private const int MaxFfmpegDiagnosticCharacters = 8 * 1024;
    private static readonly TimeSpan CacheEntryLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan EmbeddedExtractionTimeout = TimeSpan.FromMinutes(1);
    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ISubtitleEncoder _subtitleEncoder;
    private readonly ILogger<SubtitleNormalizer> _logger;
    private readonly Func<
        TvGuideSubtitleSlot,
        TvGuideSourceSubtitle,
        CancellationToken,
        Task<string>>? _embeddedSubtitleExtractor;
    private readonly object _cacheLock = new();
    private readonly Dictionary<SubtitleNormalizationRequest, SubtitleCacheEntry> _cache = new();
    private long _cacheBytes;
    private bool _disposed;

    public SubtitleNormalizer(
        ISubtitleEncoder subtitleEncoder,
        IMediaEncoder mediaEncoder,
        ILogger<SubtitleNormalizer> logger)
        : this(
            subtitleEncoder,
            logger,
            CreateEmbeddedSubtitleExtractor(mediaEncoder))
    {
    }

    internal SubtitleNormalizer(
        ISubtitleEncoder subtitleEncoder,
        ILogger<SubtitleNormalizer> logger,
        Func<
            TvGuideSubtitleSlot,
            TvGuideSourceSubtitle,
            CancellationToken,
            Task<string>>? embeddedSubtitleExtractor = null)
    {
        ArgumentNullException.ThrowIfNull(subtitleEncoder);
        ArgumentNullException.ThrowIfNull(logger);

        _subtitleEncoder = subtitleEncoder;
        _logger = logger;
        _embeddedSubtitleExtractor = embeddedSubtitleExtractor;
    }

    internal int CacheEntryCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _cache.Count;
            }
        }
    }

    internal long CacheSizeBytes
    {
        get
        {
            lock (_cacheLock)
            {
                return _cacheBytes;
            }
        }
    }

    internal async Task<TvGuideWebVttDocument> NormalizeToDocumentAsync(
        TvGuideSubtitleSlot slot,
        TvGuideSourceSubtitle sourceSubtitle,
        CancellationToken cancellationToken)
        => (await GetNormalizedSourceAsync(slot, sourceSubtitle, cancellationToken)
                .ConfigureAwait(false))
            .Document;

    private async Task<NormalizedSubtitleDocument> GetNormalizedSourceAsync(
        TvGuideSubtitleSlot slot,
        TvGuideSourceSubtitle sourceSubtitle,
        CancellationToken cancellationToken)
    {
        var request = new SubtitleNormalizationRequest(
            slot.Item.Id,
            slot.MediaSourceId,
            sourceSubtitle.SourceIndex,
            sourceSubtitle.Codec ?? string.Empty,
            slot.Item.DateModified.Ticks,
            slot.InputStartTicks,
            slot.InputEndTicks);

        SubtitleCacheEntry entry;
        IReadOnlyList<SubtitleCacheEntry> expiredEntries;
        lock (_cacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            expiredEntries = RemoveExpiredEntriesLocked(DateTime.UtcNow);

            if (!_cache.TryGetValue(request, out entry!))
            {
                var lifetimeCancellationTokenSource = new CancellationTokenSource();
                entry = new SubtitleCacheEntry(
                    new Lazy<Task<NormalizedSubtitleDocument>>(
                        () => NormalizeSourceUncachedAsync(
                            slot,
                            sourceSubtitle,
                            lifetimeCancellationTokenSource.Token),
                        LazyThreadSafetyMode.ExecutionAndPublication),
                    lifetimeCancellationTokenSource,
                    DateTime.UtcNow);
                _cache.Add(request, entry);
            }
            else
            {
                entry.LastAccessUtc = DateTime.UtcNow;
            }

            entry.ActiveWaiters++;
        }

        CancelEntries(expiredEntries);

        NormalizedSubtitleDocument sourceDocument;
        try
        {
            sourceDocument = await entry.Value.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            RemoveEntry(request, entry);
            throw;
        }
        finally
        {
            ReleaseWaiter(request, entry);
        }

        CommitCompletedEntry(request, entry, sourceDocument.SizeBytes);
        return sourceDocument;
    }

    private async Task<NormalizedSubtitleDocument> NormalizeSourceUncachedAsync(
        TvGuideSubtitleSlot slot,
        TvGuideSourceSubtitle sourceSubtitle,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        string text;
        TimeSpan windowStart;
        TimeSpan windowEnd;
        var usedSeekedEmbeddedExtraction = !sourceSubtitle.IsExternal
            && _embeddedSubtitleExtractor is not null;
        if (usedSeekedEmbeddedExtraction)
        {
            text = await _embeddedSubtitleExtractor!(slot, sourceSubtitle, cancellationToken)
                .ConfigureAwait(false);
            // Input-side seeking lands on a demuxer seek point before the
            // requested position. FFmpeg does not reliably discard the earlier
            // text-subtitle packets, and without -copyts it rebases the first
            // such packet to zero. Preserve source-relative timestamps in the
            // extractor, then clip and rebase against the exact video seek here.
            windowStart = TimeSpan.FromTicks(slot.InputStartTicks);
            windowEnd = TimeSpan.FromTicks(slot.InputEndTicks);
        }
        else
        {
            await using var stream = await _subtitleEncoder.GetSubtitles(
                slot.Item,
                slot.MediaSourceId,
                sourceSubtitle.SourceIndex,
                "vtt",
                startTimeTicks: slot.InputStartTicks,
                endTimeTicks: slot.InputEndTicks,
                preserveOriginalTimestamps: true,
                cancellationToken).ConfigureAwait(false);
            text = await ReadSubtitleStreamAsync(stream, cancellationToken).ConfigureAwait(false);
            windowStart = TimeSpan.FromTicks(slot.InputStartTicks);
            windowEnd = TimeSpan.FromTicks(slot.InputEndTicks);
        }

        var bytes = StrictUtf8.GetBytes(text);
        if (bytes.Length > TvGuideSubtitleVtt.MaximumDocumentBytes)
        {
            throw new FormatException("The normalized WebVTT source exceeds the configured byte limit.");
        }

        var document = TvGuideSubtitleVtt.ParseAndClipDocument(
            StrictUtf8.GetString(bytes),
            windowStart,
            windowEnd);
        stopwatch.Stop();
        _logger.LogDebug(
            "Normalized bounded subtitle window for item {ItemId}, stream {SourceIndex}, format vtt via {NormalizationPath}: {CueCount} cues in {ElapsedMilliseconds}ms",
            slot.Item.Id,
            sourceSubtitle.SourceIndex,
            usedSeekedEmbeddedExtraction ? "seeked embedded extraction" : "Jellyfin subtitle encoder",
            document.Cues.Count,
            stopwatch.ElapsedMilliseconds);
        return new NormalizedSubtitleDocument(
            document,
            bytes.LongLength);
    }

    internal static ProcessStartInfo CreateEmbeddedSubtitleStartInfo(
        TvGuideSubtitleSlot slot,
        TvGuideSourceSubtitle sourceSubtitle,
        IMediaEncoder mediaEncoder)
    {
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(sourceSubtitle);
        ArgumentNullException.ThrowIfNull(mediaEncoder);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaEncoder.EncoderPath);
        if (sourceSubtitle.IsExternal)
        {
            throw new ArgumentException("Seeked extraction only supports embedded subtitle streams.", nameof(sourceSubtitle));
        }

        var mediaSource = TvGuideFfmpeg.ResolveMediaSource(slot.Item)
            ?? throw new InvalidOperationException($"Item {slot.Item.Id} has no playable media source.");
        if (!string.Equals(mediaSource.Id, slot.MediaSourceId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Item {slot.Item.Id} media source changed while preparing subtitles.");
        }

        var subtitleStream = mediaSource.MediaStreams.FirstOrDefault(
            stream => stream.Type == MediaStreamType.Subtitle
                && stream.Index == sourceSubtitle.SourceIndex
                && !stream.IsExternal)
            ?? throw new InvalidOperationException(
                $"Item {slot.Item.Id} no longer has embedded subtitle stream {sourceSubtitle.SourceIndex}.");
        var inputStreamIndex = TvGuideFfmpeg.FindInputStreamIndex(mediaSource.MediaStreams, subtitleStream);
        if (inputStreamIndex < 0)
        {
            throw new InvalidOperationException(
                $"Item {slot.Item.Id} subtitle stream {sourceSubtitle.SourceIndex} has no FFmpeg input index.");
        }

        var durationTicks = slot.InputEndTicks - slot.InputStartTicks;
        if (slot.InputStartTicks < 0 || durationTicks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slot), "The subtitle input window must be positive.");
        }

        var inputPath = string.IsNullOrWhiteSpace(subtitleStream.Path)
            ? mediaSource.Path
            : subtitleStream.Path;
        var startInfo = new ProcessStartInfo
        {
            FileName = mediaEncoder.EncoderPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = StrictUtf8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var args = startInfo.ArgumentList;
        args.Add("-nostdin");
        args.Add("-hide_banner");
        args.Add("-loglevel");
        args.Add("error");
        // Preserve timestamps through the coarse input-side seek. Matroska can
        // return subtitle packets from the preceding video seek point; without
        // this, FFmpeg makes that arbitrary first packet local zero and shifts
        // every caption late. start_at_zero normalizes containers whose streams
        // have a non-zero initial timestamp to the media timeline used by the
        // schedule and video seek.
        args.Add("-copyts");
        args.Add("-start_at_zero");
        args.Add("-analyzeduration");
        args.Add(TvGuideFfmpeg.LiveInputAnalyzeDurationMicroseconds.ToString(CultureInfo.InvariantCulture));
        args.Add("-probesize");
        args.Add(TvGuideFfmpeg.LiveInputProbeSizeBytes.ToString(CultureInfo.InvariantCulture));
        args.Add("-ss");
        args.Add(TimeSpan.FromTicks(slot.InputStartTicks).TotalSeconds.ToString("F3", CultureInfo.InvariantCulture));
        TvGuideFfmpeg.AddInputProtocolArguments(args, mediaSource);
        args.Add("-i");
        args.Add(TvGuideFfmpeg.BuildInputArgument(slot.Item.Id, inputPath, mediaSource, mediaEncoder));
        args.Add("-map");
        args.Add($"0:{inputStreamIndex.ToString(CultureInfo.InvariantCulture)}");
        // With copied timestamps the output clock remains source-relative, so
        // the bound is an absolute media position rather than a duration from
        // zero. The parser performs the exact lower-bound clip after extraction.
        args.Add("-to");
        args.Add(TimeSpan.FromTicks(slot.InputEndTicks).TotalSeconds.ToString("F3", CultureInfo.InvariantCulture));
        args.Add("-an");
        args.Add("-vn");
        args.Add("-c:s");
        args.Add("webvtt");
        args.Add("-f");
        args.Add("webvtt");
        args.Add("-");
        return startInfo;
    }

    private static Func<
        TvGuideSubtitleSlot,
        TvGuideSourceSubtitle,
        CancellationToken,
        Task<string>> CreateEmbeddedSubtitleExtractor(IMediaEncoder mediaEncoder)
    {
        ArgumentNullException.ThrowIfNull(mediaEncoder);
        return (slot, sourceSubtitle, cancellationToken) =>
            ExtractEmbeddedSubtitleAsync(slot, sourceSubtitle, mediaEncoder, cancellationToken);
    }

    private static async Task<string> ExtractEmbeddedSubtitleAsync(
        TvGuideSubtitleSlot slot,
        TvGuideSourceSubtitle sourceSubtitle,
        IMediaEncoder mediaEncoder,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = CreateEmbeddedSubtitleStartInfo(slot, sourceSubtitle, mediaEncoder),
        };
        if (!process.Start())
        {
            throw new InvalidOperationException("Unable to start FFmpeg for embedded subtitle extraction.");
        }

        var stdoutTask = DrainBoundedTextAsync(
            process.StandardOutput,
            TvGuideSubtitleVtt.MaximumDocumentCharacters);
        var stderrTask = DrainBoundedTextAsync(
            process.StandardError,
            MaxFfmpegDiagnosticCharacters);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(EmbeddedExtractionTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out while extracting the bounded embedded subtitle window.");
        }
        finally
        {
            TryKill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await IgnoreFailureAsync(stdoutTask).ConfigureAwait(false);
            await IgnoreFailureAsync(stderrTask).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var stdout = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"FFmpeg embedded subtitle extraction exited with code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (stdout.ExceededLimit)
        {
            throw new FormatException("The normalized WebVTT source exceeds the configured character limit.");
        }

        return stdout.Text;
    }

    private static async Task<string> ReadSubtitleStreamAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(
            stream,
            StrictUtf8,
            detectEncodingFromByteOrderMarks: true,
            leaveOpen: true);
        var builder = new StringBuilder();
        var buffer = new char[16 * 1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return builder.ToString();
            }

            if (builder.Length + read > TvGuideSubtitleVtt.MaximumDocumentCharacters)
            {
                throw new FormatException("The normalized WebVTT source exceeds the configured character limit.");
            }

            builder.Append(buffer, 0, read);
        }
    }

    private static async Task<BoundedText> DrainBoundedTextAsync(
        TextReader reader,
        int maximumCharacters)
    {
        var builder = new StringBuilder(Math.Min(maximumCharacters, 16 * 1024));
        var buffer = new char[16 * 1024];
        var exceededLimit = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
            {
                return new BoundedText(builder.ToString(), exceededLimit);
            }

            var remaining = maximumCharacters - builder.Length;
            if (remaining > 0)
            {
                builder.Append(buffer, 0, Math.Min(read, remaining));
            }

            exceededLimit |= read > remaining;
        }
    }

    private static async Task IgnoreFailureAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller observes reader failures on the successful process path.
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited between HasExited and Kill.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // WaitForExitAsync below still provides an orderly cleanup barrier.
        }
    }

    private void CommitCompletedEntry(
        SubtitleNormalizationRequest request,
        SubtitleCacheEntry entry,
        long sizeBytes)
    {
        var evictedEntries = new List<SubtitleCacheEntry>();
        lock (_cacheLock)
        {
            if (!_cache.TryGetValue(request, out var current) || !ReferenceEquals(current, entry))
            {
                return;
            }

            entry.LastAccessUtc = DateTime.UtcNow;
            if (!entry.SizeAccounted)
            {
                entry.SizeBytes = sizeBytes;
                entry.SizeAccounted = true;
                _cacheBytes += sizeBytes;
            }

            while (_cache.Count > MaxCacheEntries || _cacheBytes > MaxCacheBytes)
            {
                var oldest = _cache
                    .Where(pair => pair.Value.ActiveWaiters == 0)
                    .OrderBy(pair => pair.Value.LastAccessUtc)
                    .FirstOrDefault();
                if (oldest.Value is null)
                {
                    break;
                }

                if (RemoveEntryLocked(oldest.Key, oldest.Value))
                {
                    evictedEntries.Add(oldest.Value);
                }
            }
        }

        CancelEntries(evictedEntries);
    }

    private IReadOnlyList<SubtitleCacheEntry> RemoveExpiredEntriesLocked(DateTime utcNow)
    {
        var expiredEntries = new List<SubtitleCacheEntry>();
        foreach (var pair in _cache
                     .Where(pair => pair.Value.ActiveWaiters == 0
                         && utcNow - pair.Value.LastAccessUtc > CacheEntryLifetime)
                     .ToArray())
        {
            if (RemoveEntryLocked(pair.Key, pair.Value))
            {
                expiredEntries.Add(pair.Value);
            }
        }

        return expiredEntries;
    }

    private void RemoveEntry(SubtitleNormalizationRequest request, SubtitleCacheEntry entry)
    {
        var removed = false;
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(request, out var current) && ReferenceEquals(current, entry))
            {
                removed = RemoveEntryLocked(request, entry);
            }
        }

        if (removed)
        {
            entry.Cancel();
        }
    }

    private void ReleaseWaiter(SubtitleNormalizationRequest request, SubtitleCacheEntry entry)
    {
        var cancel = false;
        lock (_cacheLock)
        {
            if (entry.ActiveWaiters <= 0)
            {
                throw new InvalidOperationException("A subtitle normalization waiter was released more than once.");
            }

            entry.ActiveWaiters--;
            if (entry.ActiveWaiters == 0
                && entry.Value.IsValueCreated
                && !entry.Value.Value.IsCompleted
                && _cache.TryGetValue(request, out var current)
                && ReferenceEquals(current, entry))
            {
                cancel = RemoveEntryLocked(request, entry);
            }
        }

        if (cancel)
        {
            entry.Cancel();
        }
    }

    private bool RemoveEntryLocked(SubtitleNormalizationRequest request, SubtitleCacheEntry entry)
    {
        if (!_cache.Remove(request))
        {
            return false;
        }

        if (entry.SizeAccounted)
        {
            _cacheBytes -= entry.SizeBytes;
        }

        return true;
    }

    private static void CancelEntries(IEnumerable<SubtitleCacheEntry> entries)
    {
        foreach (var entry in entries)
        {
            entry.Cancel();
        }
    }

    public void Dispose()
    {
        SubtitleCacheEntry[] entries;
        lock (_cacheLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            entries = _cache.Values.ToArray();
            _cache.Clear();
            _cacheBytes = 0;
        }

        CancelEntries(entries);
    }

    private readonly record struct SubtitleNormalizationRequest(
        Guid ItemId,
        string MediaSourceId,
        int SourceIndex,
        string Codec,
        long ItemDateModifiedTicks,
        long WindowStartTicks,
        long WindowEndTicks);

    private sealed record NormalizedSubtitleDocument(
        TvGuideWebVttDocument Document,
        long SizeBytes);

    private sealed record BoundedText(
        string Text,
        bool ExceededLimit);

    private sealed class SubtitleCacheEntry
    {
        private int _cancelled;

        public SubtitleCacheEntry(
            Lazy<Task<NormalizedSubtitleDocument>> value,
            CancellationTokenSource cancellationTokenSource,
            DateTime lastAccessUtc)
        {
            Value = value;
            CancellationTokenSource = cancellationTokenSource;
            LastAccessUtc = lastAccessUtc;
        }

        public Lazy<Task<NormalizedSubtitleDocument>> Value { get; }

        public CancellationTokenSource CancellationTokenSource { get; }

        public int ActiveWaiters { get; set; }

        public DateTime LastAccessUtc { get; set; }

        public long SizeBytes { get; set; }

        public bool SizeAccounted { get; set; }

        public void Cancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) != 0)
            {
                return;
            }

            CancellationTokenSource.Cancel();
            CancellationTokenSource.Dispose();
        }
    }
}
