#nullable enable

using System;
using System.IO;
using System.Text;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public sealed class TvGuideHlsPlaylistTimelineTest
{
    [Test]
    public void TryReadPlaylist_CarriesRolledOutDiscontinuityIntoServedManifest()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tvguide-hls-timeline-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var playlistPath = Path.Combine(root, "video_clean.m3u8");
        try
        {
            var timeline = new TvGuideHlsPlaylistTimeline();
            WritePlaylist(
                root,
                playlistPath,
                "#EXT-X-MEDIA-SEQUENCE:100\n"
                    + "#EXT-X-INDEPENDENT-SEGMENTS\n"
                    + "#EXT-X-DISCONTINUITY\n"
                    + "#EXTINF:1.001,\n"
                    + "./seg_clean_100.ts\n",
                100);

            Assert.That(timeline.TryReadPlaylist(playlistPath, out var firstBytes), Is.True);
            var first = Encoding.UTF8.GetString(firstBytes);
            Assert.Multiple(() =>
            {
                Assert.That(first, Does.Contain("#EXT-X-DISCONTINUITY-SEQUENCE:0"));
                Assert.That(first.Split('\n'), Does.Contain("#EXT-X-DISCONTINUITY"));
            });

            WritePlaylist(
                root,
                playlistPath,
                "#EXT-X-MEDIA-SEQUENCE:101\n"
                    + "#EXT-X-INDEPENDENT-SEGMENTS\n"
                    + "#EXTINF:1.001,\n"
                    + "./seg_clean_101.ts\n"
                    + "#EXTINF:1.001,\n"
                    + "./seg_clean_102.ts\n",
                101,
                102);

            Assert.That(timeline.TryReadPlaylist(playlistPath, out var currentBytes), Is.True);
            var current = Encoding.UTF8.GetString(currentBytes);
            Assert.Multiple(() =>
            {
                Assert.That(current, Does.Contain("#EXT-X-MEDIA-SEQUENCE:101"));
                Assert.That(current, Does.Contain("#EXT-X-DISCONTINUITY-SEQUENCE:1"));
                Assert.That(current, Does.Contain("#EXT-X-INDEPENDENT-SEGMENTS"));
                Assert.That(current.Split('\n'), Does.Not.Contain("#EXT-X-DISCONTINUITY"));
            });

            Assert.That(timeline.TryReadSnapshot(playlistPath, out var snapshot), Is.True);
            Assert.That(snapshot.DiscontinuitySequence, Is.EqualTo(1));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Observe_HonorsProducerSequenceThatPredatesObservedWindow()
    {
        var timeline = new TvGuideHlsPlaylistTimeline();
        var snapshot = new TvGuideHlsPlaylistSnapshot(
            TargetDuration: 1,
            MediaSequence: 500,
            DiscontinuitySequence: 7,
            Entries: new[]
            {
                new TvGuideHlsPlaylistEntry(
                    Sequence: 500,
                    DurationSeconds: 1.0,
                    SegmentName: "seg_clean_500.ts",
                    DiscontinuityBefore: false,
                    ProgramDateTime: null),
            });

        var observed = timeline.Observe(snapshot);

        Assert.That(observed.DiscontinuitySequence, Is.EqualTo(7));
    }

    private static void WritePlaylist(
        string root,
        string playlistPath,
        string body,
        params long[] sequences)
    {
        foreach (var sequence in sequences)
        {
            File.WriteAllBytes(Path.Combine(root, $"seg_clean_{sequence}.ts"), new byte[] { 0x47 });
        }

        File.WriteAllText(
            playlistPath,
            "#EXTM3U\n"
                + "#EXT-X-VERSION:6\n"
                + "#EXT-X-TARGETDURATION:1\n"
                + body);
    }
}
