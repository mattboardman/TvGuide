using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public class HlsManagerTest
{
    [Test]
    public void CreateFirstVideoPtsProbeStartInfo_BoundsAnalysisAndReadsOneVideoPacket()
    {
        var startInfo = HlsManager.CreateFirstVideoPtsProbeStartInfo(
            "/managed/ffprobe",
            "/tmp/tvguide/segment.ts");

        Assert.Multiple(() =>
        {
            Assert.That(startInfo.FileName, Is.EqualTo("/managed/ffprobe"));
            Assert.That(startInfo.RedirectStandardOutput, Is.True);
            Assert.That(startInfo.RedirectStandardError, Is.True);
            Assert.That(
                startInfo.ArgumentList.ToArray(),
                Is.EqualTo(new[]
                {
                    "-v", "error",
                    "-analyzeduration", "100000",
                    "-probesize", "1000000",
                    "-select_streams", "v:0",
                    "-read_intervals", "%+#1",
                    "-show_entries", "packet=pts",
                    "-of", "csv=p=0",
                    "/tmp/tvguide/segment.ts",
                }));
        });
    }

    [Test]
    public void IsOpaqueStreamId_OnlyAcceptsCanonicalLowercaseGuids()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HlsManager.IsOpaqueStreamId("0123456789abcdef0123456789abcdef"), Is.True);
            Assert.That(HlsManager.IsOpaqueStreamId("0123456789ABCDEF0123456789ABCDEF"), Is.False);
            Assert.That(HlsManager.IsOpaqueStreamId("01234567-89ab-cdef-0123-456789abcdef"), Is.False);
            Assert.That(HlsManager.IsOpaqueStreamId("tvguide_comedy"), Is.False);
            Assert.That(HlsManager.IsOpaqueStreamId(null), Is.False);
        });
    }

    [Test]
    public void ResolveGenerationDirectory_AlwaysStaysUnderRoot()
    {
        var root = CreateTempRoot();
        try
        {
            var generationId = Guid.NewGuid().ToString("N");
            var directory = HlsManager.ResolveGenerationDirectory(root, generationId);
            var normalizedRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;

            Assert.That(directory, Does.StartWith(normalizedRoot));
            Assert.That(Path.GetFileName(directory), Is.EqualTo(generationId));
            Assert.That(
                () => HlsManager.ResolveGenerationDirectory(root, "../outside"),
                Throws.ArgumentException);
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public void WebSubtitleSelectionBootstrap_ReplacesLegacyZeroCueDocument()
    {
        var root = CreateTempRoot();
        var path = Path.Combine(root, HlsManager.WebSubtitleSelectionBootstrapFileName);
        File.WriteAllText(path, "WEBVTT\n\n");

        try
        {
            using var manager = CreateManager(
                root,
                (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken));

            Assert.Multiple(() =>
            {
                Assert.That(manager.GetOrCreateWebSubtitleSelectionBootstrapPath(), Is.EqualTo(path));
                Assert.That(
                    File.ReadAllText(path),
                    Is.EqualTo(HlsManager.WebSubtitleSelectionBootstrapDocument));
            });
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public void AddHlsMuxerArguments_BoundsSegmentRetentionAndUsesOneCleanVariant()
    {
        var directory = CreateTempRoot();
        try
        {
            var args = new List<string>();
            var session = new HlsManager.HlsSession(
                "0123456789abcdef0123456789abcdef",
                "tvguide_comedy",
                "fedcba9876543210fedcba9876543210",
                directory,
                hlsStartNumber: 42);

            HlsManager.AddHlsMuxerArguments(args, session);
            var hlsFlags = args[args.IndexOf("-hls_flags") + 1];

            Assert.Multiple(() =>
            {
                Assert.That(
                    args[args.IndexOf("-output_ts_offset") + 1],
                    Is.EqualTo("0.000000"));
                Assert.That(
                    args[args.IndexOf("-hls_list_size") + 1],
                    Is.EqualTo("30"));
                Assert.That(
                    args[args.IndexOf("-hls_delete_threshold") + 1],
                    Is.EqualTo("2"));
                Assert.That(args[args.IndexOf("-muxdelay") + 1], Is.EqualTo("0"));
                Assert.That(args[args.IndexOf("-muxpreload") + 1], Is.EqualTo("0"));
                Assert.That(hlsFlags, Does.Contain("append_list"));
                Assert.That(hlsFlags, Does.Contain("program_date_time"));
                Assert.That(hlsFlags, Does.Not.Contain("discont_start"));
                Assert.That(args, Does.Contain(Path.Combine(directory, "seg_clean_%d.ts")));
                Assert.That(args, Does.Contain(Path.Combine(directory, "video_clean.m3u8")));
                Assert.That(args[args.IndexOf("-hls_base_url") + 1], Is.EqualTo("./"));
                Assert.That(args.Any(argument => argument.StartsWith("http", StringComparison.OrdinalIgnoreCase)), Is.False);
                Assert.That(args, Does.Not.Contain("-var_stream_map"));
                Assert.That(args.Any(argument => argument.Contains("seg_cc", StringComparison.Ordinal)), Is.False);
            });
        }
        finally
        {
            DeleteDirectoryIfPresent(directory);
        }
    }

    [Test]
    public void AddHlsMuxerArguments_AppliesContinuousPresentationTimestampOffset()
    {
        var directory = CreateTempRoot();
        try
        {
            var args = new List<string>();
            var session = new HlsManager.HlsSession(
                "0123456789abcdef0123456789abcdef",
                "tvguide_comedy",
                "fedcba9876543210fedcba9876543210",
                directory,
                hlsStartNumber: 42);

            HlsManager.AddHlsMuxerArguments(args, session, outputTimestampOffsetSeconds: 482.1256);

            Assert.That(
                args[args.IndexOf("-output_ts_offset") + 1],
                Is.EqualTo("482.125600"));
        }
        finally
        {
            DeleteDirectoryIfPresent(directory);
        }
    }

    [Test]
    public void PresentationTimestampOffset_UsesFirstSourcePositionAsStableOrigin()
    {
        var directory = CreateTempRoot();
        try
        {
            var session = new HlsManager.HlsSession(
                "0123456789abcdef0123456789abcdef",
                "tvguide_comedy",
                "fedcba9876543210fedcba9876543210",
                directory,
                hlsStartNumber: 42);
            var firstSourcePosition = new DateTime(2026, 8, 19, 23, 32, 23, DateTimeKind.Utc);

            Assert.Multiple(() =>
            {
                Assert.That(
                    session.GetPresentationTimestampOffsetSeconds(firstSourcePosition),
                    Is.Zero);
                Assert.That(
                    session.GetPresentationTimestampOffsetSeconds(firstSourcePosition.AddSeconds(482.126)),
                    Is.EqualTo(482.126).Within(0.000_001));
                Assert.That(
                    () => session.GetPresentationTimestampOffsetSeconds(firstSourcePosition.AddTicks(-1)),
                    Throws.InvalidOperationException);
            });
        }
        finally
        {
            DeleteDirectoryIfPresent(directory);
        }
    }

    [Test]
    public void AddHlsMuxerArguments_AddsDiscontinuityOnlyAfterMediaIsCommitted()
    {
        var directory = CreateTempRoot();
        try
        {
            var session = new HlsManager.HlsSession(
                "0123456789abcdef0123456789abcdef",
                "tvguide_comedy",
                "fedcba9876543210fedcba9876543210",
                directory,
                hlsStartNumber: 42);
            var initialArgs = new List<string>();
            var incompleteRetryArgs = new List<string>();
            var appendedArgs = new List<string>();

            HlsManager.AddHlsMuxerArguments(initialArgs, session);
            File.WriteAllText(Path.Combine(directory, "video_clean.m3u8"), "#EXTM3U\n");
            File.WriteAllText(Path.Combine(directory, "seg_clean_42.ts"), string.Empty);
            HlsManager.AddHlsMuxerArguments(incompleteRetryArgs, session);
            File.WriteAllText(
                Path.Combine(directory, "video_clean.m3u8"),
                "#EXTM3U\n"
                + "#EXT-X-TARGETDURATION:1\n"
                + "#EXT-X-MEDIA-SEQUENCE:42\n"
                + "#EXTINF:1.0,\n"
                + "./seg_clean_42.ts\n");
            HlsManager.AddHlsMuxerArguments(appendedArgs, session);

            Assert.Multiple(() =>
            {
                Assert.That(
                    initialArgs[initialArgs.IndexOf("-hls_flags") + 1],
                    Does.Not.Contain("discont_start"));
                Assert.That(
                    incompleteRetryArgs[incompleteRetryArgs.IndexOf("-hls_flags") + 1],
                    Does.Not.Contain("discont_start"));
                Assert.That(
                    appendedArgs[appendedArgs.IndexOf("-hls_flags") + 1],
                    Does.Contain("discont_start"));
            });
        }
        finally
        {
            DeleteDirectoryIfPresent(directory);
        }
    }

    [Test]
    public void AddHlsMuxerArguments_ReusesSessionStartNumberAcrossProgramBatches()
    {
        var directory = CreateTempRoot();
        var session = new HlsManager.HlsSession(
            "0123456789abcdef0123456789abcdef",
            "tvguide_comedy",
            "fedcba9876543210fedcba9876543210",
            directory,
            hlsStartNumber: 1_234_567_890);
        var firstBatchArgs = new List<string>();
        var secondBatchArgs = new List<string>();
        try
        {
            HlsManager.AddHlsMuxerArguments(firstBatchArgs, session);
            HlsManager.AddHlsMuxerArguments(secondBatchArgs, session);

            var firstStartIndex = firstBatchArgs.IndexOf("-start_number");
            var secondStartIndex = secondBatchArgs.IndexOf("-start_number");
            Assert.Multiple(() =>
            {
                Assert.That(firstStartIndex, Is.GreaterThanOrEqualTo(0));
                Assert.That(secondStartIndex, Is.GreaterThanOrEqualTo(0));
                Assert.That(firstBatchArgs[firstStartIndex + 1], Is.EqualTo("1234567890"));
                Assert.That(secondBatchArgs[secondStartIndex + 1], Is.EqualTo("1234567890"));
                Assert.That(
                    firstBatchArgs[firstBatchArgs.IndexOf("-hls_flags") + 1],
                    Does.Contain("append_list"));
                Assert.That(
                    secondBatchArgs[secondBatchArgs.IndexOf("-hls_flags") + 1],
                    Does.Contain("append_list"));
            });
        }
        finally
        {
            DeleteDirectoryIfPresent(directory);
        }
    }

    [Test]
    public void BoundedTextBuffer_RetainsOnlyTheConfiguredTail()
    {
        var buffer = new HlsManager.BoundedTextBuffer(8);

        buffer.Append("abcdef".AsSpan());
        buffer.Append("ghijkl".AsSpan());

        Assert.That(buffer.ToString(), Is.EqualTo("efghijkl"));
    }

    [Test]
    public void ScheduleSnapshotChange_IsDetectedBeforeTheNextProducerBatch()
    {
        var first = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Id = Guid.NewGuid(),
            RunTimeTicks = TimeSpan.FromMinutes(30).Ticks,
            DateModified = new DateTime(2026, 8, 17, 12, 0, 0, DateTimeKind.Utc),
        };
        var initialItems = new List<MediaBrowser.Controller.Entities.BaseItem> { first };
        var fingerprint = ScheduleGenerator.ComputeItemFingerprint(initialItems, CancellationToken.None);

        var addedMembership = new List<MediaBrowser.Controller.Entities.BaseItem>
        {
            first,
            new MediaBrowser.Controller.Entities.Movies.Movie
            {
                Id = Guid.NewGuid(),
                RunTimeTicks = TimeSpan.FromMinutes(45).Ticks,
            },
        };

        Assert.Multiple(() =>
        {
            Assert.That(
                HlsManager.IsScheduleSnapshotCurrent(fingerprint, initialItems),
                Is.True);
            Assert.That(
                HlsManager.IsScheduleSnapshotCurrent(fingerprint, addedMembership),
                Is.False);
        });

        first.RunTimeTicks = TimeSpan.FromMinutes(31).Ticks;
        Assert.That(
            HlsManager.IsScheduleSnapshotCurrent(fingerprint, initialItems),
            Is.False,
            "Media-source/runtime changes must revoke the frozen video/subtitle schedule together.");
    }

    [Test]
    public void Constructor_DeletesOnlyCanonicalStaleGenerationDirectories()
    {
        var root = CreateTempRoot();
        var staleGeneration = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var unrelatedDirectory = Path.Combine(root, "keep-me");
        Directory.CreateDirectory(staleGeneration);
        Directory.CreateDirectory(unrelatedDirectory);
        File.WriteAllText(Path.Combine(staleGeneration, "segment.ts"), "stale");
        File.WriteAllText(Path.Combine(unrelatedDirectory, "data.txt"), "keep");

        try
        {
            using var manager = CreateManager(root, (_, _, _, _) => Task.CompletedTask);

            Assert.Multiple(() =>
            {
                Assert.That(Directory.Exists(staleGeneration), Is.False);
                Assert.That(Directory.Exists(unrelatedDirectory), Is.True);
                Assert.That(File.Exists(Path.Combine(unrelatedDirectory, "data.txt")), Is.True);
            });
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public async Task StartAuthorizedSession_IsSingleFlightForConcurrentCallers()
    {
        var root = CreateTempRoot();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        using var manager = CreateManager(
            root,
            async (_, _, _, cancellationToken) =>
            {
                Interlocked.Increment(ref starts);
                started.TrySetResult();
                await WaitForCancellationAsync(cancellationToken).ConfigureAwait(false);
            });
        var streamId = Guid.NewGuid().ToString("N");

        try
        {
            await Task.WhenAll(
                Enumerable.Range(0, 32)
                    .Select(_ => Task.Run(() => manager.StartAuthorizedSession(streamId, "tvguide_comedy"))))
                .ConfigureAwait(false);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Volatile.Read(ref starts), Is.EqualTo(1));
                Assert.That(Directory.GetDirectories(root), Has.Length.EqualTo(1));
            });

            await manager.StopSessionAsync(streamId).ConfigureAwait(false);
            Assert.That(Directory.GetDirectories(root), Is.Empty);
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public async Task UnknownOrChannelAddressedLookup_DoesNotCreateProducerOrDirectory()
    {
        var root = CreateTempRoot(create: false);
        var starts = 0;
        using var manager = CreateManager(
            root,
            (_, _, _, _) =>
            {
                Interlocked.Increment(ref starts);
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(manager.TryAcquireSession(Guid.NewGuid().ToString("N"), out _), Is.False);
            Assert.That(manager.TryAcquireSession("tvguide_comedy", out _), Is.False);
            Assert.That(Directory.Exists(root), Is.False);
            Assert.That(Volatile.Read(ref starts), Is.Zero);
        });

        await manager.StopSessionAsync("tvguide_comedy").ConfigureAwait(false);
        DeleteDirectoryIfPresent(root);
    }

    [Test]
    public async Task SeparateCapabilitiesForOneChannel_UseGenerationSafeDirectories()
    {
        var root = CreateTempRoot();
        using var manager = CreateManager(
            root,
            (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken));
        var firstId = Guid.NewGuid().ToString("N");
        var secondId = Guid.NewGuid().ToString("N");

        try
        {
            manager.StartAuthorizedSession(firstId, "tvguide_comedy");
            manager.StartAuthorizedSession(secondId, "tvguide_comedy");
            Assert.That(manager.TryAcquireSession(firstId, out var firstLease), Is.True);
            Assert.That(manager.TryAcquireSession(secondId, out var secondLease), Is.True);
            var firstDirectory = firstLease.Directory;
            var secondDirectory = secondLease.Directory;
            firstLease.Dispose();
            secondLease.Dispose();

            Assert.That(firstDirectory, Is.Not.EqualTo(secondDirectory));
            await manager.StopSessionAsync(firstId).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Directory.Exists(firstDirectory), Is.False);
                Assert.That(Directory.Exists(secondDirectory), Is.True);
                Assert.That(manager.TryAcquireSession(secondId, out var remainingLease), Is.True);
                remainingLease?.Dispose();
            });

            await manager.StopSessionAsync(secondId).ConfigureAwait(false);
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public async Task StopSession_WaitsForAnOpenSegmentBeforeDeletingGeneration()
    {
        var root = CreateTempRoot();
        using var manager = CreateManager(
            root,
            (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken));
        var streamId = Guid.NewGuid().ToString("N");

        try
        {
            manager.StartAuthorizedSession(streamId, "tvguide_comedy");
            Assert.That(manager.TryAcquireSession(streamId, out var lease), Is.True);
            var directory = lease.Directory;
            var segmentPath = Path.Combine(directory, "seg_clean_1.ts");
            File.WriteAllBytes(segmentPath, new byte[] { 1, 2, 3 });
            lease.Dispose();
            Assert.That(manager.TryOpenSegment(streamId, "seg_clean_1.ts", out var stream), Is.True);

            var stopping = manager.StopSessionAsync(streamId);
            await Task.Delay(100).ConfigureAwait(false);
            Assert.That(Directory.Exists(directory), Is.True);

            await stream.DisposeAsync().ConfigureAwait(false);
            await stopping.ConfigureAwait(false);
            Assert.That(Directory.Exists(directory), Is.False);
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public async Task StopSession_ProducerFaultStillWaitsForOpenSegment()
    {
        var root = CreateTempRoot();
        var producerFaulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = CreateManager(
            root,
            async (_, _, _, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    producerFaulted.TrySetResult();
                    throw new InvalidOperationException("Synthetic producer teardown failure.");
                }
            });
        var streamId = Guid.NewGuid().ToString("N");

        try
        {
            manager.StartAuthorizedSession(streamId, "tvguide_comedy");
            Assert.That(manager.TryAcquireSession(streamId, out var lease), Is.True);
            var directory = lease.Directory;
            File.WriteAllBytes(Path.Combine(directory, "seg_clean_1.ts"), new byte[] { 1, 2, 3 });
            lease.Dispose();
            Assert.That(manager.TryOpenSegment(streamId, "seg_clean_1.ts", out var stream), Is.True);

            var stopping = manager.StopSessionAsync(streamId);
            await producerFaulted.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await Task.Delay(100).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(stopping.IsCompleted, Is.False);
                Assert.That(Directory.Exists(directory), Is.True);
            });

            await stream.DisposeAsync().ConfigureAwait(false);
            await stopping.ConfigureAwait(false);
            Assert.That(Directory.Exists(directory), Is.False);
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public async Task ProducerLimitRejectsNewSessionsAndRecoversAfterClose()
    {
        var root = CreateTempRoot();
        using var manager = CreateManager(
            root,
            (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken),
            maximumActiveSessions: 1);
        var firstId = Guid.NewGuid().ToString("N");
        var secondId = Guid.NewGuid().ToString("N");

        try
        {
            manager.StartAuthorizedSession(firstId, "tvguide_comedy");
            Assert.That(
                () => manager.StartAuthorizedSession(secondId, "tvguide_drama"),
                Throws.InvalidOperationException);
            Assert.That(manager.TryAcquireSession(secondId, out _), Is.False);

            await manager.StopSessionAsync(firstId).ConfigureAwait(false);
            Assert.That(() => manager.StartAuthorizedSession(secondId, "tvguide_drama"), Throws.Nothing);
            await manager.StopSessionAsync(secondId).ConfigureAwait(false);
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public async Task LiveStreamOpen_MintsOpaqueUrlsAndCloseRevokesCapability()
    {
        var root = CreateTempRoot();
        using var manager = CreateManager(
            root,
            (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken));
        var subtitle = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Index = 2,
            Codec = "vtt",
            IsExternal = false,
            SupportsExternalStream = false,
        };
        var audio = new MediaStream
        {
            Type = MediaStreamType.Audio,
            Index = 1,
            Codec = "aac",
            IsDefault = true,
        };
        var mediaSource = new MediaSourceInfo
        {
            Id = "stable-media-source-id",
            Path = "https://jellyfin.test/api/tvguide/hls/unopened/stream.m3u8",
            MediaStreams = new[] { audio, subtitle },
            DefaultAudioStreamIndex = 1,
        };
        using var liveStream = new TvGuideHlsLiveStream(
            "tvguide_comedy",
            mediaSource,
            TvGuidePlaybackMode.DirectWithCaptions,
            manager,
            NullLogger<TvGuideHlsLiveStream>.Instance);

        try
        {
            await liveStream.Open(CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(HlsManager.IsOpaqueStreamId(liveStream.UniqueId), Is.True);
                Assert.That(mediaSource.Id, Is.EqualTo("stable-media-source-id"));
                Assert.That(mediaSource.LiveStreamId, Is.EqualTo(liveStream.UniqueId));
                Assert.That(mediaSource.Path, Does.Contain($"/hls/{liveStream.UniqueId}/stream.m3u8"));
                Assert.That(mediaSource.Path, Does.Not.Contain("tvguide_comedy"));
                Assert.That(mediaSource.IsRemote, Is.True);
                Assert.That(audio.Index, Is.EqualTo(-1));
                Assert.That(mediaSource.DefaultAudioStreamIndex, Is.EqualTo(-1));
                Assert.That(subtitle.DeliveryUrl, Is.Null);
                Assert.That(subtitle.Path, Is.Null);
                Assert.That(subtitle.IsExternal, Is.False);
                Assert.That(manager.TryAcquireSession(liveStream.UniqueId, out var lease), Is.True);
                Assert.That(lease?.CaptionTrack?.Index, Is.EqualTo(2));
                lease?.Dispose();
            });

            await liveStream.Close().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(liveStream.EnableStreamSharing, Is.False);
                Assert.That(manager.TryAcquireSession(liveStream.UniqueId, out _), Is.False);
                Assert.That(Directory.GetDirectories(root), Is.Empty);
            });
        }
        finally
        {
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public async Task StreamReuse_SkipsRevokedGenerationWithoutCollidingWithReplacement()
    {
        var root = CreateTempRoot();
        using var manager = CreateManager(
            root,
            (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken));
        using var revoked = new TvGuideHlsLiveStream(
            "tvguide_comedy",
            new MediaSourceInfo { Id = "tvguide_comedy" },
            manager,
            NullLogger<TvGuideHlsLiveStream>.Instance);
        using var active = new TvGuideHlsLiveStream(
            "tvguide_comedy",
            new MediaSourceInfo { Id = "tvguide_comedy" },
            manager,
            NullLogger<TvGuideHlsLiveStream>.Instance);

        try
        {
            await active.Open(CancellationToken.None).ConfigureAwait(false);

            var selected = TvGuideService.FindReusableLiveStream(
                "tvguide_comedy",
                new ILiveStream[] { revoked, active },
                manager,
                "https://jellyfin.test");

            Assert.Multiple(() =>
            {
                Assert.That(selected, Is.SameAs(active));
                Assert.That(revoked.EnableStreamSharing, Is.False);
                Assert.That(active.EnableStreamSharing, Is.True);
                Assert.That(active.MediaSource.Id, Is.EqualTo("tvguide_comedy"));
                Assert.That(revoked.MediaSource.Id, Is.EqualTo("tvguide_comedy"));
                Assert.That(active.MediaSource.LiveStreamId, Is.EqualTo(active.UniqueId));
                Assert.That(revoked.MediaSource.LiveStreamId, Is.EqualTo(revoked.UniqueId));
                Assert.That(
                    active.MediaSource.LiveStreamId,
                    Is.Not.EqualTo(revoked.MediaSource.LiveStreamId));
            });

            await active.Close().ConfigureAwait(false);
            Assert.That(
                TvGuideService.FindReusableLiveStream(
                    "tvguide_comedy",
                    new ILiveStream[] { active },
                    manager,
                    "https://jellyfin.test"),
                Is.Null);
        }
        finally
        {
            await manager.StopSessionAsync(active.UniqueId).ConfigureAwait(false);
            DeleteDirectoryIfPresent(root);
        }
    }

    [Test]
    public async Task StreamReuse_RequiresTheSameResolvedPublicApiBase()
    {
        var root = CreateTempRoot();
        using var manager = CreateManager(
            root,
            (_, _, _, cancellationToken) => WaitForCancellationAsync(cancellationToken));
        using var lanOrigin = new TvGuideHlsLiveStream(
            "tvguide_comedy",
            new MediaSourceInfo(),
            manager,
            NullLogger<TvGuideHlsLiveStream>.Instance);
        using var publicOrigin = new TvGuideHlsLiveStream(
            "tvguide_comedy",
            new MediaSourceInfo(),
            manager,
            NullLogger<TvGuideHlsLiveStream>.Instance);

        try
        {
            await lanOrigin.Open(CancellationToken.None).ConfigureAwait(false);
            await publicOrigin.Open(CancellationToken.None).ConfigureAwait(false);
            lanOrigin.MediaSource.Path = $"http://192.0.2.10:8096/api/tvguide/hls/{lanOrigin.UniqueId}/stream.m3u8";
            publicOrigin.MediaSource.Path = $"https://tv.example/jellyfin/api/tvguide/hls/{publicOrigin.UniqueId}/stream.m3u8";

            var selected = TvGuideService.FindReusableLiveStream(
                "tvguide_comedy",
                new ILiveStream[] { lanOrigin, publicOrigin },
                manager,
                "https://tv.example/jellyfin/");

            Assert.Multiple(() =>
            {
                Assert.That(selected, Is.SameAs(publicOrigin));
                Assert.That(lanOrigin.EnableStreamSharing, Is.True);
                Assert.That(publicOrigin.EnableStreamSharing, Is.True);
            });
        }
        finally
        {
            await lanOrigin.Close().ConfigureAwait(false);
            await publicOrigin.Close().ConfigureAwait(false);
            DeleteDirectoryIfPresent(root);
        }
    }

    private static HlsManager CreateManager(
        string root,
        Func<string, string, HlsManager.HlsSession, CancellationToken, Task> producer,
        int maximumActiveSessions = HlsManager.MaximumActiveSessions)
        => new(
            producer,
            root,
            NullLogger<HlsManager>.Instance,
            maximumActiveSessions);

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

    private static string CreateTempRoot(bool create = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "tvguide-hls-manager-test-" + Guid.NewGuid().ToString("N"));
        if (create)
        {
            Directory.CreateDirectory(root);
        }

        return root;
    }

    private static void DeleteDirectoryIfPresent(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
