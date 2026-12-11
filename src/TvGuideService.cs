#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

public class TvGuideService : ILiveTvService, ISupportsDirectStreamProvider
{
    internal const string ServiceName = "TvGuide";

    private readonly ChannelManager _channelManager;
    private readonly ScheduleGenerator _scheduleGenerator;
    private readonly IServerApplicationHost _appHost;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly HlsManager _hlsManager;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<TvGuideService> _logger;
    private readonly TvGuideOpenTokenRegistry _openTokens;

    public TvGuideService(
        ChannelManager channelManager,
        ScheduleGenerator scheduleGenerator,
        IServerApplicationHost appHost,
        IHttpContextAccessor httpContextAccessor,
        HlsManager hlsManager,
        ILoggerFactory loggerFactory,
        ILogger<TvGuideService> logger)
        : this(
            channelManager,
            scheduleGenerator,
            appHost,
            httpContextAccessor,
            hlsManager,
            loggerFactory,
            logger,
            new TvGuideOpenTokenRegistry())
    {
    }

    internal TvGuideService(
        ChannelManager channelManager,
        ScheduleGenerator scheduleGenerator,
        IServerApplicationHost appHost,
        IHttpContextAccessor httpContextAccessor,
        HlsManager hlsManager,
        ILoggerFactory loggerFactory,
        ILogger<TvGuideService> logger,
        TvGuideOpenTokenRegistry openTokens)
    {
        _channelManager = channelManager;
        _scheduleGenerator = scheduleGenerator;
        _appHost = appHost;
        _httpContextAccessor = httpContextAccessor;
        _hlsManager = hlsManager;
        _loggerFactory = loggerFactory;
        _logger = logger;
        _openTokens = openTokens;
    }

    public string Name => ServiceName;

    public string HomePageUrl => string.Empty;

    public Task<IEnumerable<ChannelInfo>> GetChannelsAsync(CancellationToken cancellationToken)
    {
        var channels = _channelManager.GetChannels(cancellationToken);
        _logger.LogInformation("TvGuide providing {Count} channels", channels.Count);
        return Task.FromResult<IEnumerable<ChannelInfo>>(channels);
    }

    public Task<IEnumerable<ProgramInfo>> GetProgramsAsync(
        string channelId, DateTime startDateUtc, DateTime endDateUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var items = _channelManager.ResolveItemsForChannel(channelId, cancellationToken);

        if (items.Count == 0)
        {
            return Task.FromResult(Enumerable.Empty<ProgramInfo>());
        }

        var programs = new List<ProgramInfo>();
        var currentWeekStart = ScheduleGenerator.GetWeekStart(startDateUtc);

        while (currentWeekStart < endDateUtc)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var schedule = _scheduleGenerator.GenerateWeekSchedule(channelId, items, currentWeekStart, cancellationToken);
            foreach (var slot in schedule)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (slot.EndUtc > startDateUtc && slot.StartUtc < endDateUtc
                    && (programs.Count == 0 || slot.StartUtc >= currentWeekStart))
                {
                    programs.Add(SlotToProgramInfo(slot, channelId));
                }
            }

            currentWeekStart = currentWeekStart.AddDays(7);
        }

        return Task.FromResult<IEnumerable<ProgramInfo>>(programs);
    }

    public Task<MediaSourceInfo> GetChannelStream(
        string channelId, string streamId, CancellationToken cancellationToken)
    {
        // Jellyfin invokes this while building PlaybackInfo, before it opens the
        // live stream.  Resolving the linear schedule here forces a full library
        // and media-source scan on every playback-info request, which can make
        // the client time out before it reaches the actual open transition.
        // Stream metadata is wholly determined by the plugin configuration, so
        // advertise the stable H.264/AAC stream shape without schedule-specific
        // data.  The authorized open below resolves the schedule once, when it
        // is actually needed to start the producer.
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CreateAdvertisedMediaSource(channelId));
    }

    public Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(
        string channelId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new List<MediaSourceInfo> { CreateAdvertisedMediaSource(channelId) });
    }

    public Task<ILiveStream> GetChannelStreamWithDirectStreamProvider(
        string channelId,
        string streamId,
        List<ILiveStream> currentLiveStreams,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_openTokens.TryConsume(
                streamId,
                out var boundChannelId,
                out var mediaSourceId,
                out var playbackMode)
            || !string.Equals(boundChannelId, channelId, StringComparison.Ordinal))
        {
            throw new SecurityException(
                "The TvGuide media-source open capability is invalid, expired, already used, or belongs to another channel.");
        }

        return OpenChannelStream(channelId, mediaSourceId, playbackMode, currentLiveStreams, cancellationToken);
    }

    internal Task<ILiveStream> OpenChannelStreamFromMediaSourceProvider(
        string channelId,
        string mediaSourceId,
        TvGuidePlaybackMode playbackMode,
        List<ILiveStream> currentLiveStreams,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return OpenChannelStream(channelId, mediaSourceId, playbackMode, currentLiveStreams, cancellationToken);
    }

    private async Task<ILiveStream> OpenChannelStream(
        string channelId,
        string mediaSourceId,
        TvGuidePlaybackMode playbackMode,
        List<ILiveStream> currentLiveStreams,
        CancellationToken cancellationToken)
    {
        var publicApiBaseUrl = TvGuideApiUrl.GetPublicBaseUrl(_appHost, _httpContextAccessor);
        var existing = FindReusableLiveStream(
            channelId,
            currentLiveStreams,
            _hlsManager,
            publicApiBaseUrl,
            playbackMode);
        if (existing is not null)
        {
            existing.ConsumerCount++;
            _logger.LogInformation(
                "Reusing TvGuide HLS live stream {StreamId} for {ChannelId}; consumer count is now {ConsumerCount}",
                existing.OriginalStreamId,
                channelId,
                existing.ConsumerCount);
            return existing;
        }

        var slots = GetSlotsFromNow(channelId, cancellationToken);
        if (slots.Count == 0)
        {
            throw new InvalidOperationException($"No scheduled items found for channel {channelId}.");
        }

        var mediaSource = CreateManagedMediaSource(channelId, slots, mediaSourceId, playbackMode);
        var liveStream = new TvGuideHlsLiveStream(
            channelId,
            mediaSource,
            playbackMode,
            _hlsManager,
            _loggerFactory.CreateLogger<TvGuideHlsLiveStream>())
        {
            OriginalStreamId = channelId,
        };

        _logger.LogInformation(
            "Opening managed TvGuide HLS live stream for {ChannelId} in {PlaybackMode} mode with {SlotCount} scheduled items",
            channelId,
            playbackMode,
            slots.Count);

        await liveStream.Open(cancellationToken).ConfigureAwait(false);
        return liveStream;
    }

    internal static ILiveStream? FindReusableLiveStream(
        string channelId,
        IEnumerable<ILiveStream> currentLiveStreams,
        HlsManager hlsManager,
        string publicApiBaseUrl,
        TvGuidePlaybackMode playbackMode = TvGuidePlaybackMode.Progressive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicApiBaseUrl);
        var streamPathPrefix = $"{publicApiBaseUrl.TrimEnd('/')}/api/tvguide/hls/";
        foreach (var candidate in currentLiveStreams)
        {
            if (candidate is TvGuideHlsLiveStream tvGuideStream
                && string.Equals(tvGuideStream.ChannelId, channelId, StringComparison.Ordinal)
                && tvGuideStream.PlaybackMode == playbackMode)
            {
                if (!candidate.EnableStreamSharing
                    || !hlsManager.IsSessionAvailable(candidate.UniqueId))
                {
                    // Keep the object available for Jellyfin to close its existing
                    // consumers, but never let a revoked capability be shared again.
                    tvGuideStream.DisableStreamSharing();
                    continue;
                }

                // MediaSourceManager serializes provider opens but clones the
                // MediaSource after releasing that lock. Reusing only within the
                // same public base avoids both cross-origin URLs and mutation races.
                if (candidate.MediaSource.Path.StartsWith(streamPathPrefix, StringComparison.Ordinal))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    // TvGuide is a virtual linear stream, not a recorder. Explicitly fail
    // timer mutations so Jellyfin never reports a recording as scheduled.

    public Task CancelTimerAsync(string timerId, CancellationToken cancellationToken)
        => UnsupportedRecordingOperation(cancellationToken);

    public Task CancelSeriesTimerAsync(string timerId, CancellationToken cancellationToken)
        => UnsupportedRecordingOperation(cancellationToken);

    public Task CreateTimerAsync(TimerInfo info, CancellationToken cancellationToken)
        => UnsupportedRecordingOperation(cancellationToken);

    public Task CreateSeriesTimerAsync(SeriesTimerInfo info, CancellationToken cancellationToken)
        => UnsupportedRecordingOperation(cancellationToken);

    public Task UpdateTimerAsync(TimerInfo updatedTimer, CancellationToken cancellationToken)
        => UnsupportedRecordingOperation(cancellationToken);

    public Task UpdateSeriesTimerAsync(SeriesTimerInfo info, CancellationToken cancellationToken)
        => UnsupportedRecordingOperation(cancellationToken);

    public Task<IEnumerable<TimerInfo>> GetTimersAsync(CancellationToken cancellationToken)
        => Task.FromResult(Enumerable.Empty<TimerInfo>());

    public Task<SeriesTimerInfo> GetNewTimerDefaultsAsync(
        CancellationToken cancellationToken, ProgramInfo? program = null)
        => Task.FromException<SeriesTimerInfo>(CreateRecordingNotSupportedException(cancellationToken));

    public Task<IEnumerable<SeriesTimerInfo>> GetSeriesTimersAsync(CancellationToken cancellationToken)
        => Task.FromResult(Enumerable.Empty<SeriesTimerInfo>());

    public Task CloseLiveStream(string id, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task ResetTuner(string id, CancellationToken cancellationToken)
        => Task.CompletedTask;

    private MediaSourceInfo CreateAdvertisedMediaSource(string channelId)
        => CreateManagedMediaSource(
            channelId,
            Array.Empty<ScheduleSlot>(),
            _openTokens.Issue(channelId),
            TvGuidePlaybackMode.Progressive);

    internal MediaSourceInfo CreateManagedMediaSource(string channelId, IReadOnlyList<ScheduleSlot> slots)
        => CreateManagedMediaSource(
            channelId,
            slots,
            _openTokens.Issue(channelId),
            TvGuidePlaybackMode.Progressive);

    internal MediaSourceInfo CreateMediaSourceForProvider(
        string channelId,
        string mediaSourceId,
        string openToken,
        TvGuidePlaybackMode playbackMode = TvGuidePlaybackMode.Progressive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaSourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(openToken);

        var mediaSource = CreateManagedMediaSource(
            channelId,
            Array.Empty<ScheduleSlot>(),
            mediaSourceId,
            playbackMode);
        mediaSource.OpenToken = openToken;
        return mediaSource;
    }

    private MediaSourceInfo CreateManagedMediaSource(
        string channelId,
        IReadOnlyList<ScheduleSlot> slots,
        string mediaSourceId,
        TvGuidePlaybackMode playbackMode)
    {
        var config = Plugin.GetCurrentConfiguration();
        var videoBitrate = config.GetEffectiveVideoBitrateKbps() * 1000;
        var audioBitrate = config.GetEffectiveAudioBitrateKbps() * 1000;
        var outputWidth = config.GetEffectiveOutputWidth();
        var outputHeight = config.GetEffectiveOutputHeight();
        var outputFrameRate = TvGuideFfmpeg.GetOutputFrameRate(slots);
        var publicApiBaseUrl = TvGuideApiUrl.GetPublicBaseUrl(_appHost, _httpContextAccessor);

        var mediaStreams = new List<MediaStream>
        {
            new()
            {
                Type = MediaStreamType.Video,
                Index = 0,
                Codec = "h264",
                BitRate = videoBitrate,
                Width = outputWidth,
                Height = outputHeight,
                AverageFrameRate = (float)outputFrameRate,
                RealFrameRate = (float)outputFrameRate,
                IsDefault = true,
                PixelFormat = "yuv420p",
                BitDepth = 8,
                NalLengthSize = "0",
                IsInterlaced = false,
            },
            new()
            {
                Type = MediaStreamType.Audio,
                Index = 1,
                Codec = "aac",
                BitRate = audioBitrate,
                SampleRate = 48000,
                Channels = 2,
                ChannelLayout = "stereo",
                IsDefault = true,
            },
        };

        if (playbackMode == TvGuidePlaybackMode.DirectWithCaptions)
        {
            mediaStreams.Add(TvGuideSubtitleService.CreateLogicalMediaStream(
                config.GetEffectiveClosedCaptionLanguage()));
        }
        else if (playbackMode == TvGuidePlaybackMode.TranscodeWithoutCaptions
                 && IsGenericSubtitleRequest())
        {
            // Jellyfin Web 10.11 resolves a synthetic live subtitle through the
            // first same-ID provider candidate before it enables the matching
            // native HLS TextTrack. Keep an inert VTT stream on the fallback so
            // that generic lookup succeeds without exposing a second live
            // subtitle transport or adding captions to the fallback HLS master.
            mediaStreams.Add(TvGuideSubtitleService.CreateWebSelectionBootstrapMediaStream(
                config.GetEffectiveClosedCaptionLanguage(),
                _hlsManager.GetOrCreateWebSubtitleSelectionBootstrapPath()));
        }

        var supportsDirectPlay = playbackMode != TvGuidePlaybackMode.TranscodeWithoutCaptions;
        var supportsTranscoding = playbackMode != TvGuidePlaybackMode.DirectWithCaptions;

        return new MediaSourceInfo
        {
            // Jellyfin places MediaSource.Id in its authenticated LiveStreams/Open
            // token and passes it back as streamId. It must not be a predictable
            // channel identifier because the host performs no plugin-specific
            // authorization at that transition.
            Id = mediaSourceId,
            // The authorized ILiveStream.Open call replaces this placeholder
            // with an opaque, registered stream URL before playback begins.
            Path = $"{publicApiBaseUrl}/api/tvguide/hls/unopened/stream.m3u8",
            Protocol = MediaProtocol.Http,
            IsRemote = false,
            IsInfiniteStream = true,
            BufferMs = 0,
            SupportsDirectPlay = supportsDirectPlay,
            // Jellyfin deliberately rejects direct-stream for HTTP .m3u sources;
            // direct play is the supported no-second-encode path for compatible clients.
            SupportsDirectStream = false,
            SupportsTranscoding = supportsTranscoding,
            Container = "hls",
            RequiresOpening = true,
            RequiresClosing = true,
            SupportsProbing = false,
            IgnoreDts = true,
            // Let each Jellyfin client select its declared HLS segment container.
            // Forcing the "most compatible" profile filters Jellyfin's profile list
            // to MPEG-TS and prevents constrained clients from requesting fMP4.
            UseMostCompatibleTranscodingProfile = false,
            MediaStreams = mediaStreams,
            DefaultAudioStreamIndex = 1,
            Bitrate = videoBitrate + audioBitrate,
            FallbackMaxStreamingBitrate = videoBitrate + audioBitrate,
            // The source is the plugin's known H.264/AAC HLS output and does not
            // need Jellyfin's multi-second generic input analysis before it can
            // request the first segment.
            AnalyzeDurationMs = 100,
        };
    }

    private bool IsGenericSubtitleRequest()
    {
        var path = _httpContextAccessor.HttpContext?.Request.Path.Value;
        return path is not null
            && path.StartsWith("/Videos/", StringComparison.OrdinalIgnoreCase)
            && path.Contains("/Subtitles/", StringComparison.OrdinalIgnoreCase);
    }

    private List<ScheduleSlot> GetSlotsFromNow(string channelId, CancellationToken cancellationToken)
    {
        var items = _channelManager.ResolveItemsForChannel(channelId, cancellationToken);

        return _scheduleGenerator.GetSlotsFromNow(channelId, items, DateTime.UtcNow, 20, cancellationToken);
    }

    private ProgramInfo SlotToProgramInfo(ScheduleSlot slot, string channelId)
    {
        var item = slot.Item;

        var series = (item as Episode)?.Series;
        var primary = item.PrimaryImagePath;
        var backdrop = item.GetImagePath(ImageType.Backdrop);
        var thumb = item.GetImagePath(ImageType.Thumb);
        var preview = thumb ?? (item is Episode ? primary : null) ?? backdrop
            ?? series?.GetImagePath(ImageType.Thumb) ?? series?.GetImagePath(ImageType.Backdrop)
            ?? primary ?? series?.PrimaryImagePath;
        var imagePath = primary ?? preview;

        if (string.IsNullOrEmpty(imagePath))
        {
            _logger.LogDebug(
                "No image for {Type} {Name} (Id={Id})",
                item.GetType().Name, item.Name, item.Id);
        }

        var program = new ProgramInfo
        {
            Id = $"tvguide_{channelId}_{slot.StartUtc.Ticks}",
            ChannelId = channelId,
            Name = item is Episode e ? (e.Series?.Name ?? item.Name) : item.Name,
            Overview = item.Overview,
            StartDate = slot.StartUtc,
            EndDate = slot.EndUtc,
            ProductionYear = item.ProductionYear,
            OfficialRating = item.OfficialRating,
            CommunityRating = item.CommunityRating,
            ImagePath = imagePath,
            ThumbImageUrl = preview,
            BackdropImageUrl = backdrop ?? preview,
            HasImage = !string.IsNullOrEmpty(imagePath),
            IsMovie = item is Movie,
            IsSeries = item is Episode,
        };

        if (item.Genres != null && item.Genres.Length > 0)
        {
            program.Genres = item.Genres.ToList();
        }

        if (item is Episode episode)
        {
            program.EpisodeTitle = episode.Name;
            program.SeasonNumber = episode.ParentIndexNumber;
            program.EpisodeNumber = episode.IndexNumber;
            program.SeriesId = episode.Series?.Id.ToString("N");
        }

        return program;
    }

    private static Task UnsupportedRecordingOperation(CancellationToken cancellationToken)
        => Task.FromException(CreateRecordingNotSupportedException(cancellationToken));

    private static Exception CreateRecordingNotSupportedException(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new NotSupportedException("TvGuide virtual channels do not support recordings or timers.");
    }
}
