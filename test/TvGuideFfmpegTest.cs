using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public class TvGuideFfmpegTest
{
    [Test]
    public void ResolveMediaSource_UsesTheItemsConcreteMediaVersion()
    {
        var mediaSource = new MediaSourceInfo
        {
            Id = "alternate-version",
            Path = "https://media.example.test/movie.mkv",
            Protocol = MediaProtocol.Http,
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            },
        };

        var resolved = TvGuideFfmpeg.ResolveMediaSource(new TestMovie(mediaSource));

        Assert.That(resolved, Is.SameAs(mediaSource));
    }

    [Test]
    public void ResolveRuntimeTicks_UsesTheConcreteMediaVersion()
    {
        var mediaSource = new MediaSourceInfo
        {
            Id = "alternate-version",
            Path = "/media/alternate.mkv",
            RunTimeTicks = TimeSpan.FromMinutes(42).Ticks,
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            },
        };
        var item = new TestMovie(mediaSource)
        {
            RunTimeTicks = TimeSpan.FromMinutes(90).Ticks,
        };

        Assert.That(TvGuideFfmpeg.ResolveRuntimeTicks(item), Is.EqualTo(mediaSource.RunTimeTicks));
    }

    [Test]
    public void ResolveMediaSource_CachesUntilTheItemMetadataChanges()
    {
        var mediaSource = new MediaSourceInfo
        {
            Id = "source",
            Path = "/media/source.mkv",
            MediaStreams = new[] { new MediaStream { Type = MediaStreamType.Video, Index = 0 } },
        };
        var item = new CountingMediaSourceMovie(mediaSource)
        {
            DateModified = new DateTime(2026, 8, 17, 19, 0, 0, DateTimeKind.Utc),
            RunTimeTicks = TimeSpan.FromMinutes(42).Ticks,
        };

        Assert.That(TvGuideFfmpeg.ResolveMediaSource(item), Is.SameAs(mediaSource));
        Assert.That(TvGuideFfmpeg.ResolveMediaSource(item), Is.SameAs(mediaSource));
        Assert.That(item.MediaSourceCalls, Is.EqualTo(1));

        item.DateModified = item.DateModified.AddMinutes(1);

        Assert.That(TvGuideFfmpeg.ResolveMediaSource(item), Is.SameAs(mediaSource));
        Assert.That(item.MediaSourceCalls, Is.EqualTo(2));
    }

    [Test]
    public void AddNormalizedOutputEncoding_UsesConfiguredHardwareEncoderDimensionsAndSilentAudioFallback()
    {
        var mediaSource = new MediaSourceInfo
        {
            Id = "source",
            Path = "/media/video.mkv",
            MediaStreams = new[]
            {
                new MediaStream
                {
                    Type = MediaStreamType.Video,
                    Index = 0,
                    AverageFrameRate = 23.976f,
                },
            },
        };
        var startUtc = DateTime.UtcNow;
        var slot = new ScheduleSlot(
            new TestMovie(mediaSource),
            startUtc,
            startUtc.AddMinutes(10));
        var configuration = new TvGuideConfiguration
        {
            OutputWidth = 1280,
            OutputHeight = 720,
            VideoEncoder = "h264_nvenc",
        };
        var arguments = new List<string>();

        TvGuideFfmpeg.AddNormalizedOutputEncoding(arguments, new[] { slot }, configuration);

        var graph = arguments[arguments.IndexOf("-filter_complex") + 1];
        Assert.Multiple(() =>
        {
            Assert.That(graph, Does.Contain("scale=1280:720").And.Contain("pad=1280:720"));
            Assert.That(graph, Does.Contain("anullsrc=r=48000:cl=stereo,atrim=duration=600"));
            Assert.That(graph, Does.Contain("sidedata=mode=delete:type=A53_CC"));
            Assert.That(arguments, Does.Contain("h264_nvenc"));
            Assert.That(arguments, Does.Not.Contain("ultrafast"));
            Assert.That(arguments[arguments.IndexOf("-g") + 1], Is.EqualTo("24"));
            Assert.That(arguments[arguments.IndexOf("-forced-idr") + 1], Is.EqualTo("1"));
            Assert.That(
                arguments[arguments.IndexOf("-force_key_frames") + 1],
                Is.EqualTo("expr:gte(t,n_forced*1)"));
        });
    }

    [Test]
    public void AddNormalizedOutputEncoding_ScalesGopToSegmentDuration()
    {
        var arguments = new List<string>();

        TvGuideFfmpeg.AddNormalizedOutputEncoding(
            arguments,
            Array.Empty<ScheduleSlot>(),
            new TvGuideConfiguration(),
            keyFrameIntervalSeconds: 2);

        Assert.Multiple(() =>
        {
            Assert.That(arguments[arguments.IndexOf("-g") + 1], Is.EqualTo("60"));
            Assert.That(arguments, Does.Not.Contain("-forced-idr"));
            Assert.That(
                arguments[arguments.IndexOf("-force_key_frames") + 1],
                Is.EqualTo("expr:gte(t,n_forced*2)"));
        });
    }

    [Test]
    public void AddNormalizedConcatInputs_UsesCompensatedStartupBurstAndTrimsEverySlot()
    {
        var firstSource = new MediaSourceInfo
        {
            Id = "first-version",
            Path = "https://media.example.test/first.mkv",
            Protocol = MediaProtocol.Http,
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            },
        };
        var secondSource = new MediaSourceInfo
        {
            Id = "second-version",
            Path = "/media/second.mkv",
            Protocol = MediaProtocol.File,
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = 0 },
            },
        };
        firstSource.RequiredHttpHeaders["User-Agent"] = "TvGuide test agent";
        firstSource.RequiredHttpHeaders["Referer"] = "https://media.example.test/library";
        var startUtc = new DateTime(2026, 8, 17, 12, 0, 0, DateTimeKind.Utc);
        var slots = new[]
        {
            new ScheduleSlot(new TestMovie(firstSource), startUtc, startUtc.AddMinutes(10)),
            new ScheduleSlot(new TestMovie(secondSource), startUtc.AddMinutes(10), startUtc.AddMinutes(15)),
        };
        var arguments = new List<string>();
        var startupTiming = TvGuideFfmpeg.GetStartupTiming(liveSeekSeconds: 120);

        TvGuideFfmpeg.AddNormalizedConcatInputs(
            arguments,
            slots,
            startupTiming.InputSeekSeconds,
            startupTiming.ReadrateInitialBurstSeconds,
            DispatchProxy.Create<IMediaEncoder, MediaEncoderProxy>(),
            new TvGuideConfiguration());

        Assert.That(
            arguments,
            Is.EqualTo(new[]
            {
                "-analyzeduration", "100000", "-probesize", "1000000",
                "-readrate_initial_burst", "2.000", "-re", "-ss", "118.000", "-t", "482.000",
                "-user_agent", "TvGuide test agent",
                "-referer", "https://media.example.test/library",
                "-i", firstSource.Path,
                "-analyzeduration", "100000", "-probesize", "1000000",
                "-readrate_initial_burst", "0.000", "-re", "-t", "300.000", "-i", secondSource.Path,
            }));
    }

    [TestCase(120, 118, 2)]
    [TestCase(2.5, 0.5, 2)]
    [TestCase(2, 0, 2)]
    [TestCase(1.25, 0, 1.25)]
    [TestCase(120.1236, 118.124, 2)]
    [TestCase(0, 0, 0)]
    [TestCase(-1, 0, 0)]
    public void GetStartupTiming_CompensatesBurstWithAvailableHistory(
        double liveSeekSeconds,
        double expectedInputSeekSeconds,
        double expectedReadBurstSeconds)
    {
        var timing = TvGuideFfmpeg.GetStartupTiming(liveSeekSeconds);

        Assert.Multiple(() =>
        {
            Assert.That(timing.InputSeekSeconds, Is.EqualTo(expectedInputSeekSeconds));
            Assert.That(timing.ReadrateInitialBurstSeconds, Is.EqualTo(expectedReadBurstSeconds));
        });
    }

    [Test]
    public void GetStartupTiming_RejectsNonFiniteSeek()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TvGuideFfmpeg.GetStartupTiming(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => TvGuideFfmpeg.GetStartupTiming(double.PositiveInfinity));
    }

    [Test]
    public void AddNormalizedConcatInputs_UsesCudaDecodeForNvencOutput()
    {
        var source = new MediaSourceInfo
        {
            Path = "/media/video.mkv",
            MediaStreams = new[] { new MediaStream { Type = MediaStreamType.Video } },
        };
        var startUtc = DateTime.UtcNow;
        var arguments = new List<string>();

        TvGuideFfmpeg.AddNormalizedConcatInputs(
            arguments,
            new[] { new ScheduleSlot(new TestMovie(source), startUtc, startUtc.AddMinutes(1)) },
            seekSeconds: 0,
            firstInputReadrateInitialBurstSeconds: 0,
            DispatchProxy.Create<IMediaEncoder, MediaEncoderProxy>(),
            new TvGuideConfiguration { VideoEncoder = "h264_nvenc" });

        Assert.That(arguments, Does.Contain("-hwaccel"));
        Assert.That(arguments[arguments.IndexOf("-hwaccel") + 1], Is.EqualTo("cuda"));
    }

    private class MediaEncoderProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (string.Equals(targetMethod?.Name, nameof(IMediaEncoder.GetInputPathArgument), StringComparison.Ordinal))
            {
                return args?[0] as string ?? string.Empty;
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private sealed class TestMovie : Movie
    {
        private readonly IReadOnlyList<MediaSourceInfo> _mediaSources;

        public TestMovie(params MediaSourceInfo[] mediaSources)
        {
            _mediaSources = mediaSources;
            Id = Guid.NewGuid();
            Path = mediaSources.FirstOrDefault()?.Path;
        }

        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
            => _mediaSources;

        public override IReadOnlyList<MediaStream> GetMediaStreams()
            => _mediaSources.FirstOrDefault()?.MediaStreams ?? Array.Empty<MediaStream>();
    }

    private sealed class CountingMediaSourceMovie : Movie
    {
        private readonly IReadOnlyList<MediaSourceInfo> _mediaSources;

        public CountingMediaSourceMovie(params MediaSourceInfo[] mediaSources)
        {
            _mediaSources = mediaSources;
            Path = mediaSources.FirstOrDefault()?.Path;
        }

        public int MediaSourceCalls { get; private set; }

        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
        {
            MediaSourceCalls++;
            return _mediaSources;
        }
    }
}
