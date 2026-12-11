using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public class SubtitleNormalizerTest
{
    [Test]
    public async Task NormalizeToDocument_ClipsAbsoluteOutputFromSeekedEmbeddedExtraction()
    {
        var encoder = new FakeSubtitleEncoder(
            "WEBVTT\n\n00:02:01.000 --> 00:02:03.000\nWrong path\n");
        var extractionCalls = 0;
        using var normalizer = new SubtitleNormalizer(
            encoder,
            NullLogger<SubtitleNormalizer>.Instance,
            (slot, sourceSubtitle, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                extractionCalls++;
                return Task.FromResult(
                    "WEBVTT\n\n"
                    + "00:01:55.000 --> 00:01:57.000\nStale seek-point cue\n\n"
                    + "00:02:01.000 --> 00:02:03.000\nFast path\n");
            });
        var item = new Movie
        {
            Id = Guid.NewGuid(),
            RunTimeTicks = TimeSpan.FromMinutes(3).Ticks,
        };
        var subtitle = CreateSubtitle();

        var document = await normalizer.NormalizeToDocumentAsync(
            CreateSlot(item, 120, 180, subtitle),
            subtitle,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(extractionCalls, Is.EqualTo(1));
            Assert.That(encoder.CallCount, Is.Zero);
            Assert.That(document.Cues, Has.Count.EqualTo(1));
            Assert.That(document.Cues[0].Start, Is.EqualTo(TimeSpan.FromSeconds(1)));
            Assert.That(document.Cues[0].End, Is.EqualTo(TimeSpan.FromSeconds(3)));
            Assert.That(document.Cues[0].Payload, Does.Contain("Fast path"));
        });
    }

    [Test]
    public async Task NormalizeToDocument_RetainsJellyfinEncoderForExternalSubtitles()
    {
        var encoder = new FakeSubtitleEncoder(
            "WEBVTT\n\n00:02:01.000 --> 00:02:03.000\nExternal\n");
        using var normalizer = new SubtitleNormalizer(
            encoder,
            NullLogger<SubtitleNormalizer>.Instance,
            (_, _, _) => throw new InvalidOperationException("The embedded extractor must not handle external subtitles."));
        var item = new Movie
        {
            Id = Guid.NewGuid(),
            RunTimeTicks = TimeSpan.FromMinutes(3).Ticks,
        };
        var subtitle = CreateSubtitle(isExternal: true);

        var document = await normalizer.NormalizeToDocumentAsync(
            CreateSlot(item, 120, 180, subtitle),
            subtitle,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(encoder.CallCount, Is.EqualTo(1));
            Assert.That(document.Cues, Has.Count.EqualTo(1));
            Assert.That(document.Cues[0].Start, Is.EqualTo(TimeSpan.FromSeconds(1)));
            Assert.That(document.Cues[0].Payload, Does.Contain("External"));
        });
    }

    [Test]
    public void CreateEmbeddedSubtitleStartInfo_SeeksBeforeInputAndMapsOnlyTheSelectedStream()
    {
        var subtitleStream = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Index = 5,
            Codec = "subrip",
        };
        var mediaSource = new MediaSourceInfo
        {
            Id = "media-source",
            Path = "https://media.example.test/movie.mkv",
            Protocol = MediaProtocol.Http,
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = 0 },
                new MediaStream { Type = MediaStreamType.Audio, Index = 1 },
                subtitleStream,
            },
        };
        mediaSource.RequiredHttpHeaders["Referer"] = "https://media.example.test/library";
        var subtitle = CreateSubtitle(sourceIndex: 5);
        var item = new TestMovie(mediaSource);

        var startInfo = SubtitleNormalizer.CreateEmbeddedSubtitleStartInfo(
            CreateSlot(item, 118, 180, subtitle),
            subtitle,
            DispatchProxy.Create<IMediaEncoder, MediaEncoderProxy>());

        Assert.Multiple(() =>
        {
            Assert.That(startInfo.FileName, Is.EqualTo("/usr/lib/jellyfin-ffmpeg/ffmpeg"));
            Assert.That(
                startInfo.ArgumentList.ToArray(),
                Is.EqualTo(new[]
                {
                    "-nostdin", "-hide_banner", "-loglevel", "error",
                    "-copyts", "-start_at_zero",
                    "-analyzeduration", "100000", "-probesize", "1000000",
                    "-ss", "118.000",
                    "-referer", "https://media.example.test/library",
                    "-i", mediaSource.Path,
                    "-map", "0:2",
                    "-to", "180.000",
                    "-an", "-vn", "-c:s", "webvtt", "-f", "webvtt", "-",
                }));
            Assert.That(startInfo.ArgumentList.IndexOf("-ss"), Is.LessThan(startInfo.ArgumentList.IndexOf("-i")));
        });
    }

    [Test]
    public async Task NormalizeToDocument_CachesIdenticalBoundedWindows()
    {
        const string source = "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nFirst\n\n00:00:11.000 --> 00:00:13.000\nSecond\n";
        var encoder = new FakeSubtitleEncoder(source);
        using var normalizer = new SubtitleNormalizer(encoder, NullLogger<SubtitleNormalizer>.Instance);
        var item = new Movie
        {
            Id = Guid.NewGuid(),
            RunTimeTicks = TimeSpan.FromSeconds(20).Ticks,
        };
        var subtitle = CreateSubtitle();

        var first = await normalizer.NormalizeToDocumentAsync(
            CreateSlot(item, 0, 10),
            subtitle,
            CancellationToken.None);
        var firstAgain = await normalizer.NormalizeToDocumentAsync(
            CreateSlot(item, 0, 10),
            subtitle,
            CancellationToken.None);
        var second = await normalizer.NormalizeToDocumentAsync(
            CreateSlot(item, 10, 20),
            subtitle,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(encoder.CallCount, Is.EqualTo(2));
            Assert.That(encoder.LastStartTimeTicks, Is.EqualTo(TimeSpan.FromSeconds(10).Ticks));
            Assert.That(encoder.LastEndTimeTicks, Is.EqualTo(TimeSpan.FromSeconds(20).Ticks));
            Assert.That(encoder.LastPreserveOriginalTimestamps, Is.True);
            Assert.That(first.Cues, Has.Count.EqualTo(1));
            Assert.That(firstAgain, Is.EqualTo(first));
            Assert.That(first.Cues[0].Payload, Does.Contain("First"));
            Assert.That(second.Cues, Has.Count.EqualTo(1));
            Assert.That(second.Cues[0].Start, Is.EqualTo(TimeSpan.FromSeconds(1)));
            Assert.That(second.Cues[0].End, Is.EqualTo(TimeSpan.FromSeconds(3)));
            Assert.That(second.Cues[0].Payload, Does.Contain("Second"));
        });
    }

    [Test]
    public async Task NormalizeToDocument_BoundsCacheEntryCount()
    {
        var encoder = new FakeSubtitleEncoder("WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nCaption\n");
        using var normalizer = new SubtitleNormalizer(encoder, NullLogger<SubtitleNormalizer>.Instance);
        var subtitle = CreateSubtitle();

        for (var index = 0; index < 80; index++)
        {
            var item = new Movie
            {
                Id = Guid.NewGuid(),
                RunTimeTicks = TimeSpan.FromSeconds(10).Ticks,
            };
            await normalizer.NormalizeToDocumentAsync(
                CreateSlot(item, 0, 10),
                subtitle,
                CancellationToken.None);
        }

        Assert.That(normalizer.CacheEntryCount, Is.LessThanOrEqualTo(64));
        Assert.That(normalizer.CacheSizeBytes, Is.GreaterThan(0));
    }

    [Test]
    public async Task NormalizeToDocument_CancelsUnderlyingExtractionAfterLastWaiterLeaves()
    {
        var encoder = new BlockingSubtitleEncoder();
        using var normalizer = new SubtitleNormalizer(encoder, NullLogger<SubtitleNormalizer>.Instance);
        var slot = CreateSlot(
            new Movie
            {
                Id = Guid.NewGuid(),
                RunTimeTicks = TimeSpan.FromSeconds(20).Ticks,
            },
            0,
            20);
        var subtitle = CreateSubtitle();
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();

        var first = normalizer.NormalizeToDocumentAsync(slot, subtitle, firstCancellation.Token);
        await encoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var second = normalizer.NormalizeToDocumentAsync(slot, subtitle, secondCancellation.Token);

        firstCancellation.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await first.ConfigureAwait(false));
        Assert.That(encoder.CancellationObserved.Task.IsCompleted, Is.False);

        secondCancellation.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await second.ConfigureAwait(false));
        await encoder.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(encoder.CallCount, Is.EqualTo(1));
            Assert.That(normalizer.CacheEntryCount, Is.Zero);
        });
    }

    private static TvGuideSubtitleSlot CreateSlot(
        Movie item,
        int startSeconds,
        int endSeconds,
        TvGuideSourceSubtitle? sourceSubtitle = null)
        => new(
            item,
            "media-source",
            TimeSpan.FromSeconds(startSeconds).Ticks,
            TimeSpan.FromSeconds(endSeconds).Ticks,
            new[] { sourceSubtitle ?? CreateSubtitle() });

    private static TvGuideSourceSubtitle CreateSubtitle(
        int sourceIndex = 2,
        bool isExternal = false)
        => new(
            sourceIndex,
            "eng",
            "eng",
            "English",
            "english",
            false,
            false,
            true,
            isExternal,
            true,
            "webvtt",
            new TvGuideSubtitleTrackKey("eng", "english", false, false));

    private class MediaEncoderProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (string.Equals(targetMethod?.Name, "get_EncoderPath", StringComparison.Ordinal))
            {
                return "/usr/lib/jellyfin-ffmpeg/ffmpeg";
            }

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

    private sealed class FakeSubtitleEncoder : ISubtitleEncoder
    {
        private readonly byte[] _document;

        public FakeSubtitleEncoder(string document)
        {
            _document = Encoding.UTF8.GetBytes(document);
        }

        public int CallCount { get; private set; }

        public long LastStartTimeTicks { get; private set; }

        public long LastEndTimeTicks { get; private set; }

        public bool LastPreserveOriginalTimestamps { get; private set; }

        public Task<Stream> GetSubtitles(
            MediaBrowser.Controller.Entities.BaseItem item,
            string mediaSourceId,
            int subtitleStreamIndex,
            string outputFormat,
            long startTimeTicks,
            long endTimeTicks,
            bool preserveOriginalTimestamps,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastStartTimeTicks = startTimeTicks;
            LastEndTimeTicks = endTimeTicks;
            LastPreserveOriginalTimestamps = preserveOriginalTimestamps;
            return Task.FromResult<Stream>(new MemoryStream(_document, writable: false));
        }

        public Task<string> GetSubtitleFileCharacterSet(
            MediaStream subtitleStream,
            string language,
            MediaSourceInfo mediaSource,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<string> GetSubtitleFilePath(
            MediaStream subtitleStream,
            MediaSourceInfo mediaSource,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task ExtractAllExtractableSubtitles(MediaSourceInfo mediaSource, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class BlockingSubtitleEncoder : ISubtitleEncoder
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CallCount { get; private set; }

        public async Task<Stream> GetSubtitles(
            MediaBrowser.Controller.Entities.BaseItem item,
            string mediaSourceId,
            int subtitleStreamIndex,
            string outputFormat,
            long startTimeTicks,
            long endTimeTicks,
            bool preserveOriginalTimestamps,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("The blocking subtitle encoder unexpectedly completed.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved.TrySetResult();
                throw;
            }
        }

        public Task<string> GetSubtitleFileCharacterSet(
            MediaStream subtitleStream,
            string language,
            MediaSourceInfo mediaSource,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<string> GetSubtitleFilePath(
            MediaStream subtitleStream,
            MediaSourceInfo mediaSource,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task ExtractAllExtractableSubtitles(MediaSourceInfo mediaSource, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
