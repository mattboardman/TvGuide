#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.TvGuide;

internal static class TvGuideSubtitleVtt
{
    internal const int MaximumDocumentCharacters = 4 * 1024 * 1024;
    internal const int MaximumDocumentBytes = 4 * 1024 * 1024;
    internal const int MaximumCueCount = 10_000;
    internal const int MaximumLineCharacters = 16 * 1024;
    internal const int MaximumCuePayloadCharacters = 64 * 1024;

    internal static TvGuideWebVttDocument ParseAndClipDocument(
        string document,
        TimeSpan windowStart,
        TimeSpan windowEnd)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (windowStart < TimeSpan.Zero || windowEnd <= windowStart)
        {
            throw new ArgumentOutOfRangeException(nameof(windowEnd));
        }

        if (document.Length > MaximumDocumentCharacters)
        {
            throw new FormatException("The normalized WebVTT document exceeds the configured size limit.");
        }

        var normalized = document
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimStart('\ufeff');
        ValidateCharactersAndLines(normalized);

        var blocks = SplitBlocks(normalized);
        if (blocks.Count == 0
            || blocks[0].Count == 0
            || !(string.Equals(blocks[0][0], "WEBVTT", StringComparison.Ordinal)
                || blocks[0][0].StartsWith("WEBVTT ", StringComparison.Ordinal)
                || blocks[0][0].StartsWith("WEBVTT\t", StringComparison.Ordinal)))
        {
            throw new FormatException("The normalized subtitle document is not WebVTT.");
        }

        var metadataBlocks = new List<string>();
        var cues = new List<TvGuideWebVttCue>();
        foreach (var lines in blocks.Skip(1))
        {
            if (lines.Count == 0)
            {
                continue;
            }

            if (lines[0].StartsWith("X-TIMESTAMP-MAP=", StringComparison.Ordinal))
            {
                // TvGuide owns the output MPEG-TS clock.
                continue;
            }

            if (string.Equals(lines[0], "STYLE", StringComparison.Ordinal)
                || string.Equals(lines[0], "REGION", StringComparison.Ordinal))
            {
                metadataBlocks.Add(string.Join('\n', lines));
                continue;
            }

            if (lines[0].StartsWith("NOTE", StringComparison.Ordinal))
            {
                continue;
            }

            var timingLineIndex = lines[0].Contains("-->", StringComparison.Ordinal) ? 0 : 1;
            if (timingLineIndex >= lines.Count
                || !TryParseTimingLine(
                    lines[timingLineIndex],
                    out var sourceStart,
                    out var sourceEnd,
                    out var settings)
                || sourceStart < TimeSpan.Zero
                || sourceEnd <= sourceStart)
            {
                continue;
            }

            if (sourceEnd <= windowStart || sourceStart >= windowEnd)
            {
                continue;
            }

            var payload = lines.Skip(timingLineIndex + 1).ToArray();
            if (payload.Length == 0 || payload.Sum(line => line.Length) > MaximumCuePayloadCharacters)
            {
                continue;
            }

            var clippedStart = sourceStart < windowStart ? windowStart : sourceStart;
            var clippedEnd = sourceEnd > windowEnd ? windowEnd : sourceEnd;
            cues.Add(new TvGuideWebVttCue(
                timingLineIndex == 1 ? lines[0] : null,
                clippedStart - windowStart,
                clippedEnd - windowStart,
                settings.TrimStart(),
                payload));
            if (cues.Count > MaximumCueCount)
            {
                throw new FormatException("The normalized WebVTT document exceeds the cue-count limit.");
            }
        }

        return new TvGuideWebVttDocument(metadataBlocks, cues);
    }

    internal static byte[] RenderSegment(
        TvGuideWebVttDocument document,
        TimeSpan segmentStart,
        TimeSpan segmentEnd,
        long? mpegTsTimestamp)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (segmentStart < TimeSpan.Zero || segmentEnd <= segmentStart)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentEnd));
        }

        var builder = new StringBuilder().AppendLine("WEBVTT");
        if (mpegTsTimestamp is not null)
        {
            builder.Append("X-TIMESTAMP-MAP=LOCAL:00:00:00.000,MPEGTS:")
                .AppendLine(mpegTsTimestamp.Value.ToString(CultureInfo.InvariantCulture));
        }

        builder.AppendLine();
        var overlappingCues = document.Cues
            .Where(cue => cue.End > segmentStart && cue.Start < segmentEnd)
            .ToArray();
        if (overlappingCues.Length == 0)
        {
            return Encoding.UTF8.GetBytes(builder.ToString());
        }

        foreach (var block in document.MetadataBlocks)
        {
            builder.AppendLine(block).AppendLine();
        }

        foreach (var cue in overlappingCues)
        {
            if (!string.IsNullOrEmpty(cue.Identifier))
            {
                builder.AppendLine(cue.Identifier);
            }

            builder.Append(FormatTimestamp(cue.Start))
                .Append(" --> ")
                .Append(FormatTimestamp(cue.End));
            if (!string.IsNullOrEmpty(cue.Settings))
            {
                builder.Append(' ').Append(cue.Settings);
            }

            builder.AppendLine();
            foreach (var payloadLine in cue.Payload)
            {
                builder.AppendLine(payloadLine);
            }

            builder.AppendLine();
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    internal static bool HasOverlappingCue(
        TvGuideWebVttDocument document,
        TimeSpan segmentStart,
        TimeSpan segmentEnd)
        => document.Cues.Any(cue => cue.End > segmentStart && cue.Start < segmentEnd);

    private static bool TryParseTimingLine(string line, out TimeSpan startTime, out TimeSpan endTime, out string settings)
    {
        startTime = TimeSpan.Zero;
        endTime = TimeSpan.Zero;
        settings = string.Empty;

        var arrowIndex = line.IndexOf("-->", StringComparison.Ordinal);
        if (arrowIndex < 0)
        {
            return false;
        }

        var start = line[..arrowIndex].Trim();
        var right = line[(arrowIndex + 3)..].Trim();
        if (string.IsNullOrEmpty(start) || string.IsNullOrEmpty(right))
        {
            return false;
        }

        var firstSpace = right.IndexOf(' ');
        var end = firstSpace >= 0 ? right[..firstSpace] : right;
        settings = firstSpace >= 0 ? right[firstSpace..] : string.Empty;

        return TryParseTimestamp(start, out startTime) && TryParseTimestamp(end, out endTime);
    }

    private static bool TryParseTimestamp(string value, out TimeSpan timestamp)
    {
        timestamp = TimeSpan.Zero;

        var dotIndex = value.LastIndexOf('.');
        if (dotIndex <= 0 || dotIndex == value.Length - 1)
        {
            return false;
        }

        var timePart = value[..dotIndex];
        var millisPart = value[(dotIndex + 1)..];
        if (millisPart.Length != 3
            || !int.TryParse(millisPart, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
            || milliseconds is < 0 or > 999)
        {
            return false;
        }

        var segments = timePart.Split(':');
        if (segments.Length is < 2 or > 3)
        {
            return false;
        }

        if (!int.TryParse(segments[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || !int.TryParse(segments[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || seconds is < 0 or > 59
            || minutes is < 0 or > 59)
        {
            return false;
        }

        var hours = 0;
        if (segments.Length == 3
            && (!int.TryParse(segments[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours)
                || hours < 0))
        {
            return false;
        }

        try
        {
            timestamp = new TimeSpan(0, hours, minutes, seconds, milliseconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static string FormatTimestamp(TimeSpan timestamp)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)timestamp.TotalHours:00}:{timestamp.Minutes:00}:{timestamp.Seconds:00}.{timestamp.Milliseconds:000}");

    private static void ValidateCharactersAndLines(string value)
    {
        var lineLength = 0;
        foreach (var character in value)
        {
            if (character == '\n')
            {
                lineLength = 0;
                continue;
            }

            lineLength++;
            if (lineLength > MaximumLineCharacters)
            {
                throw new FormatException("The normalized WebVTT document contains an overlong line.");
            }

            if (character < ' ' && character != '\t')
            {
                throw new FormatException("The normalized WebVTT document contains an invalid control character.");
            }
        }
    }

    private static List<List<string>> SplitBlocks(string value)
    {
        var blocks = new List<List<string>>();
        var current = new List<string>();
        foreach (var line in value.Split('\n'))
        {
            if (line.Length == 0)
            {
                if (current.Count > 0)
                {
                    blocks.Add(current);
                    current = new List<string>();
                }

                continue;
            }

            current.Add(line);
        }

        if (current.Count > 0)
        {
            blocks.Add(current);
        }

        return blocks;
    }
}

internal sealed record TvGuideWebVttDocument(
    IReadOnlyList<string> MetadataBlocks,
    IReadOnlyList<TvGuideWebVttCue> Cues)
{
    internal static TvGuideWebVttDocument Empty { get; } =
        new(Array.Empty<string>(), Array.Empty<TvGuideWebVttCue>());
}

internal sealed record TvGuideWebVttCue(
    string? Identifier,
    TimeSpan Start,
    TimeSpan End,
    string Settings,
    IReadOnlyList<string> Payload);
