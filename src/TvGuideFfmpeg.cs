#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.TvGuide;

internal static class TvGuideFfmpeg
{
    internal const int LiveInputAnalyzeDurationMicroseconds = 100_000;
    internal const int LiveInputProbeSizeBytes = 1_000_000;
    internal const double StartupReadBurstSeconds = 2.0;

    // Resolving a library item's media sources may read and inspect its backing
    // media. A single live-stream startup consults this metadata while building
    // the schedule, fingerprint, caption epoch, and FFmpeg arguments.
    // Retain the result for the lifetime of that BaseItem instance, while
    // invalidating it as soon as the item's scheduling-relevant metadata
    // changes. ConditionalWeakTable keeps the cache from retaining library
    // items after Jellyfin replaces them during a refresh.
    private static readonly ConditionalWeakTable<BaseItem, MediaSourceCacheEntry> MediaSourceCache = new();
    private static readonly object MediaSourceCacheLock = new();

    internal static double GetOutputFrameRate(IReadOnlyList<ScheduleSlot> slots)
        => DetermineOutputFps(slots).NumericValue;

    internal static TvGuideFfmpegStartupTiming GetStartupTiming(double liveSeekSeconds)
    {
        if (!double.IsFinite(liveSeekSeconds))
        {
            throw new ArgumentOutOfRangeException(
                nameof(liveSeekSeconds),
                liveSeekSeconds,
                "The live seek must be finite.");
        }

        // FFmpeg receives this value with millisecond precision below. Quantize
        // it once here so caption clipping and the video input use the exact same
        // seek instead of differing by a sub-millisecond formatting round-off.
        var normalizedLiveSeekSeconds = Math.Round(
            Math.Max(0, liveSeekSeconds),
            3,
            MidpointRounding.ToEven);
        var readBurstSeconds = Math.Min(StartupReadBurstSeconds, normalizedLiveSeekSeconds);
        return new TvGuideFfmpegStartupTiming(
            InputSeekSeconds: normalizedLiveSeekSeconds - readBurstSeconds,
            ReadrateInitialBurstSeconds: readBurstSeconds);
    }

    public static void AddNormalizedConcatInputs(
        ICollection<string> args,
        IReadOnlyList<ScheduleSlot> slots,
        double seekSeconds,
        double firstInputReadrateInitialBurstSeconds,
        IMediaEncoder mediaEncoder,
        TvGuideConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!double.IsFinite(firstInputReadrateInitialBurstSeconds)
            || firstInputReadrateInitialBurstSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(firstInputReadrateInitialBurstSeconds),
                firstInputReadrateInitialBurstSeconds,
                "The initial read burst must be a finite, non-negative duration.");
        }

        var useCudaDecode = string.Equals(
            configuration.GetEffectiveVideoEncoder(),
            "h264_nvenc",
            StringComparison.Ordinal);
        for (int i = 0; i < slots.Count; i++)
        {
            // The input is a known library item, not an arbitrary broadcast.
            // Bound FFmpeg's generic probe so dense Matroska subtitle tracks do
            // not delay the first live segment by many seconds.
            args.Add("-analyzeduration");
            args.Add(LiveInputAnalyzeDurationMicroseconds.ToString(CultureInfo.InvariantCulture));
            args.Add("-probesize");
            args.Add(LiveInputProbeSizeBytes.ToString(CultureInfo.InvariantCulture));
            if (useCudaDecode)
            {
                // Deliberately omit -hwaccel_output_format cuda: the normalizing
                // filter graph contains CPU filters, so FFmpeg downloads decoded
                // frames while still avoiding costly software HEVC/H.264 decode.
                args.Add("-hwaccel");
                args.Add("cuda");
            }

            // Read the compensated history quickly, then settle to wall-clock
            // pacing. Explicitly use no burst for later inputs so a future
            // program cannot be emitted ahead of its scheduled boundary.
            args.Add("-readrate_initial_burst");
            args.Add((i == 0 ? firstInputReadrateInitialBurstSeconds : 0)
                .ToString("F3", CultureInfo.InvariantCulture));
            args.Add("-re");
            var inputSeekSeconds = i == 0 ? Math.Max(0, seekSeconds) : 0;
            if (inputSeekSeconds > 0)
            {
                args.Add("-ss");
                args.Add(inputSeekSeconds.ToString("F3", CultureInfo.InvariantCulture));
            }

            var scheduledDurationSeconds = Math.Max(
                0.001,
                (slots[i].EndUtc - slots[i].StartUtc).TotalSeconds - inputSeekSeconds);
            args.Add("-t");
            args.Add(scheduledDurationSeconds.ToString("F3", CultureInfo.InvariantCulture));
            var mediaSource = ResolveMediaSource(slots[i].Item)
                ?? throw new InvalidOperationException($"Item {slots[i].Item.Id} has no playable media source.");
            AddInputProtocolArguments(args, mediaSource);
            args.Add("-i");
            args.Add(BuildInputArgument(slots[i].Item.Id, mediaSource, mediaEncoder));
        }
    }

    public static void AddNormalizedOutputEncoding(
        ICollection<string> args,
        IReadOnlyList<ScheduleSlot> slots,
        TvGuideConfiguration configuration,
        double keyFrameIntervalSeconds = HlsManager.SegmentDurationSeconds,
        double firstInputSeekSeconds = 0)
    {
        if (!double.IsFinite(keyFrameIntervalSeconds) || keyFrameIntervalSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(keyFrameIntervalSeconds),
                keyFrameIntervalSeconds,
                "The key-frame interval must be a finite positive number.");
        }

        var outputFps = DetermineOutputFps(slots);
        var keyFrameIntervalFrames = Math.Max(
            1,
            checked((int)Math.Round(
                outputFps.NumericValue * keyFrameIntervalSeconds,
                MidpointRounding.AwayFromZero)));
        var videoBitrateKbps = configuration.GetEffectiveVideoBitrateKbps();
        var audioBitrateKbps = configuration.GetEffectiveAudioBitrateKbps();

        args.Add("-filter_complex");
        args.Add(BuildConcatFilterGraph(
            slots,
            outputFps.Argument,
            configuration.GetEffectiveOutputWidth(),
            configuration.GetEffectiveOutputHeight(),
            firstInputSeekSeconds));
        args.Add("-map");
        args.Add("[vout]");
        args.Add("-map");
        args.Add("[aout]");
        args.Add("-c:v");
        var videoEncoder = configuration.GetEffectiveVideoEncoder();
        args.Add(videoEncoder);
        if (string.Equals(videoEncoder, "libx264", StringComparison.Ordinal))
        {
            args.Add("-preset");
            args.Add("ultrafast");
            args.Add("-tune");
            args.Add("zerolatency");
            args.Add("-sc_threshold");
            args.Add("0");
        }
        else if (string.Equals(videoEncoder, "h264_nvenc", StringComparison.Ordinal))
        {
            // Make explicitly forced NVENC key frames independently decodable
            // IDR frames, suitable for the start of an HLS segment.
            args.Add("-forced-idr");
            args.Add("1");
        }

        args.Add("-profile:v");
        args.Add("high");
        // HLS can only cut on key frames. Keep the encoder GOP no longer than
        // one requested segment even if an encoder ignores -force_key_frames.
        args.Add("-g");
        args.Add(keyFrameIntervalFrames.ToString(CultureInfo.InvariantCulture));
        args.Add("-force_key_frames");
        args.Add("expr:gte(t,n_forced*" + keyFrameIntervalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + ")");
        args.Add("-b:v");
        args.Add(videoBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k");
        args.Add("-pix_fmt");
        args.Add("yuv420p");
        args.Add("-c:a");
        args.Add("aac");
        args.Add("-profile:a");
        args.Add("aac_low");
        args.Add("-ar");
        args.Add("48000");
        args.Add("-ac");
        args.Add("2");
        args.Add("-b:a");
        args.Add(audioBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k");
        args.Add("-sn");
    }

    internal static string BuildConcatFilterGraph(
        IReadOnlyList<ScheduleSlot> slots,
        string outputFps,
        int outputWidth,
        int outputHeight,
        double firstInputSeekSeconds = 0)
        => BuildConcatFilterGraphCore(
            slots.Count,
            outputFps,
            outputWidth,
            outputHeight,
            index => ResolveMediaSource(slots[index].Item)?.MediaStreams.Any(stream => stream.Type == MediaStreamType.Audio) == true,
            index => Math.Max(
                0.001,
                (slots[index].EndUtc - slots[index].StartUtc).TotalSeconds
                    - (index == 0 ? Math.Max(0, firstInputSeekSeconds) : 0)));

    private static string BuildConcatFilterGraphCore(
        int inputCount,
        string outputFps,
        int outputWidth,
        int outputHeight,
        Func<int, bool> hasAudio,
        Func<int, double> inputDurationSeconds)
    {
        var graph = new StringBuilder();

        for (int i = 0; i < inputCount; i++)
        {
            graph.Append('[')
                .Append(i)
                .Append(":v]scale=")
                .Append(outputWidth)
                .Append(':')
                .Append(outputHeight)
                .Append(":force_original_aspect_ratio=decrease:force_divisible_by=2,")
                .Append("pad=")
                .Append(outputWidth)
                .Append(':')
                .Append(outputHeight)
                .Append(":(ow-iw)/2:(oh-ih)/2,")
                .Append("setsar=1,")
                .Append("fps=")
                .Append(outputFps)
                .Append(',')
                .Append("format=yuv420p,")
                // Decoders attach embedded CEA-608/708 as A53 frame side data.
                // -sn does not remove it, and H.264 encoders pass it through by
                // default. Media3 then creates an implicit text group before
                // the native WebVTT rendition, while Jellyfin Android TV maps
                // non-external subtitles to player groups by ordinal. Remove
                // the inherited side data so the advertised WebVTT stream and
                // the player's only text group have the same ordinal.
                .Append("sidedata=mode=delete:type=A53_CC,")
                .Append("settb=AVTB,")
                .Append("setpts=PTS-STARTPTS")
                .Append("[v")
                .Append(i)
                .Append("];");

            if (hasAudio(i))
            {
                graph.Append('[')
                    .Append(i)
                    .Append(":a]aformat=sample_rates=48000:channel_layouts=stereo,")
                    .Append("aresample=48000:async=1:first_pts=0,")
                    .Append("asetpts=PTS-STARTPTS")
                    .Append("[a")
                    .Append(i)
                    .Append("];");
            }
            else
            {
                graph.Append("anullsrc=r=48000:cl=stereo,atrim=duration=")
                    .Append(inputDurationSeconds(i).ToString("0.###", CultureInfo.InvariantCulture))
                    .Append(",asetpts=PTS-STARTPTS[a")
                    .Append(i)
                    .Append("];");
            }
        }

        for (int i = 0; i < inputCount; i++)
        {
            graph.Append("[v").Append(i).Append("][a").Append(i).Append(']');
        }

        graph.Append("concat=n=")
            .Append(inputCount)
            .Append(":v=1:a=1[vout][aout]");

        return graph.ToString();
    }

    private static OutputFps DetermineOutputFps(IReadOnlyList<ScheduleSlot> slots)
    {
        if (slots.Count == 0)
        {
            return new OutputFps("30000/1001", 29.97003);
        }

        var videoStream = ResolveMediaSource(slots[0].Item)?
            .MediaStreams
            .FirstOrDefault(stream => stream.Type == MediaStreamType.Video);

        var referenceFps = videoStream?.ReferenceFrameRate;
        if (!referenceFps.HasValue || referenceFps.Value <= 0)
        {
            return new OutputFps("30000/1001", 29.97003);
        }

        var chosen = new OutputFps("30000/1001", 29.97003);
        var candidates = new OutputFps[]
        {
            new("24000/1001", 23.976024),
            new("24", 24.0),
            new("25", 25.0),
            new("30000/1001", 29.97003),
            new("30", 30.0),
            new("50", 50.0),
            new("60000/1001", 59.94006),
            new("60", 60.0),
        };

        var smallestDelta = double.MaxValue;

        foreach (var candidate in candidates)
        {
            var delta = System.Math.Abs(referenceFps.Value - candidate.NumericValue);
            if (delta < smallestDelta)
            {
                smallestDelta = delta;
                chosen = candidate;
            }
        }

        return chosen;
    }

    internal static MediaSourceInfo? ResolveMediaSource(BaseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        var signature = MediaSourceCacheSignature.From(item);
        if (MediaSourceCache.TryGetValue(item, out var cached)
            && cached.Signature == signature)
        {
            return cached.MediaSource;
        }

        var mediaSource = item.GetMediaSources(false)
            .FirstOrDefault(source => source.Type != MediaSourceType.Placeholder
                && !string.IsNullOrWhiteSpace(source.Path)
                && source.MediaStreams.Any(stream => stream.Type == MediaStreamType.Video));

        lock (MediaSourceCacheLock)
        {
            if (MediaSourceCache.TryGetValue(item, out cached)
                && cached.Signature == signature)
            {
                return cached.MediaSource;
            }

            MediaSourceCache.Remove(item);
            MediaSourceCache.Add(item, new MediaSourceCacheEntry(signature, mediaSource));
        }

        return mediaSource;
    }

    internal static long? ResolveRuntimeTicks(BaseItem item)
    {
        // Library-backed playable items have a path. Keeping the fallback free of
        // media-source resolution also makes schedule generation safe for the
        // metadata-only BaseItem instances Jellyfin can expose while refreshing.
        var mediaSourceRuntime = string.IsNullOrWhiteSpace(item.Path)
            ? null
            : ResolveMediaSource(item)?.RunTimeTicks;
        return mediaSourceRuntime is > 0 ? mediaSourceRuntime : item.RunTimeTicks;
    }

    internal static void AddInputProtocolArguments(ICollection<string> args, MediaSourceInfo mediaSource)
    {
        if (mediaSource.RequiredHttpHeaders.TryGetValue("User-Agent", out var userAgent))
        {
            args.Add("-user_agent");
            args.Add(ValidateHeaderValue(userAgent, "User-Agent"));
        }

        if (mediaSource.RequiredHttpHeaders.TryGetValue("Referer", out var referer))
        {
            args.Add("-referer");
            args.Add(ValidateHeaderValue(referer, "Referer"));
        }

        if (mediaSource.Protocol == MediaProtocol.Rtsp)
        {
            args.Add("-rtsp_transport");
            args.Add("tcp+udp");
            args.Add("-rtsp_flags");
            args.Add("prefer_tcp");
        }
    }

    private static string ValidateHeaderValue(string value, string headerName)
    {
        if (value.Contains('\r') || value.Contains('\n'))
        {
            throw new InvalidOperationException($"Media source {headerName} contains an invalid line break.");
        }

        return value;
    }

    internal static string BuildInputArgument(Guid itemId, MediaSourceInfo mediaSource, IMediaEncoder mediaEncoder)
        => BuildInputArgument(itemId, mediaSource.Path, mediaSource, mediaEncoder);

    internal static string BuildInputArgument(
        Guid itemId,
        string inputPath,
        MediaSourceInfo mediaSource,
        IMediaEncoder mediaEncoder)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new InvalidOperationException($"Item {itemId} media source {mediaSource.Id} has no path.");
        }

        return NormalizeArgumentForArgumentList(mediaEncoder.GetInputPathArgument(inputPath, mediaSource));
    }

    internal static int FindInputStreamIndex(
        IReadOnlyList<MediaStream> mediaStreams,
        MediaStream streamToFind)
    {
        ArgumentNullException.ThrowIfNull(mediaStreams);
        ArgumentNullException.ThrowIfNull(streamToFind);

        var inputIndex = 0;
        foreach (var stream in mediaStreams)
        {
            if (ReferenceEquals(stream, streamToFind))
            {
                return inputIndex;
            }

            // Jellyfin models streams from a sidecar container with that
            // container's path. Count only streams from the selected input so
            // the result matches EncodingHelper.FindIndex in server core.
            if (string.Equals(stream.Path, streamToFind.Path, StringComparison.Ordinal))
            {
                inputIndex++;
            }
        }

        return -1;
    }

    private static string NormalizeArgumentForArgumentList(string inputArgument)
    {
        if (string.IsNullOrEmpty(inputArgument))
        {
            return inputArgument;
        }

        if (inputArgument.Length >= 2
            && inputArgument[0] == '"'
            && inputArgument[^1] == '"')
        {
            return inputArgument[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal);
        }

        var quotedPathIndex = inputArgument.IndexOf(":\"", System.StringComparison.Ordinal);
        if (quotedPathIndex >= 0 && inputArgument[^1] == '"')
        {
            return (inputArgument.Substring(0, quotedPathIndex + 1)
                + inputArgument.Substring(quotedPathIndex + 2, inputArgument.Length - quotedPathIndex - 3))
                .Replace("\\\"", "\"", StringComparison.Ordinal);
        }

        return inputArgument;
    }

    private readonly record struct OutputFps(string Argument, double NumericValue);

    private sealed record MediaSourceCacheEntry(
        MediaSourceCacheSignature Signature,
        MediaSourceInfo? MediaSource);

    private readonly record struct MediaSourceCacheSignature(
        DateTime DateModified,
        string? Path,
        long? RunTimeTicks)
    {
        public static MediaSourceCacheSignature From(BaseItem item)
            => new(item.DateModified, item.Path, item.RunTimeTicks);
    }
}

internal readonly record struct TvGuideFfmpegStartupTiming(
    double InputSeekSeconds,
    double ReadrateInitialBurstSeconds);
