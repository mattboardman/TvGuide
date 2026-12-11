#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.TvGuide;

internal static class TvGuideHlsPlaylist
{
    internal const string CleanVariantName = "clean";

    internal static string GetVariantPlaylistPath(string directory, string variantName)
        => Path.Combine(directory, $"video_{variantName}.m3u8");

    internal static bool IsVariantPlaylistReady(string directory, string playlistPath, string variantName)
        => File.Exists(playlistPath)
            && Directory.EnumerateFiles(directory, $"seg_{variantName}_*.ts", SearchOption.TopDirectoryOnly).Any();

    internal static bool TryReadSnapshot(
        string playlistPath,
        out TvGuideHlsPlaylistSnapshot snapshot)
        => TryReadSnapshot(playlistPath, out _, out snapshot);

    internal static bool TryReadSnapshot(
        string playlistPath,
        out string text,
        out TvGuideHlsPlaylistSnapshot snapshot)
    {
        snapshot = null!;
        text = string.Empty;
        try
        {
            text = File.ReadAllText(playlistPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return TryParseSnapshot(playlistPath, text, out snapshot);
    }

    private static bool TryParseSnapshot(
        string playlistPath,
        string text,
        out TvGuideHlsPlaylistSnapshot snapshot)
    {
        snapshot = null!;

        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !string.Equals(lines[0], "#EXTM3U", StringComparison.Ordinal))
        {
            return false;
        }

        int? targetDuration = null;
        long? mediaSequence = null;
        long discontinuitySequence = 0;
        double? pendingDuration = null;
        string? pendingProgramDateTime = null;
        var pendingDiscontinuity = false;
        var entries = new List<TvGuideHlsPlaylistEntry>();
        var directory = Path.GetDirectoryName(playlistPath) ?? string.Empty;

        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
            {
                if (!int.TryParse(
                        line["#EXT-X-TARGETDURATION:".Length..],
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var parsedTarget)
                    || parsedTarget <= 0)
                {
                    return false;
                }

                targetDuration = parsedTarget;
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                if (!long.TryParse(
                        line["#EXT-X-MEDIA-SEQUENCE:".Length..],
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var parsedSequence)
                    || parsedSequence < 0)
                {
                    return false;
                }

                mediaSequence = parsedSequence;
                continue;
            }

            if (line.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE:", StringComparison.Ordinal))
            {
                if (!long.TryParse(
                        line["#EXT-X-DISCONTINUITY-SEQUENCE:".Length..],
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out discontinuitySequence)
                    || discontinuitySequence < 0)
                {
                    return false;
                }

                continue;
            }

            if (string.Equals(line, "#EXT-X-DISCONTINUITY", StringComparison.Ordinal))
            {
                pendingDiscontinuity = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.Ordinal))
            {
                var value = line["#EXT-X-PROGRAM-DATE-TIME:".Length..];
                if (!DateTimeOffset.TryParse(
                        value,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
                        out _))
                {
                    return false;
                }

                pendingProgramDateTime = value;
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = line["#EXTINF:".Length..];
                var comma = value.IndexOf(',');
                if (comma >= 0)
                {
                    value = value[..comma];
                }

                if (!double.TryParse(
                        value,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var parsedDuration)
                    || !double.IsFinite(parsedDuration)
                    || parsedDuration <= 0)
                {
                    return false;
                }

                pendingDuration = parsedDuration;
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            if (pendingDuration is null || mediaSequence is null)
            {
                return false;
            }

            var segmentName = line.StartsWith("./", StringComparison.Ordinal) ? line[2..] : line;
            if (!HlsManager.IsCleanSegmentName(segmentName)
                || !File.Exists(Path.Combine(directory, segmentName)))
            {
                return false;
            }

            long sequence;
            try
            {
                sequence = checked(mediaSequence.Value + entries.Count);
            }
            catch (OverflowException)
            {
                return false;
            }

            entries.Add(new TvGuideHlsPlaylistEntry(
                sequence,
                pendingDuration.Value,
                segmentName,
                pendingDiscontinuity,
                pendingProgramDateTime));
            pendingDuration = null;
            pendingDiscontinuity = false;
            pendingProgramDateTime = null;
        }

        if (targetDuration is null
            || mediaSequence is null
            || entries.Count == 0
            || pendingDuration is not null
            || pendingProgramDateTime is not null)
        {
            return false;
        }

        snapshot = new TvGuideHlsPlaylistSnapshot(
            targetDuration.Value,
            mediaSequence.Value,
            discontinuitySequence,
            entries);
        return true;
    }

    internal static byte[] RewriteDiscontinuitySequence(
        string playlist,
        long discontinuitySequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(discontinuitySequence);
        var lines = playlist
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();
        var value = "#EXT-X-DISCONTINUITY-SEQUENCE:"
            + discontinuitySequence.ToString(CultureInfo.InvariantCulture);
        var existingIndex = lines.FindIndex(line =>
            line.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE:", StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            lines[existingIndex] = value;
        }
        else
        {
            var mediaSequenceIndex = lines.FindIndex(line =>
                line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal));
            if (mediaSequenceIndex < 0)
            {
                throw new FormatException("The HLS playlist has no media sequence.");
            }

            lines.Insert(mediaSequenceIndex + 1, value);
        }

        return Encoding.UTF8.GetBytes(string.Join("\n", lines));
    }
}

/// <summary>
/// Restores the absolute discontinuity sequence that FFmpeg's append-list HLS
/// muxer omits after an old discontinuity rolls out of its live window.
/// </summary>
internal sealed class TvGuideHlsPlaylistTimeline
{
    private readonly object _gate = new();
    private readonly SortedSet<long> _observedDiscontinuities = new();
    private bool _initialized;
    private long _originMediaSequence;
    private long _originDiscontinuitySequence;

    internal bool TryReadSnapshot(
        string playlistPath,
        out TvGuideHlsPlaylistSnapshot snapshot)
    {
        if (!TvGuideHlsPlaylist.TryReadSnapshot(playlistPath, out snapshot))
        {
            return false;
        }

        snapshot = Observe(snapshot);
        return true;
    }

    internal bool TryReadPlaylist(string playlistPath, out byte[] playlist)
    {
        playlist = Array.Empty<byte>();
        if (!TvGuideHlsPlaylist.TryReadSnapshot(
                playlistPath,
                out var source,
                out var snapshot))
        {
            return false;
        }

        var normalized = Observe(snapshot);
        playlist = TvGuideHlsPlaylist.RewriteDiscontinuitySequence(
            source,
            normalized.DiscontinuitySequence);
        return true;
    }

    internal TvGuideHlsPlaylistSnapshot Observe(TvGuideHlsPlaylistSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            if (!_initialized)
            {
                _originMediaSequence = snapshot.MediaSequence;
                _originDiscontinuitySequence = snapshot.DiscontinuitySequence;
                _initialized = true;
            }

            if (snapshot.MediaSequence < _originMediaSequence)
            {
                // A stale read must not move the session's continuity ledger
                // backward or add a boundary from before its observed origin.
                return snapshot;
            }

            foreach (var entry in snapshot.Entries.Where(entry => entry.DiscontinuityBefore))
            {
                _observedDiscontinuities.Add(entry.Sequence);
            }

            var observedBeforeWindow = _observedDiscontinuities.Count(sequence =>
                sequence >= _originMediaSequence && sequence < snapshot.MediaSequence);
            var derivedSequence = checked(
                _originDiscontinuitySequence + observedBeforeWindow);
            if (snapshot.DiscontinuitySequence > derivedSequence)
            {
                // Honor a producer-provided sequence if it accounts for a
                // boundary observed before this ledger began.
                _originDiscontinuitySequence = checked(
                    _originDiscontinuitySequence
                    + snapshot.DiscontinuitySequence
                    - derivedSequence);
                derivedSequence = snapshot.DiscontinuitySequence;
            }

            return snapshot with { DiscontinuitySequence = derivedSequence };
        }
    }
}

internal sealed record TvGuideHlsPlaylistSnapshot(
    int TargetDuration,
    long MediaSequence,
    long DiscontinuitySequence,
    IReadOnlyList<TvGuideHlsPlaylistEntry> Entries);

internal sealed record TvGuideHlsPlaylistEntry(
    long Sequence,
    double DurationSeconds,
    string SegmentName,
    bool DiscontinuityBefore,
    string? ProgramDateTime);
