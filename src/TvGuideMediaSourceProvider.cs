#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

/// <summary>
/// Advertises TvGuide's known-progressive HLS source without passing it through
/// Jellyfin's Live TV source normalizer, which otherwise marks plugin video as
/// interlaced and causes an unnecessary second transcode.
/// </summary>
public sealed class TvGuideMediaSourceProvider : IMediaSourceProvider
{
    private readonly TvGuideService _service;
    private readonly TvGuideOpenTokenRegistry _openTokens;
    private readonly Func<TvGuideConfiguration> _configurationProvider;
    private readonly ILogger<TvGuideMediaSourceProvider> _logger;

    public TvGuideMediaSourceProvider(
        TvGuideService service,
        ILogger<TvGuideMediaSourceProvider> logger)
        : this(
            service,
            new TvGuideOpenTokenRegistry(),
            Plugin.GetCurrentConfiguration,
            logger)
    {
    }

    internal TvGuideMediaSourceProvider(
        TvGuideService service,
        TvGuideOpenTokenRegistry openTokens,
        Func<TvGuideConfiguration> configurationProvider,
        ILogger<TvGuideMediaSourceProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(openTokens);
        ArgumentNullException.ThrowIfNull(configurationProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _service = service;
        _openTokens = openTokens;
        _configurationProvider = configurationProvider;
        _logger = logger;
    }

    public Task<IEnumerable<MediaSourceInfo>> GetMediaSources(
        BaseItem item,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();

        var configuration = _configurationProvider();
        if (!configuration.EnableDirectPlaySidecar
            || item is not LiveTvChannel channel
            || !IsOwnedTvChannel(channel))
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
        }

        var mediaSourceId = channel.Id.ToString("N", CultureInfo.InvariantCulture);
        if (configuration.GetEffectiveSubtitleMode() != TvGuideSubtitleMode.HlsWebVtt)
        {
            var openToken = _openTokens.Issue(
                channel.ExternalId,
                mediaSourceId,
                TvGuidePlaybackMode.Progressive);
            var mediaSource = _service.CreateMediaSourceForProvider(
                channel.ExternalId,
                mediaSourceId,
                openToken,
                TvGuidePlaybackMode.Progressive);

            _logger.LogDebug(
                "Advertising progressive TvGuide HLS media source for {ChannelId}",
                channel.ExternalId);
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(new[] { mediaSource });
        }

        // Jellyfin 10.11 keeps candidates sharing the selected source ID during
        // retry. Returning the transcode-safe source first makes it the recovery
        // choice when direct play is disabled; normal profile sorting promotes
        // the direct caption source.
        var fallbackToken = _openTokens.Issue(
            channel.ExternalId,
            mediaSourceId,
            TvGuidePlaybackMode.TranscodeWithoutCaptions);
        var directToken = _openTokens.Issue(
            channel.ExternalId,
            mediaSourceId,
            TvGuidePlaybackMode.DirectWithCaptions);
        var fallback = _service.CreateMediaSourceForProvider(
            channel.ExternalId,
            mediaSourceId,
            fallbackToken,
            TvGuidePlaybackMode.TranscodeWithoutCaptions);
        var direct = _service.CreateMediaSourceForProvider(
            channel.ExternalId,
            mediaSourceId,
            directToken,
            TvGuidePlaybackMode.DirectWithCaptions);

        _logger.LogDebug(
            "Advertising mode-bound TvGuide HLS sources for {ChannelId}",
            channel.ExternalId);
        return Task.FromResult<IEnumerable<MediaSourceInfo>>(new[] { fallback, direct });
    }

    public Task<ILiveStream> OpenMediaSource(
        string openToken,
        List<ILiveStream> currentLiveStreams,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentLiveStreams);
        cancellationToken.ThrowIfCancellationRequested();

        var tokenIsValid = _openTokens.TryConsume(
            openToken,
            out var channelId,
            out var mediaSourceId,
            out var playbackMode);
        var configuration = _configurationProvider();
        var currentModeMatches = playbackMode switch
        {
            TvGuidePlaybackMode.Progressive => configuration.GetEffectiveSubtitleMode() != TvGuideSubtitleMode.HlsWebVtt,
            _ => configuration.GetEffectiveSubtitleMode() == TvGuideSubtitleMode.HlsWebVtt,
        };
        if (!configuration.EnableDirectPlaySidecar || !tokenIsValid || !currentModeMatches)
        {
            throw new SecurityException(
                "The TvGuide sidecar open capability is invalid, expired, already used, or playback has been rolled back.");
        }

        _logger.LogInformation(
            "Opening channel {ChannelId} through the progressive TvGuide media-source provider",
            channelId);

        return _service.OpenChannelStreamFromMediaSourceProvider(
            channelId,
            mediaSourceId,
            playbackMode,
            currentLiveStreams,
            cancellationToken);
    }

    private static bool IsOwnedTvChannel(LiveTvChannel channel)
        => channel.Id != Guid.Empty
            && channel.ChannelType == ChannelType.TV
            && string.Equals(
                channel.ServiceName,
                TvGuideService.ServiceName,
                StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(channel.ExternalId)
            && channel.ExternalId.StartsWith("tvguide_", StringComparison.Ordinal);
}
