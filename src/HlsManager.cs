#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Plugins;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

public sealed class HlsManager : IDisposable
{
    internal const int MaximumActiveSessions = 16;
    internal const long MaximumSessionBytes = 512L * 1024 * 1024;
    internal const int StderrTailCapacity = 8192;
    internal const string WebSubtitleSelectionBootstrapFileName = "web_subtitle_selection_bootstrap.vtt";
    // Jellyfin's SubtitleEdit parser rejects a syntactically valid WebVTT file
    // with no cues. This sentinel is far beyond the producer's maximum lifetime,
    // so it makes the generic Stream.js conversion succeed without ever rendering.
    internal const string WebSubtitleSelectionBootstrapDocument =
        "WEBVTT\n\n99:59:59.998 --> 99:59:59.999\n.\n\n";
    // A short initial segment makes the live source available promptly. Jellyfin
    // adds its own client-facing HLS segment when it must transcode, so keeping
    // the producer at one second avoids stacking two multi-second startup waits.
    internal const double SegmentDurationSeconds = 1.0;
    // Keep enough media for a client to recover from a short track-selection
    // stall without changing the one-second live edge or startup cadence.
    internal const int PlaylistWindowSegmentCount = 30;
    internal const int PlaylistDeletionGraceSegmentCount = 2;
    internal static readonly TimeSpan MaximumProducerLifetime = TimeSpan.FromHours(6);

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StopWaitTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CaptionProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly ChannelManager? _channelManager;
    private readonly ScheduleGenerator? _scheduleGenerator;
    private readonly IMediaEncoder? _mediaEncoder;
    private readonly TvGuideSubtitleService? _subtitleService;
    private readonly ILogger<HlsManager> _logger;
    private readonly Func<string, string, HlsSession, CancellationToken, Task> _producer;
    private readonly ConcurrentDictionary<string, HlsSession> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _producerSlots;
    private readonly string _tempRoot;
    private readonly Func<string> _getPublicApiBaseUrl;
    private readonly Timer _cleanupTimer;
    private readonly object _webSubtitleSelectionBootstrapGate = new();
    private readonly Plugin? _plugin;
    private int _disposed;

    public HlsManager(
        ChannelManager channelManager,
        ScheduleGenerator scheduleGenerator,
        IMediaEncoder mediaEncoder,
        IServerApplicationHost appHost,
        IHttpContextAccessor httpContextAccessor,
        TvGuideSubtitleService subtitleService,
        ILogger<HlsManager> logger)
    {
        _channelManager = channelManager;
        _scheduleGenerator = scheduleGenerator;
        _mediaEncoder = mediaEncoder;
        _subtitleService = subtitleService;
        _logger = logger;
        _producer = ProduceLoop;
        _tempRoot = NormalizeDirectory(Path.Combine(Path.GetTempPath(), "tvguide", "hls"));
        _getPublicApiBaseUrl = () => TvGuideApiUrl.GetPublicBaseUrl(appHost, httpContextAccessor);
        _producerSlots = new SemaphoreSlim(MaximumActiveSessions, MaximumActiveSessions);
        CleanupStaleGenerationDirectories();
        _cleanupTimer = new Timer(Cleanup, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        _plugin = Plugin.Instance;
        if (_plugin is not null)
        {
            _plugin.ConfigurationChanged += OnConfigurationChanged;
        }
    }

    internal HlsManager(
        Func<string, string, HlsSession, CancellationToken, Task> producer,
        string tempRoot,
        ILogger<HlsManager> logger,
        int maximumActiveSessions = MaximumActiveSessions,
        string publicApiBaseUrl = "https://jellyfin.test",
        TvGuideSubtitleService? subtitleService = null)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicApiBaseUrl);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumActiveSessions);

        _producer = producer;
        _subtitleService = subtitleService;
        _tempRoot = NormalizeDirectory(tempRoot);
        _getPublicApiBaseUrl = () => publicApiBaseUrl.TrimEnd('/');
        _logger = logger;
        _producerSlots = new SemaphoreSlim(maximumActiveSessions, maximumActiveSessions);
        CleanupStaleGenerationDirectories();
        _cleanupTimer = new Timer(Cleanup, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal string GetOrCreateWebSubtitleSelectionBootstrapPath()
    {
        var path = Path.Combine(_tempRoot, WebSubtitleSelectionBootstrapFileName);
        lock (_webSubtitleSelectionBootstrapGate)
        {
            Directory.CreateDirectory(_tempRoot);
            if (!File.Exists(path)
                || !string.Equals(
                    File.ReadAllText(path),
                    WebSubtitleSelectionBootstrapDocument,
                    StringComparison.Ordinal))
            {
                File.WriteAllText(
                    path,
                    WebSubtitleSelectionBootstrapDocument,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }

        return path;
    }

    /// <summary>
    /// Registers and starts a producer created by Jellyfin's authenticated live-stream open path.
    /// HTTP GET endpoints must only look up this opaque identifier; they must never call this method.
    /// </summary>
    public void StartAuthorizedSession(
        string streamId,
        string channelId,
        CancellationToken startupCancellationToken = default)
        => StartAuthorizedSession(
            streamId,
            channelId,
            TvGuidePlaybackMode.Progressive,
            startupCancellationToken);

    internal void StartAuthorizedSession(
        string streamId,
        string channelId,
        TvGuidePlaybackMode playbackMode,
        CancellationToken startupCancellationToken = default)
    {
        startupCancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!IsOpaqueStreamId(streamId))
        {
            throw new ArgumentException("The HLS stream identifier must be a lowercase opaque GUID.", nameof(streamId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);

        var generationId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var directory = ResolveGenerationDirectory(_tempRoot, generationId);
        var candidate = new HlsSession(
            streamId,
            channelId,
            generationId,
            directory,
            playbackMode);
        if (playbackMode == TvGuidePlaybackMode.DirectWithCaptions
            && _mediaEncoder is not null
            && _subtitleService is not null)
        {
            candidate.SubtitleSegmenter = new TvGuideSubtitleSegmenter(
                directory,
                ProbeFirstVideoPtsAsync,
                _logger,
                candidate.LifetimeCancellationToken,
                candidate.HlsStartNumber,
                candidate.VideoTimeline);
        }

        var session = _sessions.GetOrAdd(streamId, candidate);
        if (!ReferenceEquals(candidate, session))
        {
            candidate.DisposeUnused();
            if (!string.Equals(session.ChannelId, channelId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("An HLS capability cannot be reused for another channel.");
            }

            if (session.PlaybackMode != playbackMode)
            {
                throw new InvalidOperationException("An HLS capability cannot be reused for another playback mode.");
            }
        }

        try
        {
            if (!session.TryStart(_producer, _producerSlots))
            {
                throw new InvalidOperationException("The HLS session is already stopping.");
            }

            session.ObserveProducerCompletion(() => _ = StopCompletedSessionAsync(streamId, session));
            startupCancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            if (ReferenceEquals(candidate, session)
                && ((ICollection<KeyValuePair<string, HlsSession>>)_sessions).Remove(
                    new KeyValuePair<string, HlsSession>(streamId, session)))
            {
                StopRemovedSessionAsync(session).GetAwaiter().GetResult();
            }

            throw;
        }

        _logger.LogInformation(
            "HLS session opened for channel {ChannelId} in generation {GenerationId}",
            channelId,
            session.GenerationId);
    }

    public string GetStreamUrl(string streamId)
        => BuildPublicUrl(streamId, "stream.m3u8");

    public async Task StopSessionAsync(string streamId)
    {
        if (!_sessions.TryRemove(streamId, out var session))
        {
            return;
        }

        await StopRemovedSessionAsync(session).ConfigureAwait(false);
    }

    private async Task StopRemovedSessionAsync(HlsSession session)
    {
        var completion = CompleteStopAsync(session);
        if (await Task.WhenAny(completion, Task.Delay(StopWaitTimeout)).ConfigureAwait(false) != completion)
        {
            _logger.LogWarning(
                "Timed out waiting for HLS generation {GenerationId} to stop; cleanup will continue in the background",
                session.GenerationId);
            _ = ObserveBackgroundStopAsync(completion, session.GenerationId);
            return;
        }

        await completion.ConfigureAwait(false);
    }

    public void StopAllSessions()
    {
        var stopTasks = _sessions.Keys.Select(StopSessionAsync).ToArray();
        Task.WhenAll(stopTasks).GetAwaiter().GetResult();
    }

    public void StopChannelSession(string channelId)
    {
        var stopTasks = _sessions
            .Where(entry => string.Equals(entry.Value.ChannelId, channelId, StringComparison.OrdinalIgnoreCase))
            .Select(entry => StopSessionAsync(entry.Key))
            .ToArray();
        Task.WhenAll(stopTasks).GetAwaiter().GetResult();
    }

    internal bool TryAcquireSession(string streamId, out HlsSessionLease lease)
    {
        lease = null!;
        if (!IsOpaqueStreamId(streamId)
            || !_sessions.TryGetValue(streamId, out var session)
            || !session.TryAcquireRequest())
        {
            return false;
        }

        lease = new HlsSessionLease(session);
        return true;
    }

    internal bool IsSessionAvailable(string streamId)
    {
        if (!TryAcquireSession(streamId, out var lease))
        {
            return false;
        }

        using (lease)
        {
            return !lease.ProducerCompleted;
        }
    }

    internal bool TryOpenSegment(string streamId, string segmentName, out Stream stream)
    {
        stream = Stream.Null;
        if (!TryAcquireSession(streamId, out var lease))
        {
            return false;
        }

        if (!TryResolveSegmentPath(lease.Directory, segmentName, out var path))
        {
            lease.Dispose();
            return false;
        }

        try
        {
            stream = new SessionFileStream(path, lease);
            return true;
        }
        catch (IOException)
        {
            lease.Dispose();
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            lease.Dispose();
            return false;
        }
    }

    internal static bool IsOpaqueStreamId(string? streamId)
    {
        if (streamId is null || streamId.Length != 32)
        {
            return false;
        }

        foreach (var character in streamId)
        {
            if (!((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryResolveSegmentPath(string directory, string segmentName, out string path)
    {
        path = string.Empty;
        if (!IsCleanSegmentName(segmentName))
        {
            return false;
        }

        var normalizedDirectory = NormalizeDirectory(directory);
        var candidate = Path.GetFullPath(Path.Combine(normalizedDirectory, segmentName));
        if (!candidate.StartsWith(normalizedDirectory, PathComparison))
        {
            return false;
        }

        path = candidate;
        return true;
    }

    internal static bool IsCleanSegmentName(string? segmentName)
    {
        const string prefix = "seg_clean_";
        const string suffix = ".ts";
        if (segmentName is null
            || !segmentName.StartsWith(prefix, StringComparison.Ordinal)
            || !segmentName.EndsWith(suffix, StringComparison.Ordinal)
            || segmentName.Length == prefix.Length + suffix.Length
            || segmentName.Length > prefix.Length + 20 + suffix.Length)
        {
            return false;
        }

        for (var index = prefix.Length; index < segmentName.Length - suffix.Length; index++)
        {
            if (segmentName[index] < '0' || segmentName[index] > '9')
            {
                return false;
            }
        }

        return true;
    }

    internal static string ResolveGenerationDirectory(string root, string generationId)
    {
        if (!IsOpaqueStreamId(generationId))
        {
            throw new ArgumentException("The generation identifier must be a lowercase opaque GUID.", nameof(generationId));
        }

        var normalizedRoot = NormalizeDirectory(root);
        var directory = Path.GetFullPath(Path.Combine(normalizedRoot, generationId));
        if (!directory.StartsWith(normalizedRoot, PathComparison))
        {
            throw new InvalidOperationException("The HLS generation directory escaped the configured root.");
        }

        return directory;
    }

    internal static void AddHlsMuxerArguments(
        ICollection<string> args,
        HlsSession session,
        double outputTimestampOffsetSeconds = 0)
    {
        if (!double.IsFinite(outputTimestampOffsetSeconds) || outputTimestampOffsetSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(outputTimestampOffsetSeconds),
                outputTimestampOffsetSeconds,
                "The HLS output timestamp offset must be finite and non-negative.");
        }

        // Jellyfin's client-facing HLS transcode always uses -copyts. Keep the
        // transport clock continuous when this append-list producer starts a new
        // FFmpeg process for the next scheduled item; an HLS discontinuity alone
        // does not stop the outer FFmpeg process from receiving timestamps that
        // jump back to zero.
        args.Add("-output_ts_offset");
        args.Add(outputTimestampOffsetSeconds.ToString("F6", CultureInfo.InvariantCulture));
        // MPEG-TS otherwise starts around 1.4 seconds into its clock. Keep the
        // transport close to zero while still probing the actual first packet
        // for the WebVTT timestamp map.
        args.Add("-muxdelay");
        args.Add("0");
        args.Add("-muxpreload");
        args.Add("0");
        args.Add("-f");
        args.Add("hls");
        args.Add("-hls_time");
        args.Add(SegmentDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        args.Add("-hls_list_size");
        args.Add(PlaylistWindowSegmentCount.ToString(CultureInfo.InvariantCulture));
        args.Add("-hls_delete_threshold");
        args.Add(PlaylistDeletionGraceSegmentCount.ToString(CultureInfo.InvariantCulture));
        args.Add("-start_number");
        args.Add(session.HlsStartNumber.ToString(CultureInfo.InvariantCulture));
        args.Add("-hls_flags");
        // Program-date-time anchors give alternate renditions an explicit
        // common wall-clock timeline. Hls.js otherwise has to infer subtitle
        // sliding from two independently refreshed live-playlist snapshots and
        // can reject every subtitle fragment as outside the main presentation.
        var hlsFlags = "temp_file+independent_segments+delete_segments+append_list+omit_endlist";
        var playlistPath = TvGuideHlsPlaylist.GetVariantPlaylistPath(
            session.Directory,
            TvGuideHlsPlaylist.CleanVariantName);
        if (TvGuideHlsPlaylist.TryReadSnapshot(playlistPath, out _))
        {
            // Every later FFmpeg process starts a new encoded epoch and must mark
            // the boundary it appends. A leading discontinuity on the
            // first-ever epoch can strand Media3's optional WebVTT track while
            // it waits for a timestamp adjuster that the main track never owns.
            hlsFlags += "+discont_start";
        }

        args.Add(hlsFlags + "+program_date_time");
        args.Add("-hls_base_url");
        // Keep segment references on the origin and base path used to fetch the
        // variant playlist, including when Jellyfin is behind a reverse proxy.
        args.Add("./");
        args.Add("-hls_segment_filename");
        args.Add(Path.Combine(session.Directory, "seg_clean_%d.ts"));
        args.Add(Path.Combine(session.Directory, "video_clean.m3u8"));
    }

    internal static string BuildMasterPlaylist(
        string streamId,
        int bandwidth,
        int width,
        int height,
        TvGuideSubtitleTrack? subtitleTrack = null,
        bool useJellyfinWebTextTrackIdentity = false)
    {
        if (!IsOpaqueStreamId(streamId))
        {
            throw new ArgumentException("Invalid HLS stream identifier.", nameof(streamId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bandwidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var builder = new StringBuilder()
            .AppendLine("#EXTM3U")
            .AppendLine(subtitleTrack is null ? "#EXT-X-VERSION:3" : "#EXT-X-VERSION:6")
            .AppendLine("#EXT-X-INDEPENDENT-SEGMENTS");

        if (subtitleTrack is not null)
        {
            // Jellyfin Web creates an addTextTrack() entry named "manualTrack"
            // when subtitle selection wins the race with HLS manifest parsing.
            // TextTrack entries cannot be removed, so a later HLS load otherwise
            // creates a second English track while Jellyfin continues updating
            // slot zero. Give browser HLS the exact identity of that reusable
            // entry. The logical MediaStream still carries the user-facing
            // language/title, and native clients receive those values below.
            var hlsTrackTitle = useJellyfinWebTextTrackIdentity
                ? "manualTrack"
                : subtitleTrack.Title ?? "Subtitles";
            var hlsLanguage = useJellyfinWebTextTrackIdentity
                ? "und"
                : GetHlsLanguageTag(subtitleTrack.Language);
            builder.Append("#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"tvguide-subs\",NAME=\"")
                .Append(EscapeHlsQuotedString(hlsTrackTitle))
                .Append("\",LANGUAGE=\"")
                .Append(EscapeHlsQuotedString(hlsLanguage))
                .Append("\",DEFAULT=NO,AUTOSELECT=NO,FORCED=NO,URI=\"subtitles/")
                .Append(subtitleTrack.Index.ToString(CultureInfo.InvariantCulture))
                .AppendLine("/playlist.m3u8\"");
        }

        builder.Append("#EXT-X-STREAM-INF:BANDWIDTH=")
            .Append(bandwidth.ToString(CultureInfo.InvariantCulture))
            .Append(",RESOLUTION=")
            .Append(width.ToString(CultureInfo.InvariantCulture))
            .Append('x')
            .Append(height.ToString(CultureInfo.InvariantCulture))
            // TvGuide removes inherited A53 caption side data before encoding.
            // Explicit NONE also prevents HLS clients such as Media3 from
            // synthesizing a default CEA-608 group ahead of the WebVTT group.
            .Append(",CLOSED-CAPTIONS=NONE");
        if (subtitleTrack is not null)
        {
            builder.Append(",SUBTITLES=\"tvguide-subs\"");
        }

        return builder.AppendLine()
            // A relative child playlist preserves the public scheme, host, and
            // configured Jellyfin base path from the master-playlist request.
            .AppendLine("video.m3u8")
            .ToString();
    }

    internal static string EscapeHlsQuotedString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            // Attribute-list quoted strings cannot span lines. Drop all C0/DEL
            // controls so configuration text cannot inject another HLS tag.
            if (character < ' ' || character == '\u007f')
            {
                continue;
            }

            // HLS does not define C-style escaping inside quoted attribute
            // values. Use display-safe characters that cannot terminate the
            // attribute or be interpreted as an escape by a client parser.
            if (character == '"')
            {
                builder.Append('\'');
                continue;
            }

            builder.Append(character == '\\' ? '/' : character);
        }

        return builder.ToString();
    }

    private static string GetHlsLanguageTag(string? language)
    {
        if (!string.IsNullOrWhiteSpace(language))
        {
            foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
            {
                if (string.Equals(
                        culture.ThreeLetterISOLanguageName,
                        language,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return culture.TwoLetterISOLanguageName;
                }
            }

            var candidate = language.Trim();
            return IsRfc5646LanguageTag(candidate) ? candidate : "und";
        }

        return "und";
    }

    private static bool IsRfc5646LanguageTag(string value)
    {
        var subtags = value.Split('-', StringSplitOptions.None);
        if (subtags.Length == 0
            || !IsAsciiAlpha(subtags[0])
            || (subtags[0].Length is < 2 or > 8
                && !string.Equals(subtags[0], "i", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(subtags[0], "x", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return subtags.Skip(1).All(subtag =>
            subtag.Length is >= 1 and <= 8
            && subtag.All(character => IsAsciiAlphaNumeric(character)));
    }

    private static bool IsAsciiAlpha(string value)
        => value.Length > 0 && value.All(character =>
            character is >= 'A' and <= 'Z' or >= 'a' and <= 'z');

    private static bool IsAsciiAlphaNumeric(char character)
        => character is >= 'A' and <= 'Z'
            or >= 'a' and <= 'z'
            or >= '0' and <= '9';

    private string BuildPublicUrl(string streamId, string relativePath)
    {
        if (!IsOpaqueStreamId(streamId))
        {
            throw new InvalidOperationException("The HLS URL cannot be built for an invalid stream identifier.");
        }

        return $"{_getPublicApiBaseUrl()}/api/tvguide/hls/{streamId}/{relativePath}";
    }

    private async Task ProduceLoop(string streamId, string channelId, HlsSession session, CancellationToken cancellationToken)
    {
        if (_channelManager is null
            || _scheduleGenerator is null
            || _mediaEncoder is null
            || _subtitleService is null)
        {
            throw new InvalidOperationException("The production HLS dependencies are unavailable.");
        }

        try
        {
            var initialItems = _channelManager.ResolveItemsForChannel(channelId, cancellationToken);
            if (initialItems.Count == 0)
            {
                _logger.LogWarning("HLS producer for {ChannelId}: no items found", channelId);
                return;
            }

            var initialItemFingerprint = ScheduleGenerator.ComputeItemFingerprint(
                initialItems,
                cancellationToken);
            var producerEndUtc = DateTime.UtcNow + MaximumProducerLifetime;

            while (!cancellationToken.IsCancellationRequested && DateTime.UtcNow < producerEndUtc)
            {
                var currentItems = _channelManager.ResolveItemsForChannel(channelId, cancellationToken);
                if (!IsScheduleSnapshotCurrent(
                        initialItemFingerprint,
                        currentItems,
                        cancellationToken))
                {
                    _logger.LogInformation(
                        "HLS producer for {ChannelId} detected a schedule membership or media-source change; revoking the generation before its next program",
                        channelId);
                    return;
                }

                var now = DateTime.UtcNow;
                var slots = _scheduleGenerator.GetSlotsFromNow(
                    channelId,
                    currentItems,
                    now,
                    1,
                    cancellationToken);
                if (slots.Count == 0)
                {
                    return;
                }

                var slot = slots[0];
                if (now < slot.StartUtc)
                {
                    await Task.Delay(slot.StartUtc - now, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var programSlots = new[] { slot };
                var seekSeconds = Math.Max(0, (now - slot.StartUtc).TotalSeconds);
                var startupTiming = TvGuideFfmpeg.GetStartupTiming(seekSeconds);
                var outputTimestampOffsetSeconds = session.GetPresentationTimestampOffsetSeconds(
                    slot.StartUtc.AddSeconds(startupTiming.InputSeekSeconds));
                _logger.LogInformation(
                    "HLS producing {Count} slots for {ChannelId}, first: {Name} at {Seek:F0}s from {InputSeek:F3}s with a {StartupBurst:F3}s startup burst and {TimestampOffset:F3}s presentation offset",
                    programSlots.Length,
                    channelId,
                    programSlots[0].Item.Name,
                    seekSeconds,
                    startupTiming.InputSeekSeconds,
                    startupTiming.ReadrateInitialBurstSeconds,
                    outputTimestampOffsetSeconds);

                if (session.SubtitleSegmenter is not null)
                {
                    // Preparation begins before FFmpeg but is deliberately not
                    // awaited. Late or failed captions become immutable gaps.
                    session.SubtitleSegmenter.BeginEpoch(
                        _subtitleService.CreateCaptionEpoch(
                            slot,
                            startupTiming.InputSeekSeconds,
                            cancellationToken));
                }

                var succeeded = await RunPlaylistFfmpeg(
                        streamId,
                        channelId,
                        programSlots,
                        startupTiming,
                        outputTimestampOffsetSeconds,
                        session,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                if (!succeeded)
                {
                    var resumeAt = programSlots[0].EndUtc;
                    var remaining = resumeAt - DateTime.UtcNow;
                    _logger.LogWarning(
                        "Skipping unplayable scheduled item {ItemId} on {ChannelId}; the producer will resume at {ResumeAt}",
                        programSlots[0].Item.Id,
                        channelId,
                        resumeAt);
                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }

                // FFmpeg normally runs at wall-clock rate, but do not restart the
                // same slot if it finishes a little early because of timestamp
                // rounding or a short source stream.
                var untilSlotEnd = programSlots[0].EndUtc - DateTime.UtcNow;
                if (untilSlotEnd > TimeSpan.Zero)
                {
                    await Task.Delay(untilSlotEnd, cancellationToken).ConfigureAwait(false);
                }

                // Keep process churn away from the exact boundary while retaining
                // the immutable schedule/subtitle snapshot for this capability.
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation(
                    "HLS producer for {ChannelId} reached its lifetime boundary at {ProducerEndUtc}",
                    channelId,
                    producerEndUtc);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("HLS producer for {ChannelId}: cancelled", channelId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HLS producer for {ChannelId}: unexpected error", channelId);
        }
    }

    internal static bool IsScheduleSnapshotCurrent(
        string initialFingerprint,
        IReadOnlyList<BaseItem> currentItems,
        CancellationToken cancellationToken = default)
        => currentItems.Count > 0
            && string.Equals(
                initialFingerprint,
                ScheduleGenerator.ComputeItemFingerprint(currentItems, cancellationToken),
                StringComparison.Ordinal);

    private async Task<bool> RunPlaylistFfmpeg(
        string streamId,
        string channelId,
        IReadOnlyList<ScheduleSlot> slots,
        TvGuideFfmpegStartupTiming startupTiming,
        double outputTimestampOffsetSeconds,
        HlsSession session,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RunPlaylistFfmpegCore(
                    streamId,
                    channelId,
                    slots,
                    startupTiming,
                    outputTimestampOffsetSeconds,
                    session,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unable to start or run HLS FFmpeg for scheduled item {ItemId} on {ChannelId}",
                slots[0].Item.Id,
                channelId);
            return false;
        }
    }

    private async Task<bool> RunPlaylistFfmpegCore(
        string streamId,
        string channelId,
        IReadOnlyList<ScheduleSlot> slots,
        TvGuideFfmpegStartupTiming startupTiming,
        double outputTimestampOffsetSeconds,
        HlsSession session,
        CancellationToken cancellationToken)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _mediaEncoder!.EncoderPath,
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };

        using (process)
        {
            var args = process.StartInfo.ArgumentList;
            var config = Plugin.GetCurrentConfiguration();
            args.Add("-nostdin");
            args.Add("-loglevel");
            args.Add("warning");
            args.Add("-err_detect");
            args.Add("ignore_err");
            args.Add("-fflags");
            args.Add("+discardcorrupt+genpts");
            TvGuideFfmpeg.AddNormalizedConcatInputs(
                args,
                slots,
                startupTiming.InputSeekSeconds,
                startupTiming.ReadrateInitialBurstSeconds,
                _mediaEncoder,
                config);
            TvGuideFfmpeg.AddNormalizedOutputEncoding(
                args,
                slots,
                config,
                firstInputSeekSeconds: startupTiming.InputSeekSeconds);
            AddHlsMuxerArguments(args, session, outputTimestampOffsetSeconds);

            process.Start();
            if (!session.TrySetCurrentProcess(process))
            {
                TryKill(process);
            }

            var stderrTail = new BoundedTextBuffer(StderrTailCapacity);
            var stderrTask = ConsumeStandardErrorAsync(process, stderrTail);
            using var subtitleMonitorCancellation =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var subtitleMonitorTask = session.SubtitleSegmenter is null
                ? Task.CompletedTask
                : MonitorSubtitlePlaylistAsync(
                    process,
                    session.SubtitleSegmenter,
                    subtitleMonitorCancellation.Token);

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
            }
            finally
            {
                try
                {
                    TryKill(process);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    await stderrTask.ConfigureAwait(false);
                    subtitleMonitorCancellation.Cancel();
                    try
                    {
                        await subtitleMonitorTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (subtitleMonitorCancellation.IsCancellationRequested)
                    {
                    }

                    if (!cancellationToken.IsCancellationRequested
                        && session.SubtitleSegmenter is not null)
                    {
                        try
                        {
                            await session.SubtitleSegmenter
                                .SynchronizeAsync(cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogDebug(ex, "Final TvGuide subtitle playlist synchronization failed");
                        }
                    }
                }
                finally
                {
                    session.ClearCurrentProcess(process);
                }
            }

            var exitCode = process.ExitCode;
            if (exitCode != 0 && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(
                    "HLS FFmpeg for {ChannelId} exited {ExitCode}. stderr tail: {Stderr}",
                    channelId,
                    exitCode,
                    stderrTail.ToString());
                return false;
            }

            _logger.LogDebug("HLS FFmpeg for {ChannelId} exited {ExitCode}", channelId, exitCode);
            return !cancellationToken.IsCancellationRequested;
        }
    }

    private static async Task ConsumeStandardErrorAsync(Process process, BoundedTextBuffer tail)
        => await ConsumeTextReaderAsync(process.StandardError, tail).ConfigureAwait(false);

    private static async Task ConsumeTextReaderAsync(TextReader reader, BoundedTextBuffer tail)
    {
        var buffer = new char[1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            tail.Append(buffer.AsSpan(0, read));
        }
    }

    private async Task MonitorSubtitlePlaylistAsync(
        Process videoProcess,
        TvGuideSubtitleSegmenter segmenter,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !videoProcess.HasExited)
        {
            try
            {
                await segmenter.SynchronizeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Caption mirroring is failure-independent from the video
                // process. On-demand synchronization gets another attempt.
                _logger.LogDebug(ex, "TvGuide subtitle playlist synchronization failed");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<long?> ProbeFirstVideoPtsAsync(
        string segmentPath,
        CancellationToken cancellationToken)
    {
        if (_mediaEncoder is null || string.IsNullOrWhiteSpace(_mediaEncoder.ProbePath))
        {
            return null;
        }

        using var process = new Process
        {
            StartInfo = CreateFirstVideoPtsProbeStartInfo(
                _mediaEncoder.ProbePath,
                segmentPath),
        };

        process.Start();
        var stdout = new BoundedTextBuffer(1024);
        var stderr = new BoundedTextBuffer(1024);
        var stdoutTask = ConsumeTextReaderAsync(process.StandardOutput, stdout);
        var stderrTask = ConsumeTextReaderAsync(process.StandardError, stderr);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CaptionProbeTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            _logger.LogDebug(
                "TvGuide caption timestamp probe exceeded its {TimeoutMilliseconds}ms deadline",
                CaptionProbeTimeout.TotalMilliseconds);
            return null;
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        finally
        {
            TryKill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }

        if (process.ExitCode != 0)
        {
            _logger.LogDebug(
                "TvGuide caption timestamp probe exited with code {ExitCode}",
                process.ExitCode);
            return null;
        }

        var firstLine = stdout.ToString()
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        var firstField = firstLine?.Split(',', StringSplitOptions.TrimEntries).FirstOrDefault();
        return long.TryParse(firstField, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pts)
            ? pts
            : null;
    }

    internal static ProcessStartInfo CreateFirstVideoPtsProbeStartInfo(
        string probePath,
        string segmentPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(probePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentPath);

        var startInfo = new ProcessStartInfo
        {
            FileName = probePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var args = startInfo.ArgumentList;
        args.Add("-v");
        args.Add("error");
        // A completed one-second MPEG-TS segment already has PAT/PMT metadata
        // near its beginning. Bound generic stream analysis so ffprobe reaches
        // the first video PES packet well inside the caption-probe deadline.
        args.Add("-analyzeduration");
        args.Add(TvGuideFfmpeg.LiveInputAnalyzeDurationMicroseconds.ToString(CultureInfo.InvariantCulture));
        args.Add("-probesize");
        args.Add(TvGuideFfmpeg.LiveInputProbeSizeBytes.ToString(CultureInfo.InvariantCulture));
        args.Add("-select_streams");
        args.Add("v:0");
        args.Add("-read_intervals");
        args.Add("%+#1");
        args.Add("-show_entries");
        args.Add("packet=pts");
        args.Add("-of");
        args.Add("csv=p=0");
        args.Add(segmentPath);
        return startInfo;
    }

    private async Task CompleteStopAsync(HlsSession session)
    {
        var producerTask = session.BeginStop();
        try
        {
            try
            {
                await producerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug(
                    "HLS producer task was cancelled while stopping generation {GenerationId}",
                    session.GenerationId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "HLS producer task faulted while stopping generation {GenerationId}; waiting for active requests before cleanup",
                    session.GenerationId);
            }

            // A producer fault must not bypass this ownership barrier: an ASP.NET
            // FileStreamResult may still be reading a segment from the generation.
            await session.RequestsDrained.ConfigureAwait(false);
        }
        finally
        {
            CleanupSession(session);
        }
    }

    private async Task StopCompletedSessionAsync(string streamId, HlsSession session)
    {
        try
        {
            if (((ICollection<KeyValuePair<string, HlsSession>>)_sessions).Remove(
                    new KeyValuePair<string, HlsSession>(streamId, session)))
            {
                await StopRemovedSessionAsync(session).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up completed HLS generation {GenerationId}", session.GenerationId);
        }
    }

    private async Task ObserveBackgroundStopAsync(Task completion, string generationId)
    {
        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background cleanup failed for HLS generation {GenerationId}", generationId);
        }
    }

    private void CleanupSession(HlsSession session)
    {
        if (!session.TryBeginCleanup())
        {
            return;
        }

        try
        {
            if (Directory.Exists(session.Directory))
            {
                Directory.Delete(session.Directory, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up HLS generation directory {Directory}", session.Directory);
        }
        finally
        {
            if (session.TryReleaseProducerSlot())
            {
                _producerSlots.Release();
            }

            session.DisposeAfterStop();
        }

        _logger.LogInformation(
            "HLS session stopped for channel {ChannelId}, generation {GenerationId}",
            session.ChannelId,
            session.GenerationId);
    }

    private void Cleanup(object? state)
    {
        foreach (var (streamId, session) in _sessions)
        {
            var idle = DateTime.UtcNow - session.LastAccessUtc > IdleTimeout;
            var overQuota = TryGetDirectorySize(session.Directory, out var bytes) && bytes > MaximumSessionBytes;
            if (!idle && !overQuota)
            {
                continue;
            }

            if (overQuota)
            {
                _logger.LogWarning(
                    "Stopping HLS generation {GenerationId}: directory size {Bytes} exceeds quota {Quota}",
                    session.GenerationId,
                    bytes,
                    MaximumSessionBytes);
            }
            else
            {
                _logger.LogInformation("HLS session idle timeout for channel {ChannelId}", session.ChannelId);
            }

            _ = StopSessionAsync(streamId);
        }
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration configuration)
    {
        var streamIds = _sessions.Keys.ToArray();
        if (streamIds.Length == 0)
        {
            return;
        }

        _logger.LogInformation("TvGuide configuration changed; rotating {Count} active HLS sessions", streamIds.Length);
        _ = StopSessionsAfterConfigurationChangeAsync(streamIds);
    }

    private async Task StopSessionsAfterConfigurationChangeAsync(IReadOnlyList<string> streamIds)
    {
        try
        {
            await Task.WhenAll(streamIds.Select(StopSessionAsync)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to rotate one or more HLS sessions after configuration changed");
        }
    }

    private static bool TryGetDirectorySize(string directory, out long bytes)
    {
        bytes = 0;
        try
        {
            if (!Directory.Exists(directory))
            {
                return true;
            }

            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                bytes += new FileInfo(path).Length;
                if (bytes > MaximumSessionBytes)
                {
                    break;
                }
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void CleanupStaleGenerationDirectories()
    {
        if (!Directory.Exists(_tempRoot))
        {
            return;
        }

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_tempRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var generationId = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
                if (!IsOpaqueStreamId(generationId))
                {
                    continue;
                }

                var expected = ResolveGenerationDirectory(_tempRoot, generationId);
                if (!string.Equals(
                        Path.GetFullPath(directory),
                        Path.GetFullPath(expected),
                        PathComparison))
                {
                    continue;
                }

                try
                {
                    var info = new DirectoryInfo(directory);
                    if (info.LinkTarget is not null)
                    {
                        info.Delete();
                    }
                    else
                    {
                        Directory.Delete(directory, recursive: true);
                    }

                    _logger.LogInformation("Removed stale TvGuide HLS generation {GenerationId}", generationId);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Failed to remove stale HLS generation {GenerationId}", generationId);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to inspect the TvGuide HLS temporary root {Root}", _tempRoot);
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
            // Teardown will continue waiting; do not delete the generation early.
        }
    }

    private static string NormalizeDirectory(string directory)
    {
        var fullPath = Path.GetFullPath(directory);
        return Path.EndsInDirectorySeparator(fullPath) ? fullPath : fullPath + Path.DirectorySeparatorChar;
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cleanupTimer.Dispose();
        if (_plugin is not null)
        {
            _plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        StopAllSessions();
    }

    internal sealed class HlsSession
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellationTokenSource = new();
        private readonly TaskCompletionSource _requestsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _producerTask;
        private Process? _currentProcess;
        private int _requestCount;
        private int _producerSlotHeld;
        private int _cleanupStarted;
        private int _completionObserverRegistered;
        private bool _stopping;
        private DateTime? _presentationOriginUtc;
        private long _lastAccessTicks = DateTime.UtcNow.Ticks;

        public HlsSession(string streamId, string channelId, string generationId, string directory)
            : this(
                streamId,
                channelId,
                generationId,
                directory,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                TvGuidePlaybackMode.Progressive)
        {
        }

        internal HlsSession(
            string streamId,
            string channelId,
            string generationId,
            string directory,
            TvGuidePlaybackMode playbackMode)
            : this(
                streamId,
                channelId,
                generationId,
                directory,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                playbackMode)
        {
        }

        internal HlsSession(
            string streamId,
            string channelId,
            string generationId,
            string directory,
            long hlsStartNumber,
            TvGuidePlaybackMode playbackMode = TvGuidePlaybackMode.Progressive)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(hlsStartNumber);
            StreamId = streamId;
            ChannelId = channelId;
            GenerationId = generationId;
            Directory = directory;
            HlsStartNumber = hlsStartNumber;
            PlaybackMode = playbackMode;
            CaptionTrack = playbackMode == TvGuidePlaybackMode.DirectWithCaptions
                ? TvGuideSubtitleService.CreateLogicalTrack(
                    Plugin.GetCurrentConfiguration().GetEffectiveClosedCaptionLanguage())
                : null;
        }

        public string StreamId { get; }

        public string ChannelId { get; }

        public string GenerationId { get; }

        public string Directory { get; }

        public TvGuidePlaybackMode PlaybackMode { get; }

        public TvGuideSubtitleTrack? CaptionTrack { get; }

        internal CancellationToken LifetimeCancellationToken => _cancellationTokenSource.Token;

        internal TvGuideSubtitleSegmenter? SubtitleSegmenter { get; set; }

        internal TvGuideHlsPlaylistTimeline VideoTimeline { get; } = new();

        // append_list reads the prior playlist and advances from this generation's
        // original sequence origin. Changing it between FFmpeg batches can create
        // discontinuous or colliding segment numbers at program boundaries.
        public long HlsStartNumber { get; }

        public DateTime LastAccessUtc => new(Interlocked.Read(ref _lastAccessTicks), DateTimeKind.Utc);

        public Task RequestsDrained => _requestsDrained.Task;

        internal double GetPresentationTimestampOffsetSeconds(DateTime presentationStartUtc)
        {
            if (presentationStartUtc.Kind != DateTimeKind.Utc)
            {
                throw new ArgumentException(
                    "The presentation timestamp origin must be expressed in UTC.",
                    nameof(presentationStartUtc));
            }

            lock (_gate)
            {
                _presentationOriginUtc ??= presentationStartUtc;
                var offsetSeconds = (presentationStartUtc - _presentationOriginUtc.Value).TotalSeconds;
                if (offsetSeconds < 0)
                {
                    throw new InvalidOperationException(
                        "The live presentation timeline cannot move backward between producer batches.");
                }

                return offsetSeconds;
            }
        }

        public bool ProducerCompleted
        {
            get
            {
                lock (_gate)
                {
                    return _producerTask?.IsCompleted ?? false;
                }
            }
        }

        public bool TryStart(
            Func<string, string, HlsSession, CancellationToken, Task> producer,
            SemaphoreSlim producerSlots)
        {
            lock (_gate)
            {
                if (_stopping)
                {
                    return false;
                }

                if (_producerTask is not null)
                {
                    return true;
                }

                if (!producerSlots.Wait(0))
                {
                    throw new InvalidOperationException("The TvGuide HLS producer limit has been reached.");
                }

                _producerSlotHeld = 1;
                try
                {
                    System.IO.Directory.CreateDirectory(Directory);
                    _cancellationTokenSource.CancelAfter(MaximumProducerLifetime);
                    _producerTask = Task.Run(
                        () => producer(StreamId, ChannelId, this, _cancellationTokenSource.Token),
                        CancellationToken.None);
                    return true;
                }
                catch
                {
                    _producerSlotHeld = 0;
                    producerSlots.Release();
                    throw;
                }
            }
        }

        public void ObserveProducerCompletion(Action callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            Task producerTask;
            lock (_gate)
            {
                if (_producerTask is null
                    || Interlocked.Exchange(ref _completionObserverRegistered, 1) != 0)
                {
                    return;
                }

                producerTask = _producerTask;
            }

            _ = producerTask.ContinueWith(
                static (_, state) => ((Action)state!).Invoke(),
                callback,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public bool TryAcquireRequest()
        {
            lock (_gate)
            {
                if (_stopping)
                {
                    return false;
                }

                _requestCount++;
                Interlocked.Exchange(ref _lastAccessTicks, DateTime.UtcNow.Ticks);
                return true;
            }
        }

        public void ReleaseRequest()
        {
            lock (_gate)
            {
                if (_requestCount <= 0)
                {
                    throw new InvalidOperationException("The HLS request lease was released more than once.");
                }

                _requestCount--;
                if (_stopping && _requestCount == 0)
                {
                    _requestsDrained.TrySetResult();
                }
            }
        }

        public bool TrySetCurrentProcess(Process process)
        {
            lock (_gate)
            {
                if (_stopping)
                {
                    return false;
                }

                _currentProcess = process;
                return true;
            }
        }

        public void ClearCurrentProcess(Process process)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_currentProcess, process))
                {
                    _currentProcess = null;
                }
            }
        }

        public Task BeginStop()
        {
            lock (_gate)
            {
                if (!_stopping)
                {
                    _stopping = true;
                    _cancellationTokenSource.Cancel();
                    if (_currentProcess is not null)
                    {
                        TryKill(_currentProcess);
                    }
                }

                if (_requestCount == 0)
                {
                    _requestsDrained.TrySetResult();
                }

                return _producerTask ?? Task.CompletedTask;
            }
        }

        public bool TryReleaseProducerSlot()
            => Interlocked.Exchange(ref _producerSlotHeld, 0) != 0;

        public bool TryBeginCleanup()
            => Interlocked.Exchange(ref _cleanupStarted, 1) == 0;

        public void DisposeUnused()
        {
            SubtitleSegmenter?.Dispose();
            _cancellationTokenSource.Dispose();
        }

        public void DisposeAfterStop()
        {
            SubtitleSegmenter?.Dispose();
            _cancellationTokenSource.Dispose();
        }

    }

    internal sealed class HlsSessionLease : IDisposable
    {
        private HlsSession? _session;

        public HlsSessionLease(HlsSession session)
        {
            _session = session;
        }

        public string Directory => _session?.Directory ?? throw new ObjectDisposedException(nameof(HlsSessionLease));

        public TvGuideSubtitleTrack? CaptionTrack
        {
            get
            {
                var session = _session ?? throw new ObjectDisposedException(nameof(HlsSessionLease));
                return session.CaptionTrack;
            }
        }

        public bool ProducerCompleted => _session?.ProducerCompleted ?? true;

        public bool TryReadVideoPlaylist(string path, out byte[] playlist)
        {
            playlist = Array.Empty<byte>();
            var session = _session;
            return session is not null
                && session.VideoTimeline.TryReadPlaylist(path, out playlist);
        }

        public Task<bool> SynchronizeSubtitlesAsync(CancellationToken cancellationToken)
        {
            var segmenter = _session?.SubtitleSegmenter;
            return segmenter is null
                ? Task.FromResult(false)
                : segmenter.SynchronizeAsync(cancellationToken);
        }

        public bool TryOpenSubtitlePlaylist(out Stream stream)
        {
            stream = Stream.Null;
            var segmenter = _session?.SubtitleSegmenter;
            if (segmenter is null || !segmenter.TryGetPlaylistPath(out var path))
            {
                return false;
            }

            return TryOpenOwnedFile(path, out stream);
        }

        public bool TryOpenSubtitleSegment(long sequence, out Stream stream)
        {
            stream = Stream.Null;
            var segmenter = _session?.SubtitleSegmenter;
            if (segmenter is null || !segmenter.TryGetSegmentPath(sequence, out var path))
            {
                return false;
            }

            return TryOpenOwnedFile(path, out stream);
        }

        private bool TryOpenOwnedFile(string path, out Stream stream)
        {
            stream = Stream.Null;
            try
            {
                stream = new SessionFileStream(path, this);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            var session = Interlocked.Exchange(ref _session, null);
            session?.ReleaseRequest();
        }
    }

    internal sealed class BoundedTextBuffer
    {
        private readonly object _gate = new();
        private readonly StringBuilder _builder;
        private readonly int _capacity;

        public BoundedTextBuffer(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            _capacity = capacity;
            _builder = new StringBuilder(capacity);
        }

        public void Append(ReadOnlySpan<char> value)
        {
            lock (_gate)
            {
                if (value.Length >= _capacity)
                {
                    _builder.Clear();
                    _builder.Append(value[^_capacity..]);
                    return;
                }

                var excess = _builder.Length + value.Length - _capacity;
                if (excess > 0)
                {
                    _builder.Remove(0, excess);
                }

                _builder.Append(value);
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return _builder.ToString();
            }
        }
    }

    private sealed class SessionFileStream : FileStream
    {
        private HlsSessionLease? _lease;

        public SessionFileStream(string path, HlsSessionLease lease)
            : base(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan)
        {
            _lease = lease;
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                base.Dispose(disposing);
            }
            finally
            {
                ReleaseLease();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                await base.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ReleaseLease();
            }
        }

        private void ReleaseLease()
        {
            var lease = Interlocked.Exchange(ref _lease, null);
            lease?.Dispose();
        }
    }
}
