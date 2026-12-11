#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public sealed class TvGuideServiceTest
{
    [Test]
    public void CreateTimerAsync_FailsInsteadOfReportingFalseSuccess()
    {
        var service = CreateService();

        Assert.That(
            async () => await service.CreateTimerAsync(new TimerInfo(), CancellationToken.None),
            Throws.TypeOf<System.NotSupportedException>()
                .With.Message.Contains("do not support recordings"));
    }

    [Test]
    public void GetNewTimerDefaultsAsync_FailsBeforePresentingRecordingOptions()
    {
        var service = CreateService();

        Assert.That(
            async () => await service.GetNewTimerDefaultsAsync(CancellationToken.None),
            Throws.TypeOf<System.NotSupportedException>());
    }

    [Test]
    public void TimerMutation_HonorsCancellation()
    {
        var service = CreateService();
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        Assert.That(
            async () => await service.CancelTimerAsync("timer", cancellationTokenSource.Token),
            Throws.TypeOf<System.OperationCanceledException>());
    }

    [Test]
    public async Task AdvertisedMediaSource_DoesNotResolveTheSchedule()
    {
        var service = new TvGuideService(
            channelManager: null!,
            scheduleGenerator: null!,
            appHost: DispatchProxy.Create<IServerApplicationHost, ServerApplicationHostProxy>(),
            httpContextAccessor: new HttpContextAccessor(),
            hlsManager: null!,
            loggerFactory: NullLoggerFactory.Instance,
            logger: NullLogger<TvGuideService>.Instance,
            openTokens: new TvGuideOpenTokenRegistry());

        var sources = await service
            .GetChannelStreamMediaSources("tvguide_comedy", CancellationToken.None)
            .ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(sources, Has.Count.EqualTo(1));
            Assert.That(HlsManager.IsOpaqueStreamId(sources[0].Id), Is.True);
            Assert.That(sources[0].MediaStreams, Has.Count.EqualTo(2));
            Assert.That(sources[0].Path, Does.Contain("/hls/unopened/stream.m3u8"));
            Assert.That(sources[0].AnalyzeDurationMs, Is.EqualTo(100));
        });
    }

    [Test]
    public void PreOpenToken_IsOpaqueChannelBoundOneUseAndExpiring()
    {
        var now = new DateTime(2026, 8, 17, 12, 0, 0, DateTimeKind.Utc);
        var registry = new TvGuideOpenTokenRegistry(() => now);
        var token = registry.Issue("tvguide_comedy");

        Assert.Multiple(() =>
        {
            Assert.That(HlsManager.IsOpaqueStreamId(token), Is.True);
            Assert.That(token, Is.Not.EqualTo("tvguide_comedy"));
            Assert.That(registry.PendingCount, Is.EqualTo(1));
            Assert.That(registry.TryConsume(token, "tvguide_drama"), Is.False);
            Assert.That(registry.TryConsume(token, "tvguide_comedy"), Is.False);
        });

        var expiringToken = registry.Issue("tvguide_comedy");
        now += TvGuideOpenTokenRegistry.TokenLifetime;

        Assert.Multiple(() =>
        {
            Assert.That(registry.TryConsume(expiringToken, "tvguide_comedy"), Is.False);
            Assert.That(registry.PendingCount, Is.Zero);
        });
    }

    [Test]
    public void PreOpenToken_PreservesStableMediaSourceIdentity()
    {
        var registry = new TvGuideOpenTokenRegistry();
        var token = registry.Issue("tvguide_comedy", "stable-media-source-id");

        Assert.That(
            registry.TryConsume(token, out var channelId, out var mediaSourceId),
            Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(channelId, Is.EqualTo("tvguide_comedy"));
            Assert.That(mediaSourceId, Is.EqualTo("stable-media-source-id"));
            Assert.That(registry.TryConsume(token, out _, out _), Is.False);
        });
    }

    [Test]
    public void PreOpenToken_PreservesBoundPlaybackMode()
    {
        var registry = new TvGuideOpenTokenRegistry();
        var token = registry.Issue(
            "tvguide_comedy",
            "stable-media-source-id",
            TvGuidePlaybackMode.DirectWithCaptions);

        Assert.That(
            registry.TryConsume(token, out var channelId, out var mediaSourceId, out var playbackMode),
            Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(channelId, Is.EqualTo("tvguide_comedy"));
            Assert.That(mediaSourceId, Is.EqualTo("stable-media-source-id"));
            Assert.That(playbackMode, Is.EqualTo(TvGuidePlaybackMode.DirectWithCaptions));
        });
    }

    [Test]
    public void PreOpenTokenRegistry_RemainsBoundedAndEvictsTheOldestCapability()
    {
        var registry = new TvGuideOpenTokenRegistry();
        var oldest = registry.Issue("tvguide_comedy");
        string newest = string.Empty;

        for (var index = 0; index < TvGuideOpenTokenRegistry.MaximumPendingTokens; index++)
        {
            newest = registry.Issue("tvguide_comedy");
        }

        Assert.Multiple(() =>
        {
            Assert.That(registry.PendingCount, Is.EqualTo(TvGuideOpenTokenRegistry.MaximumPendingTokens));
            Assert.That(registry.TryConsume(oldest, "tvguide_comedy"), Is.False);
            Assert.That(registry.TryConsume(newest, "tvguide_comedy"), Is.True);
            Assert.That(registry.TryConsume(newest, "tvguide_comedy"), Is.False);
        });
    }

    [Test]
    public async Task AdvertisedCapability_IsRequiredOnceBeforeSafeActiveStreamSharing()
    {
        var root = Path.Combine(Path.GetTempPath(), "tvguide-service-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var manager = new HlsManager(
                (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken),
                root,
                NullLogger<HlsManager>.Instance);
            var registry = new TvGuideOpenTokenRegistry();
            var service = CreateService(manager, registry);
            var advertisedSource = service.CreateManagedMediaSource(
                "tvguide_comedy",
                Array.Empty<ScheduleSlot>());
            using var active = new TvGuideHlsLiveStream(
                "tvguide_comedy",
                new MediaSourceInfo { MediaStreams = Array.Empty<MediaStream>() },
                manager,
                NullLogger<TvGuideHlsLiveStream>.Instance);
            await active.Open(CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(HlsManager.IsOpaqueStreamId(advertisedSource.Id), Is.True);
                Assert.That(advertisedSource.Id, Is.Not.EqualTo("tvguide_comedy"));
                Assert.That(advertisedSource.Path, Does.Contain("/hls/unopened/stream.m3u8"));
            });

            var shared = await service.GetChannelStreamWithDirectStreamProvider(
                "tvguide_comedy",
                advertisedSource.Id,
                new List<ILiveStream> { active },
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(shared, Is.SameAs(active));
                Assert.That(active.ConsumerCount, Is.EqualTo(2));
                Assert.That(active.MediaSource.Path, Does.Contain($"/hls/{active.UniqueId}/stream.m3u8"));
            });

            Assert.That(
                async () => await service.GetChannelStreamWithDirectStreamProvider(
                    "tvguide_comedy",
                    advertisedSource.Id,
                    new List<ILiveStream> { active },
                    CancellationToken.None),
                Throws.TypeOf<SecurityException>());
            Assert.That(
                async () => await service.GetChannelStreamWithDirectStreamProvider(
                    "tvguide_comedy",
                    "tvguide_comedy",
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

    private static TvGuideService CreateService()
        => new(
            channelManager: null!,
            scheduleGenerator: null!,
            appHost: null!,
            httpContextAccessor: null!,
            hlsManager: null!,
            loggerFactory: null!,
            logger: null!);

    private static TvGuideService CreateService(
        HlsManager hlsManager,
        TvGuideOpenTokenRegistry openTokens)
        => new(
            channelManager: null!,
            scheduleGenerator: null!,
            appHost: DispatchProxy.Create<IServerApplicationHost, ServerApplicationHostProxy>(),
            httpContextAccessor: new HttpContextAccessor(),
            hlsManager,
            loggerFactory: NullLoggerFactory.Instance,
            logger: NullLogger<TvGuideService>.Instance,
            openTokens);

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
            if (string.Equals(targetMethod?.Name, nameof(IServerApplicationHost.GetSmartApiUrl), StringComparison.Ordinal))
            {
                return "https://jellyfin.test";
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
