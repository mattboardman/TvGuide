#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public sealed class TvGuideMediaSourceProviderTest
{
    [Test]
    public async Task GetMediaSources_AdvertisesItemIdentityAndProgressiveHlsMetadata()
    {
        var configuration = new TvGuideConfiguration();
        var provider = CreateProvider(CreateService(), configuration);
        var channel = CreateChannel();

        var mediaSource = (await provider
                .GetMediaSources(channel, CancellationToken.None)
                .ConfigureAwait(false))
            .Single();
        var video = mediaSource.MediaStreams.Single(stream => stream.Type == MediaStreamType.Video);
        var audio = mediaSource.MediaStreams.Single(stream => stream.Type == MediaStreamType.Audio);

        Assert.Multiple(() =>
        {
            Assert.That(
                mediaSource.Id,
                Is.EqualTo(channel.Id.ToString("N", CultureInfo.InvariantCulture)));
            Assert.That(HlsManager.IsOpaqueStreamId(mediaSource.OpenToken), Is.True);
            Assert.That(mediaSource.OpenToken, Is.Not.EqualTo(mediaSource.Id));
            Assert.That(mediaSource.Path, Does.EndWith("/api/tvguide/hls/unopened/stream.m3u8"));
            Assert.That(mediaSource.Protocol, Is.EqualTo(MediaProtocol.Http));
            Assert.That(mediaSource.IsRemote, Is.False);
            Assert.That(mediaSource.Container, Is.EqualTo("hls"));
            Assert.That(mediaSource.SupportsDirectPlay, Is.True);
            Assert.That(mediaSource.SupportsDirectStream, Is.False);
            Assert.That(mediaSource.SupportsTranscoding, Is.True);
            Assert.That(mediaSource.RequiresOpening, Is.True);
            Assert.That(mediaSource.RequiresClosing, Is.True);
            Assert.That(mediaSource.SupportsProbing, Is.False);
            Assert.That(mediaSource.UseMostCompatibleTranscodingProfile, Is.False);
            Assert.That(video.Codec, Is.EqualTo("h264"));
            Assert.That(video.Index, Is.Zero);
            Assert.That(video.IsInterlaced, Is.False);
            Assert.That(audio.Codec, Is.EqualTo("aac"));
            Assert.That(audio.Index, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task GetMediaSources_HlsCaptionsAdvertiseSameIdModeBoundPair()
    {
        var configuration = new TvGuideConfiguration
        {
            SubtitleMode = TvGuideSubtitleMode.HlsWebVtt,
        };
        var provider = CreateProvider(CreateService(), configuration);
        var channel = CreateChannel();

        var sources = (await provider
                .GetMediaSources(channel, CancellationToken.None)
                .ConfigureAwait(false))
            .ToArray();

        Assert.That(sources, Has.Length.EqualTo(2));
        var fallback = sources[0];
        var direct = sources[1];
        var subtitle = direct.MediaStreams.Single(stream => stream.Type == MediaStreamType.Subtitle);
        Assert.Multiple(() =>
        {
            Assert.That(fallback.Id, Is.EqualTo(direct.Id));
            Assert.That(fallback.Id, Is.EqualTo(channel.Id.ToString("N", CultureInfo.InvariantCulture)));
            Assert.That(fallback.OpenToken, Is.Not.EqualTo(direct.OpenToken));
            Assert.That(fallback.SupportsDirectPlay, Is.False);
            Assert.That(fallback.SupportsTranscoding, Is.True);
            Assert.That(fallback.MediaStreams, Has.None.Matches<MediaStream>(
                stream => stream.Type == MediaStreamType.Subtitle));
            Assert.That(direct.SupportsDirectPlay, Is.True);
            Assert.That(direct.SupportsTranscoding, Is.False);
            Assert.That(subtitle.Index, Is.EqualTo(2));
            Assert.That(subtitle.Codec, Is.EqualTo("vtt"));
            Assert.That(subtitle.IsExternal, Is.False);
            Assert.That(subtitle.SupportsExternalStream, Is.False);
            Assert.That(subtitle.Path, Is.Null);
            Assert.That(subtitle.DeliveryUrl, Is.Null);
            Assert.That(subtitle.DeliveryMethod, Is.EqualTo(MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.Embed));
        });
    }

    [Test]
    public async Task GetMediaSources_GenericSubtitleLookupAddsOnlyServerLocalBootstrapPath()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tvguide-provider-bootstrap-test-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        using var manager = new HlsManager(
            (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken),
            root,
            NullLogger<HlsManager>.Instance);
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext(),
        };
        httpContextAccessor.HttpContext.Request.Path =
            "/Videos/item/media/Subtitles/2/0/Stream.js";
        var configuration = new TvGuideConfiguration
        {
            SubtitleMode = TvGuideSubtitleMode.HlsWebVtt,
        };
        var provider = CreateProvider(
            CreateService(manager, httpContextAccessor),
            configuration);

        var fallback = (await provider
                .GetMediaSources(CreateChannel(), CancellationToken.None)
                .ConfigureAwait(false))
            .First();
        var bootstrap = fallback.MediaStreams.Single(stream => stream.Type == MediaStreamType.Subtitle);

        Assert.Multiple(() =>
        {
            Assert.That(bootstrap.IsExternal, Is.True);
            Assert.That(bootstrap.Path, Does.EndWith(HlsManager.WebSubtitleSelectionBootstrapFileName));
            Assert.That(Path.IsPathRooted(bootstrap.Path), Is.True);
            Assert.That(File.Exists(bootstrap.Path), Is.True);
            Assert.That(
                File.ReadAllText(bootstrap.Path),
                Is.EqualTo(HlsManager.WebSubtitleSelectionBootstrapDocument));
        });

        Directory.Delete(root, recursive: true);
    }

    [Test]
    public async Task OpenMediaSource_ModeBoundTokensCannotReuseTheOtherTransport()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tvguide-provider-mode-test-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(root);
        try
        {
            using var manager = new HlsManager(
                (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken),
                root,
                NullLogger<HlsManager>.Instance);
            var configuration = new TvGuideConfiguration
            {
                SubtitleMode = TvGuideSubtitleMode.HlsWebVtt,
            };
            var provider = CreateProvider(CreateService(manager), configuration);
            var channel = CreateChannel();
            var sources = (await provider.GetMediaSources(channel, CancellationToken.None).ConfigureAwait(false))
                .ToArray();
            using var fallback = new TvGuideHlsLiveStream(
                channel.ExternalId,
                new MediaSourceInfo { Id = sources[0].Id, MediaStreams = Array.Empty<MediaStream>() },
                TvGuidePlaybackMode.TranscodeWithoutCaptions,
                manager,
                NullLogger<TvGuideHlsLiveStream>.Instance);
            using var direct = new TvGuideHlsLiveStream(
                channel.ExternalId,
                new MediaSourceInfo { Id = sources[1].Id, MediaStreams = Array.Empty<MediaStream>() },
                TvGuidePlaybackMode.DirectWithCaptions,
                manager,
                NullLogger<TvGuideHlsLiveStream>.Instance);
            await fallback.Open(CancellationToken.None).ConfigureAwait(false);
            await direct.Open(CancellationToken.None).ConfigureAwait(false);

            var openedFallback = await provider.OpenMediaSource(
                sources[0].OpenToken,
                new List<ILiveStream> { direct, fallback },
                CancellationToken.None).ConfigureAwait(false);
            var openedDirect = await provider.OpenMediaSource(
                sources[1].OpenToken,
                new List<ILiveStream> { fallback, direct },
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(openedFallback, Is.SameAs(fallback));
                Assert.That(openedDirect, Is.SameAs(direct));
                Assert.That(fallback.ConsumerCount, Is.EqualTo(2));
                Assert.That(direct.ConsumerCount, Is.EqualTo(2));
            });
            await fallback.Close().ConfigureAwait(false);
            await direct.Close().ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task GetMediaSources_IgnoresItemsTheProviderDoesNotOwn()
    {
        var configuration = new TvGuideConfiguration();
        var provider = CreateProvider(CreateService(), configuration);
        BaseItem[] items =
        {
            new Movie { Id = Guid.NewGuid() },
            CreateChannel(serviceName: "OtherLiveTvService"),
            CreateChannel(channelId: "other_channel"),
            CreateChannel(channelType: ChannelType.Radio),
            CreateChannel(itemId: Guid.Empty),
        };

        foreach (var item in items)
        {
            var mediaSources = await provider
                .GetMediaSources(item, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(mediaSources, Is.Empty, $"Unexpected source for {item.GetType().Name}");
        }

        configuration.EnableDirectPlaySidecar = false;
        var disabledSources = await provider
            .GetMediaSources(CreateChannel(), CancellationToken.None)
            .ConfigureAwait(false);
        Assert.That(disabledSources, Is.Empty);
    }

    [Test]
    public async Task OpenMediaSource_ConsumesBoundCapabilityAndReusesActiveStream()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tvguide-provider-test-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(root);

        try
        {
            using var manager = new HlsManager(
                (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken),
                root,
                NullLogger<HlsManager>.Instance);
            var configuration = new TvGuideConfiguration();
            var provider = CreateProvider(CreateService(manager), configuration);
            var channel = CreateChannel();
            var mediaSource = (await provider
                    .GetMediaSources(channel, CancellationToken.None)
                    .ConfigureAwait(false))
                .Single();
            using var active = new TvGuideHlsLiveStream(
                channel.ExternalId,
                new MediaSourceInfo
                {
                    Id = mediaSource.Id,
                    MediaStreams = Array.Empty<MediaStream>(),
                },
                manager,
                NullLogger<TvGuideHlsLiveStream>.Instance);
            await active.Open(CancellationToken.None).ConfigureAwait(false);

            var opened = await provider.OpenMediaSource(
                mediaSource.OpenToken,
                new List<ILiveStream> { active },
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(opened, Is.SameAs(active));
                Assert.That(active.ConsumerCount, Is.EqualTo(2));
                Assert.That(active.MediaSource.Id, Is.EqualTo(mediaSource.Id));
                Assert.That(HlsManager.IsOpaqueStreamId(active.MediaSource.LiveStreamId), Is.True);
                Assert.That(active.MediaSource.LiveStreamId, Is.EqualTo(active.UniqueId));
            });

            Assert.That(
                async () => await provider.OpenMediaSource(
                    mediaSource.OpenToken,
                    new List<ILiveStream> { active },
                    CancellationToken.None),
                Throws.TypeOf<SecurityException>());

            await active.Close().ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task OpenMediaSource_RollbackConsumesPreviouslyAdvertisedCapability()
    {
        var configuration = new TvGuideConfiguration();
        var provider = CreateProvider(CreateService(), configuration);
        var mediaSource = (await provider
                .GetMediaSources(CreateChannel(), CancellationToken.None)
                .ConfigureAwait(false))
            .Single();

        configuration.EnableDirectPlaySidecar = false;
        Assert.That(
            async () => await provider.OpenMediaSource(
                mediaSource.OpenToken,
                new List<ILiveStream>(),
                CancellationToken.None),
            Throws.TypeOf<SecurityException>());

        configuration.EnableDirectPlaySidecar = true;
        Assert.That(
            async () => await provider.OpenMediaSource(
                mediaSource.OpenToken,
                new List<ILiveStream>(),
                CancellationToken.None),
            Throws.TypeOf<SecurityException>());
    }

    private static TvGuideMediaSourceProvider CreateProvider(
        TvGuideService service,
        TvGuideConfiguration configuration)
        => new(
            service,
            new TvGuideOpenTokenRegistry(),
            () => configuration,
            NullLogger<TvGuideMediaSourceProvider>.Instance);

    private static TvGuideService CreateService(
        HlsManager? hlsManager = null,
        IHttpContextAccessor? httpContextAccessor = null)
        => new(
            channelManager: null!,
            scheduleGenerator: null!,
            appHost: DispatchProxy.Create<IServerApplicationHost, ServerApplicationHostProxy>(),
            httpContextAccessor: httpContextAccessor ?? new HttpContextAccessor(),
            hlsManager: hlsManager!,
            loggerFactory: NullLoggerFactory.Instance,
            logger: NullLogger<TvGuideService>.Instance,
            openTokens: new TvGuideOpenTokenRegistry());

    private static LiveTvChannel CreateChannel(
        string serviceName = TvGuideService.ServiceName,
        string channelId = "tvguide_genre_0123456789abcdef0123456789abcdef",
        ChannelType channelType = ChannelType.TV,
        Guid? itemId = null)
        => new()
        {
            Id = itemId ?? Guid.NewGuid(),
            ServiceName = serviceName,
            ExternalId = channelId,
            ChannelType = channelType,
        };

    private static async Task WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private class ServerApplicationHostProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (string.Equals(
                    targetMethod?.Name,
                    nameof(IServerApplicationHost.GetSmartApiUrl),
                    StringComparison.Ordinal))
            {
                return "https://jellyfin.test";
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }

}
