using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

[ApiController]
[Route("api/tvguide")]
// HLS clients and Jellyfin's server-side transcoder do not reliably forward the
// user's authorization header to child playlist/segment requests. Access is a
// revocable 128-bit capability minted only by ILiveStream.Open instead.
[AllowAnonymous]
public class TvGuideStreamController : ControllerBase
{
    private const string HlsContentType = "application/vnd.apple.mpegurl";
    private readonly HlsManager _hlsManager;
    private readonly ILogger<TvGuideStreamController> _logger;

    public TvGuideStreamController(
        HlsManager hlsManager,
        ILogger<TvGuideStreamController> logger)
    {
        _hlsManager = hlsManager;
        _logger = logger;
    }

    [HttpGet("hls/{streamId}/stream.m3u8")]
    public async Task<IActionResult> GetPlaylist(string streamId, CancellationToken cancellationToken)
    {
        if (!_hlsManager.TryAcquireSession(streamId, out var lease))
        {
            return NotFound();
        }

        using (lease)
        {
            var videoPlaylist = TvGuideHlsPlaylist.GetVariantPlaylistPath(
                lease.Directory,
                TvGuideHlsPlaylist.CleanVariantName);
            if (!await WaitForPlaylistAsync(lease, videoPlaylist, cancellationToken).ConfigureAwait(false))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            _logger.LogDebug("Serving TvGuide HLS master playlist");
            SetNoCacheHeaders();
            Response.Headers["Vary"] = "User-Agent";
            var config = Plugin.GetCurrentConfiguration();
            var bandwidth = checked(
                ((config.GetEffectiveVideoBitrateKbps() + config.GetEffectiveAudioBitrateKbps()) * 1000)
                    + (lease.CaptionTrack is null ? 0 : 64_000));
            return File(
                Encoding.UTF8.GetBytes(HlsManager.BuildMasterPlaylist(
                    streamId,
                    bandwidth,
                    config.GetEffectiveOutputWidth(),
                    config.GetEffectiveOutputHeight(),
                    lease.CaptionTrack,
                    RequiresJellyfinWebTextTrackIdentity(Request.Headers.UserAgent.ToString()))),
                HlsContentType);
        }
    }

    [HttpGet("hls/{streamId}/video.m3u8")]
    public async Task<IActionResult> GetVideoPlaylist(string streamId, CancellationToken cancellationToken)
    {
        if (!_hlsManager.TryAcquireSession(streamId, out var lease))
        {
            return NotFound();
        }

        using (lease)
        {
            var path = TvGuideHlsPlaylist.GetVariantPlaylistPath(
                lease.Directory,
                TvGuideHlsPlaylist.CleanVariantName);
            if (!await WaitForPlaylistAsync(lease, path, cancellationToken).ConfigureAwait(false))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (!lease.TryReadVideoPlaylist(path, out var playlist))
            {
                return NotFound();
            }

            _logger.LogDebug("Serving TvGuide HLS video playlist");
            SetNoCacheHeaders();
            return File(playlist, HlsContentType);
        }
    }

    [HttpGet("hls/{streamId}/subtitles/{trackIndex:int}/playlist.m3u8")]
    public async Task<IActionResult> GetSubtitlePlaylist(
        string streamId,
        int trackIndex,
        CancellationToken cancellationToken)
    {
        if (!_hlsManager.TryAcquireSession(streamId, out var lease))
        {
            return NotFound();
        }

        if (lease.CaptionTrack?.Index != trackIndex)
        {
            lease.Dispose();
            return NotFound();
        }

        try
        {
            for (var attempt = 0; attempt < 50; attempt++)
            {
                await lease.SynchronizeSubtitlesAsync(cancellationToken).ConfigureAwait(false);
                if (lease.TryOpenSubtitlePlaylist(out var stream))
                {
                    _logger.LogDebug(
                        "Serving TvGuide HLS subtitle playlist for track {TrackIndex}",
                        trackIndex);
                    SetNoCacheHeaders();
                    // The response stream owns the request lease and releases it
                    // only after ASP.NET finishes the body.
                    return File(stream, HlsContentType, enableRangeProcessing: false);
                }

                if (lease.ProducerCompleted)
                {
                    break;
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            lease.Dispose();
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    [HttpGet("hls/{streamId}/subtitles/{trackIndex:int}/segment_{sequence:long}.vtt")]
    public async Task<IActionResult> GetSubtitleSegment(
        string streamId,
        int trackIndex,
        long sequence,
        CancellationToken cancellationToken)
    {
        if (!_hlsManager.TryAcquireSession(streamId, out var lease))
        {
            return NotFound();
        }

        if (sequence < 0 || lease.CaptionTrack?.Index != trackIndex)
        {
            lease.Dispose();
            return NotFound();
        }

        try
        {
            await lease.SynchronizeSubtitlesAsync(cancellationToken).ConfigureAwait(false);
            if (!lease.TryOpenSubtitleSegment(sequence, out var stream))
            {
                lease.Dispose();
                return NotFound();
            }

            _logger.LogDebug("Serving a TvGuide HLS subtitle segment for track {TrackIndex}", trackIndex);
            SetNoCacheHeaders();
            return File(stream, "text/vtt; charset=utf-8", enableRangeProcessing: false);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    [HttpGet("hls/{streamId}/{segmentName}")]
    public IActionResult GetSegment(string streamId, string segmentName)
    {
        if (!_hlsManager.TryOpenSegment(streamId, segmentName, out var stream))
        {
            return NotFound();
        }

        _logger.LogDebug("Serving a TvGuide HLS segment");
        SetNoCacheHeaders();
        return File(stream, "video/mp2t", enableRangeProcessing: false);
    }

    private static async Task<bool> WaitForPlaylistAsync(
        HlsManager.HlsSessionLease lease,
        string playlistPath,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (TvGuideHlsPlaylist.IsVariantPlaylistReady(
                    lease.Directory,
                    playlistPath,
                    TvGuideHlsPlaylist.CleanVariantName))
            {
                return true;
            }

            if (lease.ProducerCompleted)
            {
                return false;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return TvGuideHlsPlaylist.IsVariantPlaylistReady(
            lease.Directory,
            playlistPath,
            TvGuideHlsPlaylist.CleanVariantName);
    }

    private void SetNoCacheHeaders()
        => Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";

    internal static bool RequiresJellyfinWebTextTrackIdentity(string? userAgent)
        // Browser user agents begin with Mozilla even when the engine is
        // Chromium/WebKit. Native Jellyfin and Media3 clients use their own
        // product user agent and retain the real HLS rendition language/name.
        => !string.IsNullOrWhiteSpace(userAgent)
            && userAgent.Contains("Mozilla/", StringComparison.OrdinalIgnoreCase);

}
