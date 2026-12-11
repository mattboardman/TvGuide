#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public sealed class TvGuideSubtitleServiceTest
{
    [Test]
    public async Task CreateCaptionEpoch_UsesCompensatedStartupSeek()
    {
        var mediaSource = new MediaSourceInfo
        {
            Id = "media-source",
            Path = "/media/video.mkv",
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = 0 },
                new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Index = 2,
                    Language = "eng",
                    Codec = "subrip",
                },
            },
        };
        var startUtc = new DateTime(2026, 8, 17, 12, 0, 0, DateTimeKind.Utc);
        var slot = new ScheduleSlot(
            new TestMovie(mediaSource),
            startUtc,
            startUtc.AddMinutes(10));
        var startupTiming = TvGuideFfmpeg.GetStartupTiming(liveSeekSeconds: 120);
        var encoder = new FakeSubtitleEncoder(
            "WEBVTT\n\n00:01:59.000 --> 00:02:01.000\nCaption\n");
        using var normalizer = new SubtitleNormalizer(
            encoder,
            NullLogger<SubtitleNormalizer>.Instance);
        var service = new TvGuideSubtitleService(
            normalizer,
            NullLogger<TvGuideSubtitleService>.Instance);

        var epoch = service.CreateCaptionEpoch(
            slot,
            startupTiming.InputSeekSeconds,
            CancellationToken.None);
        var document = await epoch.Preparation.ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(epoch.InputSeekSeconds, Is.EqualTo(118).Within(0.001));
            Assert.That(epoch.SourceIndex, Is.EqualTo(2));
            Assert.That(document.Cues, Has.Count.EqualTo(1));
            Assert.That(document.Cues[0].Start, Is.EqualTo(TimeSpan.FromSeconds(1)));
            Assert.That(document.Cues[0].End, Is.EqualTo(TimeSpan.FromSeconds(3)));
        });
    }

    [Test]
    public void LogicalMediaStream_IsStableNonExternalTrackWithoutAUrl()
    {
        var stream = TvGuideSubtitleService.CreateLogicalMediaStream("english");

        Assert.Multiple(() =>
        {
            Assert.That(stream.Type, Is.EqualTo(MediaStreamType.Subtitle));
            Assert.That(stream.Index, Is.EqualTo(2));
            Assert.That(stream.Codec, Is.EqualTo("vtt"));
            Assert.That(stream.Language, Is.EqualTo("eng"));
            Assert.That(stream.Title, Is.EqualTo("English"));
            Assert.That(stream.IsDefault, Is.False);
            Assert.That(stream.IsForced, Is.False);
            Assert.That(stream.IsExternal, Is.False);
            Assert.That(stream.SupportsExternalStream, Is.False);
            Assert.That(stream.Path, Is.Null);
            Assert.That(stream.DeliveryUrl, Is.Null);
            Assert.That(
                stream.DeliveryMethod,
                Is.EqualTo(MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.Embed));
        });
    }

    [Test]
    public void WebSelectionBootstrap_IsExternalButCannotBePublishedDirectly()
    {
        const string path = "/tmp/tvguide/web_subtitle_selection_bootstrap.vtt";

        var stream = TvGuideSubtitleService.CreateWebSelectionBootstrapMediaStream("english", path);

        Assert.Multiple(() =>
        {
            Assert.That(stream.Type, Is.EqualTo(MediaStreamType.Subtitle));
            Assert.That(stream.Index, Is.EqualTo(2));
            Assert.That(stream.Codec, Is.EqualTo("vtt"));
            Assert.That(stream.IsExternal, Is.True);
            Assert.That(stream.SupportsExternalStream, Is.False);
            Assert.That(stream.Path, Is.EqualTo(path));
            Assert.That(stream.DeliveryUrl, Is.Null);
            Assert.That(stream.IsExternalUrl, Is.False);
            Assert.That(
                stream.DeliveryMethod,
                Is.EqualTo(MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External));
        });
    }

    [Test]
    public void SelectSourceSubtitle_PreferredTrackChoosesPlainTextOverGraphicAndVariants()
    {
        var track = TvGuideSubtitleService.CreateLogicalTrack("english");
        var sources = new[]
        {
            Source(2, "eng", "English", "pgs", isText: false, isDefault: true),
            Source(3, "eng", "Forced", "subrip", isText: true, isForced: true),
            Source(4, "eng", "English (SDH)", "subrip", isText: true, isHearingImpaired: true),
            Source(5, "eng", "English", "subrip", isText: true),
        };

        var selected = TvGuideSubtitleService.SelectSourceSubtitle(sources, track.Key);

        Assert.Multiple(() =>
        {
            Assert.That(selected, Is.Not.Null);
            Assert.That(selected!.SourceIndex, Is.EqualTo(5));
            Assert.That(selected.Codec, Is.EqualTo("subrip"));
        });
    }

    [Test]
    public void SelectSourceSubtitle_PreferredTrackUsesConfiguredLanguage()
    {
        var track = TvGuideSubtitleService.CreateLogicalTrack("spanish");
        var sources = new[]
        {
            Source(2, "deu", "German", "subrip", isText: true),
            Source(3, "spa", "Spanish", "subrip", isText: true),
        };

        var selected = TvGuideSubtitleService.SelectSourceSubtitle(sources, track.Key);

        Assert.Multiple(() =>
        {
            Assert.That(track.Language, Is.EqualTo("spa"));
            Assert.That(track.Title, Is.EqualTo("Spanish"));
            Assert.That(selected?.SourceIndex, Is.EqualTo(3));
        });
    }

    [Test]
    public void SelectSourceSubtitle_ExactTrackKeyRespectsTitle()
    {
        var fullKey = new TvGuideSubtitleTrackKey("eng", "full", false, false);
        var sources = new[]
        {
            Source(2, "eng", "Songs", "subrip", isText: true),
            Source(5, "eng", "Full", "subrip", isText: true),
        };

        var selected = TvGuideSubtitleService.SelectSourceSubtitle(sources, fullKey);

        Assert.That(selected?.SourceIndex, Is.EqualTo(5));
    }

    [Test]
    public void SelectSourceSubtitle_GraphicOnlySourceBecomesGap()
    {
        var track = TvGuideSubtitleService.CreateLogicalTrack("english");
        var selected = TvGuideSubtitleService.SelectSourceSubtitle(
            new[] { Source(2, "eng", "English", "pgs", isText: false) },
            track.Key);

        Assert.That(selected, Is.Null);
    }

    private static TvGuideSourceSubtitle Source(
        int index,
        string language,
        string title,
        string codec,
        bool isText,
        bool isDefault = false,
        bool isForced = false,
        bool isHearingImpaired = false)
        => new(
            SourceIndex: index,
            Language: language,
            NormalizedLanguage: language,
            Title: title,
            NormalizedTitle: title.ToLowerInvariant(),
            IsForced: isForced,
            IsHearingImpaired: isHearingImpaired,
            IsDefault: isDefault,
            IsExternal: false,
            IsText: isText,
            Codec: codec,
            Key: new TvGuideSubtitleTrackKey(
                language,
                title.ToLowerInvariant(),
                isForced,
                isHearingImpaired));

    private sealed class TestMovie : Movie
    {
        private readonly IReadOnlyList<MediaSourceInfo> _mediaSources;

        internal TestMovie(params MediaSourceInfo[] mediaSources)
        {
            _mediaSources = mediaSources;
            Id = Guid.NewGuid();
            Path = mediaSources[0].Path;
        }

        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
            => _mediaSources;
    }

    private sealed class FakeSubtitleEncoder : ISubtitleEncoder
    {
        private readonly byte[] _document;

        internal FakeSubtitleEncoder(string document)
        {
            _document = Encoding.UTF8.GetBytes(document);
        }

        public Task<Stream> GetSubtitles(
            BaseItem item,
            string mediaSourceId,
            int subtitleStreamIndex,
            string outputFormat,
            long startTimeTicks,
            long endTimeTicks,
            bool preserveOriginalTimestamps,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

        public Task ExtractAllExtractableSubtitles(
            MediaSourceInfo mediaSource,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
