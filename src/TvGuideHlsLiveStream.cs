using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

public sealed class TvGuideHlsLiveStream : ILiveStream
{
    private readonly string _channelId;
    private readonly HlsManager _hlsManager;
    private readonly ILogger<TvGuideHlsLiveStream> _logger;
    private int _opened;
    private int _closed;

    public TvGuideHlsLiveStream(
        string channelId,
        MediaSourceInfo mediaSource,
        HlsManager hlsManager,
        ILogger<TvGuideHlsLiveStream> logger)
        : this(
            channelId,
            mediaSource,
            TvGuidePlaybackMode.Progressive,
            hlsManager,
            logger)
    {
    }

    internal TvGuideHlsLiveStream(
        string channelId,
        MediaSourceInfo mediaSource,
        TvGuidePlaybackMode playbackMode,
        HlsManager hlsManager,
        ILogger<TvGuideHlsLiveStream> logger)
    {
        _channelId = channelId;
        _hlsManager = hlsManager;
        _logger = logger;
        PlaybackMode = playbackMode;
        MediaSource = mediaSource;
        UniqueId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        // MediaSource.Id is the stable item identity selected by the client.
        // Jellyfin's generic media-source manager indexes opened streams by
        // LiveStreamId, so only that value must be generation-unique.
        MediaSource.LiveStreamId = UniqueId;
        ConsumerCount = 1;
        EnableStreamSharing = true;
        OriginalStreamId = channelId;
    }

    public int ConsumerCount { get; set; }

    public string OriginalStreamId { get; set; }

    public string TunerHostId => string.Empty;

    public bool EnableStreamSharing { get; private set; }

    public MediaSourceInfo MediaSource { get; set; }

    public string UniqueId { get; }

    internal string ChannelId => _channelId;

    internal TvGuidePlaybackMode PlaybackMode { get; }

    internal void DisableStreamSharing()
        => EnableStreamSharing = false;

    public Task Open(CancellationToken openCancellationToken)
    {
        openCancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _closed) != 0)
        {
            throw new ObjectDisposedException(nameof(TvGuideHlsLiveStream));
        }

        if (Interlocked.Exchange(ref _opened, 1) != 0)
        {
            return Task.CompletedTask;
        }

        _logger.LogInformation("Opening TvGuide HLS live stream for {ChannelId}", _channelId);
        try
        {
            // This is the authorization boundary. The controller can only look up
            // the random UniqueId registered here and can never start a channel by
            // accepting its predictable channel identifier from an HTTP GET.
            _hlsManager.StartAuthorizedSession(
                UniqueId,
                _channelId,
                PlaybackMode,
                openCancellationToken);
            SetPublicUrls();

            openCancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        catch
        {
            Interlocked.Exchange(ref _opened, 0);
            _hlsManager.StopSessionAsync(UniqueId).GetAwaiter().GetResult();
            throw;
        }
    }

    private void SetPublicUrls()
    {
        // Jellyfin Android TV only uses an HTTP MediaSource.Path verbatim for
        // direct play when the source is marked remote. For a non-remote HTTP
        // source it constructs an extensionless /Videos/{id}/stream URL. Media3
        // then selects its progressive-media parser and rejects the HLS playlist
        // before requesting the variant playlist. Mark only the opened,
        // capability-protected source as remote so compatible clients receive
        // this explicit .m3u8 URL while discovery still follows the normal live
        // source/open-token path.
        MediaSource.IsRemote = true;
        MediaSource.Path = _hlsManager.GetStreamUrl(UniqueId);

        foreach (var mediaStream in MediaSource.MediaStreams)
        {
            if (mediaStream.Type == MediaStreamType.Audio)
            {
                // Media3 assigns muxed HLS audio a group ID such as
                // "0:main:muxed:1". Android TV 0.19.x cannot map that ID back
                // to Jellyfin's stream index and otherwise tears down a stream
                // that is already playing to request the same audio track again.
                // Jellyfin uses -1 as the supported "known stream, unknown input
                // index" sentinel for live media. The HLS manifest still carries
                // the AAC track, so Media3 selects and decodes it normally.
                mediaStream.Index = -1;
                MediaSource.DefaultAudioStreamIndex = -1;
                continue;
            }

            // Native HLS subtitles are discovered from the master playlist.
            // Their MediaStream metadata deliberately has no separate URL.
        }
    }

    public async Task Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        EnableStreamSharing = false;
        _logger.LogInformation("Closing TvGuide HLS live stream for {ChannelId}", _channelId);
        await _hlsManager.StopSessionAsync(UniqueId).ConfigureAwait(false);
    }

    public Stream GetStream()
    {
        throw new NotSupportedException("TvGuide HLS live streams do not provide a direct file stream.");
    }

    public void Dispose()
    {
        Close().GetAwaiter().GetResult();
    }
}
