#nullable enable

using System;
using System.Text;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public sealed class TvGuideSubtitleVttTest
{
    [Test]
    public void TypedParser_TrimsProgramWindowAndPreservesCueStructure()
    {
        const string document = "WEBVTT\nX-TIMESTAMP-MAP=LOCAL:00:00:00.000,MPEGTS:900000\n\nSTYLE\n::cue { color: lime; }\n\nREGION\nid:captions\n\ncue-id\n00:00:12.000 --> 00:00:22.000 line:90%\nFirst line\nSecond line\n";

        var parsed = TvGuideSubtitleVtt.ParseAndClipDocument(
            document,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(20));
        var rendered = Encoding.UTF8.GetString(TvGuideSubtitleVtt.RenderSegment(
            parsed,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(3),
            1920));

        Assert.Multiple(() =>
        {
            Assert.That(parsed.Cues, Has.Count.EqualTo(1));
            Assert.That(parsed.Cues[0].Identifier, Is.EqualTo("cue-id"));
            Assert.That(parsed.Cues[0].Start, Is.EqualTo(TimeSpan.FromSeconds(2)));
            Assert.That(parsed.Cues[0].End, Is.EqualTo(TimeSpan.FromSeconds(10)));
            Assert.That(parsed.Cues[0].Settings, Is.EqualTo("line:90%"));
            Assert.That(parsed.Cues[0].Payload, Is.EqualTo(new[] { "First line", "Second line" }));
            Assert.That(rendered, Does.Contain("X-TIMESTAMP-MAP=LOCAL:00:00:00.000,MPEGTS:1920"));
            Assert.That(rendered, Does.Not.Contain("900000"));
            Assert.That(rendered, Does.Contain("STYLE").And.Contain("REGION"));
            Assert.That(rendered, Does.Contain("00:00:02.000 --> 00:00:10.000"));
        });
    }

    [Test]
    public void SegmentRenderer_RepeatsFullCueTimingInEveryOverlappingPeriod()
    {
        var parsed = TvGuideSubtitleVtt.ParseAndClipDocument(
            "WEBVTT\n\n00:00:00.500 --> 00:00:02.500\nAcross segments\n",
            TimeSpan.Zero,
            TimeSpan.FromSeconds(10));

        var first = Encoding.UTF8.GetString(TvGuideSubtitleVtt.RenderSegment(
            parsed,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(1),
            90));
        var second = Encoding.UTF8.GetString(TvGuideSubtitleVtt.RenderSegment(
            parsed,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            90));

        Assert.Multiple(() =>
        {
            Assert.That(first, Does.Contain("00:00:00.500 --> 00:00:02.500"));
            Assert.That(second, Does.Contain("00:00:00.500 --> 00:00:02.500"));
        });
    }

    [Test]
    public void SegmentRenderer_EmitsLegalGapWithoutOverlappingCues()
    {
        var parsed = TvGuideSubtitleVtt.ParseAndClipDocument(
            "WEBVTT\n\n00:00:05.000 --> 00:00:06.000\nLater\n",
            TimeSpan.Zero,
            TimeSpan.FromSeconds(10));

        var segment = Encoding.UTF8.GetString(TvGuideSubtitleVtt.RenderSegment(
            parsed,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(1),
            90));

        Assert.That(segment, Is.EqualTo(
            "WEBVTT\nX-TIMESTAMP-MAP=LOCAL:00:00:00.000,MPEGTS:90\n\n"));
    }

    [Test]
    public void TypedParser_RejectsInvalidControlCharacters()
    {
        Assert.That(
            () => TvGuideSubtitleVtt.ParseAndClipDocument(
                "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nBad\u0001payload\n",
                TimeSpan.Zero,
                TimeSpan.FromSeconds(2)),
            Throws.TypeOf<FormatException>());
    }
}
