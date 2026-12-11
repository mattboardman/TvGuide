using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public class TvGuideStreamControllerTest
{
    [Test]
    public void ControllerAuthorization_UsesOpaqueHlsCapabilitiesAndElevatedAdministration()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                typeof(TvGuideStreamController).GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true),
                Has.Length.EqualTo(1));
            Assert.That(
                typeof(SuggestionController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true),
                Has.Some.Matches<AuthorizeAttribute>(attribute => attribute.Policy == "RequiresElevation"));
        });
    }

    [Test]
    public async Task UnknownCapability_AllHlsActionsReturnNotFoundWithoutStartingProducer()
    {
        var root = CreateTempDirectory();
        var starts = 0;
        using var manager = new HlsManager(
            (_, _, _, _) =>
            {
                Interlocked.Increment(ref starts);
                return Task.CompletedTask;
            },
            root,
            NullLogger<HlsManager>.Instance);
        var controller = new TvGuideStreamController(
            manager,
            NullLogger<TvGuideStreamController>.Instance);
        const string unknownCapability = "0123456789abcdef0123456789abcdef";

        var master = await controller.GetPlaylist(unknownCapability, CancellationToken.None).ConfigureAwait(false);
        var video = await controller.GetVideoPlaylist(unknownCapability, CancellationToken.None).ConfigureAwait(false);
        var subtitles = await controller.GetSubtitlePlaylist(unknownCapability, 2, CancellationToken.None).ConfigureAwait(false);
        var subtitleSegment = await controller.GetSubtitleSegment(
            unknownCapability,
            2,
            1,
            CancellationToken.None).ConfigureAwait(false);
        var segment = controller.GetSegment(unknownCapability, "seg_clean_1.ts");

        Assert.Multiple(() =>
        {
            Assert.That(master, Is.TypeOf<NotFoundResult>());
            Assert.That(video, Is.TypeOf<NotFoundResult>());
            Assert.That(subtitles, Is.TypeOf<NotFoundResult>());
            Assert.That(subtitleSegment, Is.TypeOf<NotFoundResult>());
            Assert.That(segment, Is.TypeOf<NotFoundResult>());
            Assert.That(Volatile.Read(ref starts), Is.Zero);
            Assert.That(Directory.GetDirectories(root), Is.Empty);
        });
        Directory.Delete(root, recursive: true);
    }

    [Test]
    public async Task PlaylistWait_HonorsRequestCancellationAndReleasesItsLease()
    {
        var root = CreateTempDirectory();
        using var manager = new HlsManager(
            async (_, _, _, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
            },
            root,
            NullLogger<HlsManager>.Instance);
        var controller = new TvGuideStreamController(
            manager,
            NullLogger<TvGuideStreamController>.Instance);
        const string streamId = "fedcba9876543210fedcba9876543210";
        manager.StartAuthorizedSession(streamId, "tvguide_test");
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        Assert.ThrowsAsync<TaskCanceledException>(
            async () => await controller.GetPlaylist(streamId, cancellationTokenSource.Token).ConfigureAwait(false));

        await manager.StopSessionAsync(streamId).ConfigureAwait(false);
        Assert.That(Directory.GetDirectories(root), Is.Empty);
        Directory.Delete(root, recursive: true);
    }

    [Test]
    public async Task NativeSubtitleRoutes_ServeOnlyPublishedTrackAndHoldSessionLease()
    {
        var root = CreateTempDirectory();
        var producerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new HlsManager(
            async (_, _, session, cancellationToken) =>
            {
                session.SubtitleSegmenter = new TvGuideSubtitleSegmenter(
                    session.Directory,
                    (_, _) => Task.FromResult<long?>(1920),
                    NullLogger.Instance,
                    cancellationToken);
                session.SubtitleSegmenter.BeginEpoch(new TvGuideCaptionEpoch(
                    Guid.NewGuid(),
                    0,
                    TimeSpan.FromSeconds(10),
                    null,
                    null,
                    Task.FromResult(TvGuideWebVttDocument.Empty)));
                File.WriteAllBytes(
                    Path.Combine(session.Directory, "seg_clean_50.ts"),
                    new byte[] { 0x47 });
                File.WriteAllText(
                    Path.Combine(session.Directory, "video_clean.m3u8"),
                    "#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:50\n#EXTINF:1.000000,\n./seg_clean_50.ts\n");
                producerReady.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
            },
            root,
            NullLogger<HlsManager>.Instance);
        var controller = new TvGuideStreamController(
            manager,
            NullLogger<TvGuideStreamController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext(),
            },
        };
        var streamId = Guid.NewGuid().ToString("N");
        manager.StartAuthorizedSession(
            streamId,
            "tvguide_test",
            TvGuidePlaybackMode.DirectWithCaptions);
        await producerReady.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        var playlistResult = await controller.GetSubtitlePlaylist(
            streamId,
            2,
            CancellationToken.None).ConfigureAwait(false);
        var playlistFile = (FileStreamResult)playlistResult;
        using var playlistReader = new StreamReader(
            playlistFile.FileStream,
            Encoding.UTF8,
            leaveOpen: true);
        var playlist = await playlistReader.ReadToEndAsync().ConfigureAwait(false);
        var segmentResult = await controller.GetSubtitleSegment(
            streamId,
            2,
            50,
            CancellationToken.None).ConfigureAwait(false);
        var segmentFile = (FileStreamResult)segmentResult;
        using var segmentReader = new StreamReader(
            segmentFile.FileStream,
            Encoding.UTF8,
            leaveOpen: true);
        var segment = await segmentReader.ReadToEndAsync().ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(playlistFile.ContentType, Is.EqualTo("application/vnd.apple.mpegurl"));
            Assert.That(playlist, Does.Contain("#EXT-X-MEDIA-SEQUENCE:50"));
            Assert.That(playlist, Does.Contain("segment_50.vtt"));
            Assert.That(segmentFile.ContentType, Is.EqualTo("text/vtt; charset=utf-8"));
            Assert.That(
                segment,
                Is.EqualTo("WEBVTT\nX-TIMESTAMP-MAP=LOCAL:00:00:00.000,MPEGTS:1920\n\n"));
        });
        await segmentFile.FileStream.DisposeAsync().ConfigureAwait(false);
        Assert.That(
            await controller.GetSubtitleSegment(
                streamId,
                2,
                49,
                CancellationToken.None).ConfigureAwait(false),
            Is.TypeOf<NotFoundResult>());

        var stopping = manager.StopSessionAsync(streamId);
        await Task.Delay(100).ConfigureAwait(false);
        Assert.That(Directory.GetDirectories(root), Is.Not.Empty);
        await playlistFile.FileStream.DisposeAsync().ConfigureAwait(false);
        await stopping.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        Assert.That(Directory.GetDirectories(root), Is.Empty);
        Directory.Delete(root, recursive: true);
    }

    [TestCase("seg_clean_0.ts")]
    [TestCase("seg_clean_18446744073709551615.ts")]
    public void IsCleanSegmentName_AcceptsOnlyCleanNumericSegments(string segmentName)
    {
        Assert.That(HlsManager.IsCleanSegmentName(segmentName), Is.True);
    }

    [TestCase("../seg_clean_0.ts")]
    [TestCase("seg_clean_../0.ts")]
    [TestCase("seg_clean_0.ts/../../outside.ts")]
    [TestCase("seg_clean_0.ts\\outside.ts")]
    [TestCase("seg_cc_0.ts")]
    [TestCase("seg_clean_-1.ts")]
    [TestCase("seg_clean_.ts")]
    [TestCase("seg_clean_0.ts.tmp")]
    [TestCase("seg_clean_184467440737095516150.ts")]
    [TestCase("other.ts")]
    public void IsCleanSegmentName_RejectsTraversalAndUnexpectedNames(string segmentName)
    {
        Assert.That(HlsManager.IsCleanSegmentName(segmentName), Is.False);
    }

    [Test]
    public void TryResolveSegmentPath_ReturnsContainedCanonicalPath()
    {
        var directory = CreateTempDirectory();
        try
        {
            var resolved = HlsManager.TryResolveSegmentPath(directory, "seg_clean_42.ts", out var path);

            Assert.Multiple(() =>
            {
                Assert.That(resolved, Is.True);
                Assert.That(path, Is.EqualTo(Path.Combine(Path.GetFullPath(directory), "seg_clean_42.ts")));
                Assert.That(HlsManager.TryResolveSegmentPath(directory, "../outside.ts", out _), Is.False);
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void BuildMasterPlaylist_UsesOpaqueCapabilityAndRelativeVariantUrl()
    {
        const string streamId = "0123456789abcdef0123456789abcdef";

        var playlist = HlsManager.BuildMasterPlaylist(
            streamId,
            4_384_000,
            1280,
            720);
        var playlistLines = playlist.Split(
            new[] { '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);

        Assert.Multiple(() =>
        {
            Assert.That(playlist, Does.Contain("BANDWIDTH=4384000"));
            Assert.That(playlist, Does.Contain("RESOLUTION=1280x720"));
            Assert.That(playlistLines, Does.Contain("video.m3u8"));
            Assert.That(playlist, Does.Contain("CLOSED-CAPTIONS=NONE"));
            Assert.That(playlist, Does.Not.Contain("http"));
            Assert.That(playlist, Does.Not.Contain($"/api/tvguide/hls/{streamId}"));
            Assert.That(playlist, Does.Not.Contain("tvguide_comedy"));
            Assert.That(playlist, Does.Not.Contain("CODECS="));
        });
    }

    [Test]
    public void BuildMasterPlaylist_DeclaresRelativeNativeSubtitleRendition()
    {
        const string streamId = "0123456789abcdef0123456789abcdef";
        var track = TvGuideSubtitleService.CreateLogicalTrack("english");

        var playlist = HlsManager.BuildMasterPlaylist(
            streamId,
            4_448_000,
            1280,
            720,
            track);

        Assert.Multiple(() =>
        {
            Assert.That(playlist, Does.Contain("#EXT-X-VERSION:6"));
            Assert.That(playlist, Does.Contain("TYPE=SUBTITLES"));
            Assert.That(playlist, Does.Contain("LANGUAGE=\"en\""));
            Assert.That(playlist, Does.Contain("DEFAULT=NO,AUTOSELECT=NO,FORCED=NO"));
            Assert.That(playlist, Does.Contain("URI=\"subtitles/2/playlist.m3u8\""));
            Assert.That(playlist, Does.Contain("SUBTITLES=\"tvguide-subs\""));
            Assert.That(playlist, Does.Contain("CLOSED-CAPTIONS=NONE"));
            Assert.That(playlist, Does.Not.Contain("external.vtt"));
            Assert.That(playlist, Does.Not.Contain("http"));
        });
    }

    [Test]
    public void BuildMasterPlaylist_WebIdentityReusesJellyfinManualTextTrack()
    {
        var playlist = HlsManager.BuildMasterPlaylist(
            "0123456789abcdef0123456789abcdef",
            4_448_000,
            1280,
            720,
            TvGuideSubtitleService.CreateLogicalTrack("english"),
            useJellyfinWebTextTrackIdentity: true);

        Assert.Multiple(() =>
        {
            Assert.That(playlist, Does.Contain("NAME=\"manualTrack\""));
            Assert.That(playlist, Does.Contain("LANGUAGE=\"und\""));
            Assert.That(playlist, Does.Not.Contain("NAME=\"English\""));
            Assert.That(playlist, Does.Not.Contain("LANGUAGE=\"en\""));
            Assert.That(playlist, Does.Contain("DEFAULT=NO,AUTOSELECT=NO,FORCED=NO"));
        });
    }

    [TestCase("Mozilla/5.0 Chrome/144.0.0.0 Safari/537.36", true)]
    [TestCase("Mozilla/5.0 Version/18.0 Safari/605.1.15", true)]
    [TestCase("Jellyfin-AndroidTV/0.19.10", false)]
    [TestCase("ExoPlayerLib/2.19.1", false)]
    [TestCase(null, false)]
    public void WebTextTrackIdentity_IsLimitedToBrowserUserAgents(
        string? userAgent,
        bool expected)
    {
        Assert.That(
            TvGuideStreamController.RequiresJellyfinWebTextTrackIdentity(userAgent),
            Is.EqualTo(expected));
    }

    [Test]
    public void HlsQuotedStringEscaper_BoundsQuotesBackslashesAndControls()
    {
        var escaped = HlsManager.EscapeHlsQuotedString("English \"CC\" \\ test\n#EXT-X-ENDLIST\u0001");

        Assert.Multiple(() =>
        {
            Assert.That(escaped, Is.EqualTo("English 'CC' / test#EXT-X-ENDLIST"));
            Assert.That(escaped, Does.Not.Contain('\n').And.Not.Contain('\u0001'));
        });
    }

    [Test]
    public void BuildMasterPlaylist_ReplacesInvalidLanguageTag()
    {
        var track = new TvGuideSubtitleTrack(
            2,
            "not a language/tag",
            "Captions",
            new TvGuideSubtitleTrackKey(string.Empty, string.Empty, false, false));

        var playlist = HlsManager.BuildMasterPlaylist(
            "0123456789abcdef0123456789abcdef",
            4_448_000,
            1280,
            720,
            track);

        Assert.That(playlist, Does.Contain("LANGUAGE=\"und\""));
    }

    [Test]
    public void BuildMasterPlaylist_RejectsChannelIdentifier()
    {
        Assert.That(
            () => HlsManager.BuildMasterPlaylist(
                "tvguide_comedy",
                4_384_000,
                1920,
                1080),
            Throws.ArgumentException);
    }

    [Test]
    public void PublicApiBaseUrl_UsesRequestAwareHostOverloadWhenHttpContextExists()
    {
        var appHost = DispatchProxy.Create<IServerApplicationHost, ApplicationHostProxy>();
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext(),
        };

        var result = TvGuideApiUrl.GetPublicBaseUrl(appHost, httpContextAccessor);

        Assert.That(result, Is.EqualTo("https://public.example/jellyfin"));
        Assert.That(((ApplicationHostProxy)(object)appHost).RequestOverloadCalls, Is.EqualTo(1));
    }

    [Test]
    public void PublicApiBaseUrl_RestoresHttpsFromSameHostBrowserOrigin()
    {
        var appHost = DispatchProxy.Create<IServerApplicationHost, ApplicationHostProxy>();
        ((ApplicationHostProxy)(object)appHost).RequestApiUrl =
            "http://jellyfin.internal.devo.land/jellyfin/";
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("jellyfin.internal.devo.land");
        context.Request.Headers["Origin"] = "https://jellyfin.internal.devo.land";
        var httpContextAccessor = new HttpContextAccessor { HttpContext = context };

        var result = TvGuideApiUrl.GetPublicBaseUrl(appHost, httpContextAccessor);

        Assert.That(result, Is.EqualTo("https://jellyfin.internal.devo.land/jellyfin"));
    }

    [TestCase("X-Forwarded-Proto", "https, http")]
    [TestCase("Forwarded", "for=192.0.2.10;proto=\"https\";host=jellyfin.internal.devo.land")]
    public void PublicApiBaseUrl_RestoresHttpsFromForwardedProto(string headerName, string headerValue)
    {
        var appHost = DispatchProxy.Create<IServerApplicationHost, ApplicationHostProxy>();
        ((ApplicationHostProxy)(object)appHost).RequestApiUrl =
            "http://jellyfin.internal.devo.land/";
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("jellyfin.internal.devo.land");
        context.Request.Headers[headerName] = headerValue;
        var httpContextAccessor = new HttpContextAccessor { HttpContext = context };

        var result = TvGuideApiUrl.GetPublicBaseUrl(appHost, httpContextAccessor);

        Assert.That(result, Is.EqualTo("https://jellyfin.internal.devo.land"));
    }

    [Test]
    public void PublicApiBaseUrl_DoesNotAdoptSchemeFromCrossOriginHeader()
    {
        var appHost = DispatchProxy.Create<IServerApplicationHost, ApplicationHostProxy>();
        ((ApplicationHostProxy)(object)appHost).RequestApiUrl =
            "http://jellyfin.internal.devo.land/";
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("jellyfin.internal.devo.land");
        context.Request.Headers["Origin"] = "https://example.invalid";
        var httpContextAccessor = new HttpContextAccessor { HttpContext = context };

        var result = TvGuideApiUrl.GetPublicBaseUrl(appHost, httpContextAccessor);

        Assert.That(result, Is.EqualTo("http://jellyfin.internal.devo.land"));
    }

    [Test]
    public void PublicApiBaseUrl_FallsBackToHostResolutionOutsideRequest()
    {
        var appHost = DispatchProxy.Create<IServerApplicationHost, ApplicationHostProxy>();
        var httpContextAccessor = new HttpContextAccessor();

        var result = TvGuideApiUrl.GetPublicBaseUrl(appHost, httpContextAccessor);

        Assert.That(result, Is.EqualTo("http://192.0.2.10:8096/jellyfin"));
        Assert.That(((ApplicationHostProxy)(object)appHost).HostnameOverloadCalls, Is.EqualTo(1));
    }

    [Test]
    public void IsVariantPlaylistReady_ReturnsFalseWhenPlaylistExistsWithoutFinishedSegments()
    {
        var directory = CreateTempDirectory();
        try
        {
            var playlistPath = Path.Combine(directory, "video_clean.m3u8");
            File.WriteAllText(playlistPath, "#EXTM3U");

            Assert.That(TvGuideHlsPlaylist.IsVariantPlaylistReady(directory, playlistPath, TvGuideHlsPlaylist.CleanVariantName), Is.False);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void IsVariantPlaylistReady_IgnoresTemporarySegments()
    {
        var directory = CreateTempDirectory();
        try
        {
            var playlistPath = Path.Combine(directory, "video_clean.m3u8");
            File.WriteAllText(playlistPath, "#EXTM3U");
            File.WriteAllText(Path.Combine(directory, "seg_clean_0.ts.tmp"), string.Empty);

            Assert.That(TvGuideHlsPlaylist.IsVariantPlaylistReady(directory, playlistPath, TvGuideHlsPlaylist.CleanVariantName), Is.False);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void IsVariantPlaylistReady_ReturnsTrueWhenPlaylistAndFinishedSegmentExist()
    {
        var directory = CreateTempDirectory();
        try
        {
            var playlistPath = Path.Combine(directory, "video_clean.m3u8");
            File.WriteAllText(playlistPath, "#EXTM3U");
            File.WriteAllText(Path.Combine(directory, "seg_clean_0.ts"), string.Empty);

            Assert.That(TvGuideHlsPlaylist.IsVariantPlaylistReady(directory, playlistPath, TvGuideHlsPlaylist.CleanVariantName), Is.True);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tvguide-stream-controller-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private class ApplicationHostProxy : DispatchProxy
    {
        public int RequestOverloadCalls { get; private set; }

        public int HostnameOverloadCalls { get; private set; }

        public string RequestApiUrl { get; set; } = "https://public.example/jellyfin/";

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IServerApplicationHost.GetSmartApiUrl)
                && args is [HttpRequest])
            {
                RequestOverloadCalls++;
                return RequestApiUrl;
            }

            if (targetMethod?.Name == nameof(IServerApplicationHost.GetSmartApiUrl)
                && args is [string])
            {
                HostnameOverloadCalls++;
                return "http://192.0.2.10:8096/jellyfin/";
            }

            if (targetMethod?.ReturnType == typeof(string))
            {
                return string.Empty;
            }

            if (targetMethod?.ReturnType == typeof(bool))
            {
                return false;
            }

            if (targetMethod?.ReturnType == typeof(int))
            {
                return 0;
            }

            return null;
        }
    }
}
