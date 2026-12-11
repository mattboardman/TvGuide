#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public sealed class TvGuideSubtitleSegmenterTest
{
    [Test]
    public async Task Synchronize_MirrorsVideoWindowAndPublishesImmutableCueSegments()
    {
        var root = CreateTempDirectory();
        var probeCount = 0;
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) =>
            {
                Interlocked.Increment(ref probeCount);
                return Task.FromResult<long?>(1920);
            },
            NullLogger.Instance,
            CancellationToken.None);
        try
        {
            var document = TvGuideSubtitleVtt.ParseAndClipDocument(
                "WEBVTT\n\ncue-1\n00:00:00.500 --> 00:00:01.500 line:90%\nHello\n",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(10));
            segmenter.BeginEpoch(CreateEpoch(document));
            WriteVideoWindowWithProgramDateTime(
                root,
                100,
                4,
                new DateTimeOffset(2026, 8, 18, 4, 30, 0, TimeSpan.Zero),
                (100, 1.001, true),
                (101, 1.001, false));

            var synchronized = await Task.WhenAll(
                Enumerable.Range(0, 16)
                    .Select(_ => segmenter.SynchronizeAsync(CancellationToken.None)))
                .ConfigureAwait(false);
            Assert.That(synchronized, Is.All.True);
            Assert.That(segmenter.TryGetPlaylistPath(out var playlistPath), Is.True);
            Assert.That(segmenter.TryGetSegmentPath(100, out var firstPath), Is.True);
            Assert.That(segmenter.TryGetSegmentPath(101, out var secondPath), Is.True);
            var playlist = await File.ReadAllTextAsync(playlistPath).ConfigureAwait(false);
            var first = await File.ReadAllTextAsync(firstPath).ConfigureAwait(false);
            var second = await File.ReadAllTextAsync(secondPath).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(playlist, Does.Contain("#EXT-X-MEDIA-SEQUENCE:100"));
                Assert.That(playlist, Does.Contain("#EXT-X-DISCONTINUITY-SEQUENCE:4"));
                Assert.That(playlist, Does.Contain("#EXT-X-DISCONTINUITY"));
                Assert.That(playlist, Does.Contain("#EXT-X-PROGRAM-DATE-TIME:2026-08-18T04:30:00.0000000+00:00"));
                Assert.That(playlist, Does.Contain("#EXT-X-PROGRAM-DATE-TIME:2026-08-18T04:30:01.0010000+00:00"));
                Assert.That(playlist, Does.Contain("#EXTINF:1.001000,"));
                Assert.That(playlist, Does.Contain("segment_100.vtt").And.Contain("segment_101.vtt"));
                Assert.That(first, Does.Contain("00:00:00.500 --> 00:00:01.500"));
                Assert.That(second, Does.Contain("00:00:00.500 --> 00:00:01.500"));
                Assert.That(first, Does.Contain("MPEGTS:1920"));
                Assert.That(second, Does.Contain("MPEGTS:1920"));
                Assert.That(Volatile.Read(ref probeCount), Is.EqualTo(1));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task LateNormalization_LeavesCommittedGapAndStartsOnLaterSegments()
    {
        var root = CreateTempDirectory();
        var preparation = new TaskCompletionSource<TvGuideWebVttDocument>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) => Task.FromResult<long?>(90),
            NullLogger.Instance,
            CancellationToken.None);
        try
        {
            segmenter.BeginEpoch(new TvGuideCaptionEpoch(
                Guid.NewGuid(),
                0,
                TimeSpan.FromSeconds(10),
                2,
                "vtt",
                preparation.Task));
            WriteVideoWindow(root, 200, 0, (200, 1.0, false));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(segmenter.TryGetSegmentPath(200, out var firstPath), Is.True);
            var committedGap = await File.ReadAllBytesAsync(firstPath).ConfigureAwait(false);

            preparation.TrySetResult(TvGuideSubtitleVtt.ParseAndClipDocument(
                "WEBVTT\n\n00:00:00.500 --> 00:00:02.500\nLate cue\n",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(10)));
            WriteVideoWindow(
                root,
                200,
                0,
                (200, 1.0, false),
                (201, 1.0, false));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(segmenter.TryGetSegmentPath(201, out var secondPath), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(
                    Encoding.UTF8.GetString(committedGap),
                    Is.EqualTo("WEBVTT\nX-TIMESTAMP-MAP=LOCAL:00:00:00.000,MPEGTS:90\n\n"));
                Assert.That(File.ReadAllBytes(firstPath), Is.EqualTo(committedGap));
                Assert.That(File.ReadAllText(secondPath), Does.Contain("Late cue").And.Contain("MPEGTS:90"));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task EpochWithoutSource_PublishesTimestampMappedGaps()
    {
        var root = CreateTempDirectory();
        var probeCount = 0;
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) =>
            {
                Interlocked.Increment(ref probeCount);
                return Task.FromResult<long?>(4500);
            },
            NullLogger.Instance,
            CancellationToken.None);
        try
        {
            segmenter.BeginEpoch(TvGuideCaptionEpoch.WithoutSource(
                Guid.NewGuid(),
                0,
                TimeSpan.FromSeconds(10)));
            WriteVideoWindow(root, 250, 0, (250, 1.0, false));

            Assert.That(await segmenter.SynchronizeAsync(CancellationToken.None), Is.True);
            Assert.That(segmenter.TryGetSegmentPath(250, out var segmentPath), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(
                    File.ReadAllText(segmentPath),
                    Is.EqualTo("WEBVTT\nX-TIMESTAMP-MAP=LOCAL:00:00:00.000,MPEGTS:4500\n\n"));
                Assert.That(Volatile.Read(ref probeCount), Is.EqualTo(1));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ProgramBoundary_ResetsLocalClockAndUsesNewTimestampEpoch()
    {
        var root = CreateTempDirectory();
        var nextPts = 100L;
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) => Task.FromResult<long?>(Interlocked.Add(ref nextPts, 100)),
            NullLogger.Instance,
            CancellationToken.None);
        try
        {
            var caption = TvGuideSubtitleVtt.ParseAndClipDocument(
                "WEBVTT\n\n00:00:00.100 --> 00:00:00.900\nBoundary cue\n",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(10));
            segmenter.BeginEpoch(CreateEpoch(caption));
            WriteVideoWindow(root, 300, 0, (300, 1.0, true));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);

            segmenter.BeginEpoch(CreateEpoch(caption));
            WriteVideoWindow(root, 300, 0, (300, 1.0, true), (301, 1.0, true));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(segmenter.TryGetSegmentPath(300, out var firstPath), Is.True);
            Assert.That(segmenter.TryGetSegmentPath(301, out var secondPath), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(firstPath), Does.Contain("MPEGTS:200"));
                Assert.That(File.ReadAllText(secondPath), Does.Contain("MPEGTS:300"));
                Assert.That(File.ReadAllText(secondPath), Does.Contain("00:00:00.100 --> 00:00:00.900"));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ProgramBoundary_AssignsLatePriorSegmentBeforeSwitchingAtDiscontinuity()
    {
        var root = CreateTempDirectory();
        var nextPts = 0L;
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) => Task.FromResult<long?>(Interlocked.Add(ref nextPts, 100)),
            NullLogger.Instance,
            CancellationToken.None);
        try
        {
            var firstProgram = TvGuideSubtitleVtt.ParseAndClipDocument(
                "WEBVTT\n\n00:00:01.100 --> 00:00:01.900\nFirst program\n",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(10));
            var secondProgram = TvGuideSubtitleVtt.ParseAndClipDocument(
                "WEBVTT\n\n00:00:00.100 --> 00:00:00.900\nSecond program\n",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(10));
            segmenter.BeginEpoch(CreateEpoch(firstProgram));
            WriteVideoWindow(root, 500, 0, (500, 1.0, true));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);

            segmenter.BeginEpoch(CreateEpoch(secondProgram));
            WriteVideoWindow(
                root,
                500,
                0,
                (500, 1.0, true),
                (501, 1.0, false),
                (502, 1.0, true));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(segmenter.TryGetSegmentPath(501, out var latePriorPath), Is.True);
            Assert.That(segmenter.TryGetSegmentPath(502, out var nextProgramPath), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(
                    File.ReadAllText(latePriorPath),
                    Does.Contain("First program").And.Contain("MPEGTS:100"));
                Assert.That(
                    File.ReadAllText(nextProgramPath),
                    Does.Contain("Second program").And.Contain("MPEGTS:200"));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task FirstWindowAfterKnownSequenceOrigin_PublishesGapsWhenHistoryWasLost()
    {
        var root = CreateTempDirectory();
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) => Task.FromResult<long?>(90),
            NullLogger.Instance,
            CancellationToken.None,
            expectedFirstSequence: 600);
        try
        {
            var caption = TvGuideSubtitleVtt.ParseAndClipDocument(
                "WEBVTT\n\n00:00:00.100 --> 00:00:00.900\nShould not be guessed\n",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(10));
            segmenter.BeginEpoch(CreateEpoch(caption));
            WriteVideoWindow(root, 602, 0, (602, 1.0, false));

            Assert.That(await segmenter.SynchronizeAsync(CancellationToken.None), Is.True);
            Assert.That(segmenter.TryGetSegmentPath(602, out var segmentPath), Is.True);
            Assert.That(File.ReadAllText(segmentPath), Is.EqualTo("WEBVTT\n\n"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task TimestampProbeFailure_PublishesGapWithoutStoppingPlaylist()
    {
        var root = CreateTempDirectory();
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) => Task.FromResult<long?>(null),
            NullLogger.Instance,
            CancellationToken.None);
        try
        {
            var caption = TvGuideSubtitleVtt.ParseAndClipDocument(
                "WEBVTT\n\n00:00:00.100 --> 00:00:00.900\nUnavailable clock\n",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(10));
            segmenter.BeginEpoch(CreateEpoch(caption));
            WriteVideoWindow(root, 400, 0, (400, 1.0, false));

            Assert.That(await segmenter.SynchronizeAsync(CancellationToken.None), Is.True);
            Assert.That(segmenter.TryGetPlaylistPath(out var playlistPath), Is.True);
            Assert.That(segmenter.TryGetSegmentPath(400, out var segmentPath), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(playlistPath), Does.Contain("segment_400.vtt"));
                Assert.That(File.ReadAllText(segmentPath), Is.EqualTo("WEBVTT\n\n"));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Synchronize_MirrorsCurrentVideoWindowAndDropsExpiredHistory()
    {
        var root = CreateTempDirectory();
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) => Task.FromResult<long?>(90),
            NullLogger.Instance,
            CancellationToken.None);
        try
        {
            segmenter.BeginEpoch(CreateEpoch(TvGuideWebVttDocument.Empty));
            WriteVideoWindow(root, 10, 0, (10, 1.0, false), (11, 1.0, false));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);
            WriteVideoWindow(root, 11, 0, (11, 1.0, false), (12, 1.0, false), (13, 1.0, false));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);
            WriteVideoWindow(root, 14, 0, (14, 1.0, false), (15, 1.0, false));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(segmenter.TryGetPlaylistPath(out var playlistPath), Is.True);
            var currentPlaylist = File.ReadAllText(playlistPath);
            Assert.Multiple(() =>
            {
                Assert.That(currentPlaylist, Does.Contain("#EXT-X-MEDIA-SEQUENCE:14"));
                Assert.That(
                    currentPlaylist,
                    Does.Contain("segment_14.vtt").And.Contain("segment_15.vtt"));
                Assert.That(currentPlaylist, Does.Not.Contain("segment_13.vtt"));
                Assert.That(currentPlaylist, Does.Not.Contain("segment_10.vtt"));
                Assert.That(segmenter.TryGetSegmentPath(10, out _), Is.False);
                Assert.That(segmenter.TryGetSegmentPath(14, out _), Is.True);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Synchronize_AdvancesDiscontinuitySequenceWhenBoundaryRollsOut()
    {
        var root = CreateTempDirectory();
        using var segmenter = new TvGuideSubtitleSegmenter(
            root,
            (_, _) => Task.FromResult<long?>(90),
            NullLogger.Instance,
            CancellationToken.None);
        try
        {
            segmenter.BeginEpoch(CreateEpoch(TvGuideWebVttDocument.Empty));
            WriteVideoWindow(root, 100, 0, (100, 1.0, true));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);

            WriteVideoWindow(
                root,
                101,
                0,
                (101, 1.0, false),
                (102, 1.0, false));
            await segmenter.SynchronizeAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(segmenter.TryGetPlaylistPath(out var playlistPath), Is.True);
            var playlist = File.ReadAllText(playlistPath);
            var lines = playlist.Split('\n');
            Assert.Multiple(() =>
            {
                Assert.That(playlist, Does.Contain("#EXT-X-MEDIA-SEQUENCE:101"));
                Assert.That(playlist, Does.Contain("#EXT-X-DISCONTINUITY-SEQUENCE:1"));
                Assert.That(
                    playlist,
                    Does.Contain("segment_101.vtt").And.Contain("segment_102.vtt"));
                Assert.That(playlist, Does.Not.Contain("segment_100.vtt"));
                Assert.That(lines, Does.Not.Contain("#EXT-X-DISCONTINUITY"));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static TvGuideCaptionEpoch CreateEpoch(TvGuideWebVttDocument document)
        => new(
            Guid.NewGuid(),
            0,
            TimeSpan.FromSeconds(10),
            2,
            "vtt",
            Task.FromResult(document));

    private static void WriteVideoWindow(
        string root,
        long mediaSequence,
        long discontinuitySequence,
        params (long Sequence, double Duration, bool Discontinuity)[] entries)
        => WriteVideoWindow(
            root,
            mediaSequence,
            discontinuitySequence,
            programDateTime: null,
            entries);

    private static void WriteVideoWindowWithProgramDateTime(
        string root,
        long mediaSequence,
        long discontinuitySequence,
        DateTimeOffset programDateTime,
        params (long Sequence, double Duration, bool Discontinuity)[] entries)
        => WriteVideoWindow(
            root,
            mediaSequence,
            discontinuitySequence,
            programDateTime,
            entries);

    private static void WriteVideoWindow(
        string root,
        long mediaSequence,
        long discontinuitySequence,
        DateTimeOffset? programDateTime,
        (long Sequence, double Duration, bool Discontinuity)[] entries)
    {
        var builder = new StringBuilder()
            .AppendLine("#EXTM3U")
            .AppendLine("#EXT-X-VERSION:3")
            .AppendLine("#EXT-X-TARGETDURATION:1")
            .Append("#EXT-X-MEDIA-SEQUENCE:")
            .AppendLine(mediaSequence.ToString(CultureInfo.InvariantCulture))
            .Append("#EXT-X-DISCONTINUITY-SEQUENCE:")
            .AppendLine(discontinuitySequence.ToString(CultureInfo.InvariantCulture));
        foreach (var entry in entries)
        {
            var segmentName = $"seg_clean_{entry.Sequence.ToString(CultureInfo.InvariantCulture)}.ts";
            File.WriteAllBytes(Path.Combine(root, segmentName), new byte[] { 0x47 });
            if (entry.Discontinuity)
            {
                builder.AppendLine("#EXT-X-DISCONTINUITY");
            }

            if (programDateTime is DateTimeOffset currentProgramDateTime)
            {
                builder.Append("#EXT-X-PROGRAM-DATE-TIME:")
                    .AppendLine(currentProgramDateTime.ToString("O", CultureInfo.InvariantCulture));
                programDateTime = currentProgramDateTime.AddTicks(
                    checked((long)Math.Round(
                        entry.Duration * TimeSpan.TicksPerSecond,
                        MidpointRounding.AwayFromZero)));
            }

            builder.Append("#EXTINF:")
                .Append(entry.Duration.ToString("0.000", CultureInfo.InvariantCulture))
                .AppendLine(",")
                .Append("./")
                .AppendLine(segmentName);
        }

        File.WriteAllText(Path.Combine(root, "video_clean.m3u8"), builder.ToString());
    }

    private static string CreateTempDirectory()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tvguide-subtitle-segmenter-test-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(root);
        return root;
    }
}
