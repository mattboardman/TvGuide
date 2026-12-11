#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

public sealed class TvGuideSubtitleService
{
    private const string PreferredSubtitleSyntheticTitle = "__preferred_cc__";

    private readonly SubtitleNormalizer _subtitleNormalizer;
    private readonly ILogger<TvGuideSubtitleService> _logger;

    public TvGuideSubtitleService(
        SubtitleNormalizer subtitleNormalizer,
        ILogger<TvGuideSubtitleService> logger)
    {
        _subtitleNormalizer = subtitleNormalizer;
        _logger = logger;
    }

    internal static MediaStream CreateLogicalMediaStream(string preferredClosedCaptionLanguage)
    {
        var track = CreateLogicalTrack(preferredClosedCaptionLanguage);
        return new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Index = track.Index,
            Codec = "vtt",
            Language = track.Language,
            Title = track.Title,
            IsForced = false,
            IsHearingImpaired = false,
            IsDefault = false,
            IsExternal = false,
            DeliveryMethod = SubtitleDeliveryMethod.Embed,
            IsExternalUrl = false,
            SupportsExternalStream = false,
        };
    }

    /// <summary>
    /// Creates the inert external stream used only by Jellyfin Web's subtitle
    /// selection handshake. Jellyfin Web fetches a JSON subtitle document before
    /// it changes the native HLS TextTrack to <c>showing</c>. The document's
    /// unreachable sentinel cue lets that fetch complete; changing the TextTrack
    /// then makes hls.js load the real rolling rendition from the TvGuide master
    /// playlist.
    /// </summary>
    internal static MediaStream CreateWebSelectionBootstrapMediaStream(
        string preferredClosedCaptionLanguage,
        string? bootstrapPath = null)
    {
        var stream = CreateLogicalMediaStream(preferredClosedCaptionLanguage);
        stream.IsExternal = true;
        stream.DeliveryMethod = SubtitleDeliveryMethod.External;
        stream.Path = bootstrapPath;
        stream.IsExternalUrl = false;

        // Path is populated only while Jellyfin is already handling its generic
        // /Videos/.../Subtitles route. Ordinary playback negotiation sees null and
        // therefore publishes its own relative URL instead of exposing either a
        // server-local path or an absolute URL to the client.
        stream.SupportsExternalStream = false;
        return stream;
    }

    internal static TvGuideSubtitleTrack CreateLogicalTrack(string preferredClosedCaptionLanguage)
    {
        var language = ResolvePreferredSubtitleLanguage(preferredClosedCaptionLanguage);
        return new TvGuideSubtitleTrack(
            Index: 2,
            Language: language.CanonicalLanguage,
            Title: language.DisplayTitle,
            Key: new TvGuideSubtitleTrackKey(
                language.CanonicalLanguage,
                PreferredSubtitleSyntheticTitle,
                IsForced: false,
                IsHearingImpaired: false));
    }

    internal TvGuideCaptionEpoch CreateCaptionEpoch(
        ScheduleSlot slot,
        double inputSeekSeconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slot);
        var duration = (slot.EndUtc - slot.StartUtc) - TimeSpan.FromSeconds(Math.Max(0, inputSeekSeconds));
        if (duration <= TimeSpan.Zero)
        {
            duration = TimeSpan.FromMilliseconds(1);
        }

        try
        {
            var subtitleSlot = CreateSubtitleSlot(slot, inputSeekSeconds);
            if (subtitleSlot is null)
            {
                _logger.LogDebug("No subtitle source is available for item {ItemId}", slot.Item.Id);
                return TvGuideCaptionEpoch.WithoutSource(slot.Item.Id, inputSeekSeconds, duration);
            }

            var track = CreateLogicalTrack(
                Plugin.GetCurrentConfiguration().GetEffectiveClosedCaptionLanguage());
            var source = SelectSourceSubtitle(subtitleSlot, track.Key);
            if (source is null)
            {
                var preferredLanguage = ResolvePreferredSubtitleLanguage(track.Key.NormalizedLanguage);
                if (subtitleSlot.SourceSubtitles.Any(candidate =>
                        !candidate.IsText && MatchesPreferredLanguage(candidate, preferredLanguage)))
                {
                    _logger.LogInformation(
                        "Only unsupported graphic captions match the preferred language for item {ItemId}; publishing gaps",
                        slot.Item.Id);
                }
                else
                {
                    _logger.LogDebug(
                        "No preferred text subtitle is available for item {ItemId}; publishing gaps",
                        slot.Item.Id);
                }

                return TvGuideCaptionEpoch.WithoutSource(slot.Item.Id, inputSeekSeconds, duration);
            }

            _logger.LogDebug(
                "Preparing captions for item {ItemId} from subtitle stream {SourceIndex} ({Codec})",
                slot.Item.Id,
                source.SourceIndex,
                source.Codec);
            return new TvGuideCaptionEpoch(
                slot.Item.Id,
                inputSeekSeconds,
                duration,
                source.SourceIndex,
                source.Codec,
                Task.Run(
                    () => _subtitleNormalizer.NormalizeToDocumentAsync(
                        subtitleSlot,
                        source,
                        cancellationToken),
                    CancellationToken.None),
                MediaSourceId: subtitleSlot.MediaSourceId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                "Unable to prepare caption metadata for item {ItemId} ({ExceptionType})",
                slot.Item.Id,
                ex.GetType().Name);
            return TvGuideCaptionEpoch.Failed(slot.Item.Id, inputSeekSeconds, duration);
        }
    }

    private static TvGuideSubtitleSlot? CreateSubtitleSlot(
        ScheduleSlot slot,
        double seekSeconds)
    {
        var slotDurationTicks = (slot.EndUtc - slot.StartUtc).Ticks;
        var inputStartTicks = Math.Clamp(
            TimeSpan.FromSeconds(Math.Max(0, seekSeconds)).Ticks,
            0,
            slotDurationTicks);
        if (inputStartTicks >= slotDurationTicks)
        {
            return null;
        }

        var mediaSource = TvGuideFfmpeg.ResolveMediaSource(slot.Item);
        if (mediaSource is null || string.IsNullOrWhiteSpace(mediaSource.Id))
        {
            return null;
        }

        var sourceSubtitles = mediaSource.MediaStreams
            .Where(stream => stream.Type == MediaStreamType.Subtitle && stream.Index >= 0)
            .Select(stream =>
            {
                var title = string.IsNullOrWhiteSpace(stream.Title) ? stream.Comment : stream.Title;
                return new TvGuideSourceSubtitle(
                    stream.Index,
                    stream.Language,
                    NormalizeLanguage(stream.Language),
                    title,
                    NormalizeSubtitleTitle(title),
                    stream.IsForced,
                    stream.IsHearingImpaired,
                    stream.IsDefault,
                    stream.IsExternal,
                    MediaStream.IsTextFormat(stream.Codec),
                    stream.Codec,
                    new TvGuideSubtitleTrackKey(
                        NormalizeLanguage(stream.Language),
                        NormalizeSubtitleTitle(title),
                        stream.IsForced,
                        stream.IsHearingImpaired));
            })
            .ToList();

        return sourceSubtitles.Count == 0
            ? null
            : new TvGuideSubtitleSlot(
                slot.Item,
                mediaSource.Id,
                inputStartTicks,
                slotDurationTicks,
                sourceSubtitles);
    }

    private static TvGuideSourceSubtitle? SelectSourceSubtitle(TvGuideSubtitleSlot slot, TvGuideSubtitleTrackKey trackKey)
        => SelectSourceSubtitle(slot.SourceSubtitles, trackKey);

    internal static TvGuideSourceSubtitle? SelectSourceSubtitle(
        IReadOnlyList<TvGuideSourceSubtitle> sourceSubtitles,
        TvGuideSubtitleTrackKey trackKey)
    {
        if (IsPreferredSyntheticTrack(trackKey))
        {
            var preferredLanguage = ResolvePreferredSubtitleLanguage(trackKey.NormalizedLanguage);
            return sourceSubtitles
                .Where(source => source.IsText && MatchesPreferredLanguage(source, preferredLanguage))
                .OrderBy(source => source.IsForced)
                .ThenBy(source => GetPreferredSubtitleTitleRank(source, preferredLanguage))
                .ThenBy(source => source.IsHearingImpaired)
                .ThenByDescending(source => source.IsDefault)
                .ThenByDescending(source => source.IsExternal)
                .ThenBy(source => source.SourceIndex)
                .FirstOrDefault();
        }

        return sourceSubtitles
            .Where(source => source.IsText && source.Key == trackKey)
            .OrderByDescending(source => source.IsDefault)
            .ThenByDescending(source => source.IsExternal)
            .ThenBy(source => source.SourceIndex)
            .FirstOrDefault();
    }

    private static string NormalizeLanguage(string? language)
        => string.IsNullOrWhiteSpace(language) ? string.Empty : language.Trim().ToLowerInvariant();

    private static string NormalizeSubtitleTitle(string? title)
        => string.IsNullOrWhiteSpace(title) ? string.Empty : title.Trim().ToLowerInvariant();

    private static bool IsPreferredSyntheticTrack(TvGuideSubtitleTrackKey trackKey)
        => string.Equals(trackKey.NormalizedTitle, PreferredSubtitleSyntheticTitle, StringComparison.Ordinal);

    private static PreferredSubtitleLanguage ResolvePreferredSubtitleLanguage(string? preferredClosedCaptionLanguage)
    {
        var configuredLanguage = NormalizeSubtitleTitle(
            string.IsNullOrWhiteSpace(preferredClosedCaptionLanguage)
                ? TvGuideConfiguration.DefaultClosedCaptionLanguage
                : preferredClosedCaptionLanguage);

        foreach (var culture in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
        {
            if (string.IsNullOrWhiteSpace(culture.Name))
            {
                continue;
            }

            var twoLetterCode = NormalizeLanguage(culture.TwoLetterISOLanguageName);
            var threeLetterCode = NormalizeLanguage(culture.ThreeLetterISOLanguageName);
            var englishName = NormalizeSubtitleTitle(culture.EnglishName);
            var nativeName = NormalizeSubtitleTitle(culture.NativeName);

            if (configuredLanguage != twoLetterCode
                && configuredLanguage != threeLetterCode
                && configuredLanguage != englishName
                && configuredLanguage != nativeName)
            {
                continue;
            }

            return new PreferredSubtitleLanguage(
                CanonicalLanguage: !string.IsNullOrWhiteSpace(threeLetterCode) ? threeLetterCode : configuredLanguage,
                DisplayTitle: string.IsNullOrWhiteSpace(culture.EnglishName) ? ToDisplayLanguage(preferredClosedCaptionLanguage) : culture.EnglishName,
                LanguageCodes: new HashSet<string>(
                    new[] { configuredLanguage, twoLetterCode, threeLetterCode }.Where(value => !string.IsNullOrWhiteSpace(value)),
                    StringComparer.Ordinal),
                TitleNeedles: new[]
                {
                    configuredLanguage,
                    englishName,
                    nativeName,
                }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray());
        }

        return new PreferredSubtitleLanguage(
            CanonicalLanguage: configuredLanguage,
            DisplayTitle: ToDisplayLanguage(preferredClosedCaptionLanguage),
            LanguageCodes: new HashSet<string>(new[] { configuredLanguage }, StringComparer.Ordinal),
            TitleNeedles: new[] { configuredLanguage });
    }

    private static bool MatchesPreferredLanguage(TvGuideSourceSubtitle sourceSubtitle, PreferredSubtitleLanguage preferredLanguage)
        => preferredLanguage.LanguageCodes.Contains(sourceSubtitle.NormalizedLanguage)
            || preferredLanguage.TitleNeedles.Any(needle => sourceSubtitle.NormalizedTitle.Contains(needle, StringComparison.Ordinal));

    private static int GetPreferredSubtitleTitleRank(
        TvGuideSourceSubtitle sourceSubtitle,
        PreferredSubtitleLanguage preferredLanguage)
    {
        var normalizedTitle = sourceSubtitle.NormalizedTitle;

        if (preferredLanguage.TitleNeedles.Any(needle => normalizedTitle == needle))
        {
            return 0;
        }

        if (string.IsNullOrWhiteSpace(normalizedTitle)
            || string.Equals(normalizedTitle, "full", StringComparison.Ordinal))
        {
            return 0;
        }

        if (normalizedTitle.Contains("sdh", StringComparison.Ordinal)
            || normalizedTitle.Contains("cc", StringComparison.Ordinal)
            || normalizedTitle.Contains("hearing", StringComparison.Ordinal)
            || normalizedTitle.Contains("hoh", StringComparison.Ordinal))
        {
            return 2;
        }

        if (normalizedTitle.Contains("forced", StringComparison.Ordinal))
        {
            return 3;
        }

        return 1;
    }

    private static string ToDisplayLanguage(string? preferredClosedCaptionLanguage)
    {
        var configuredLanguage = string.IsNullOrWhiteSpace(preferredClosedCaptionLanguage)
            ? TvGuideConfiguration.DefaultClosedCaptionLanguage
            : preferredClosedCaptionLanguage.Trim();

        if (configuredLanguage.Length == 0)
        {
            return "English";
        }

        var textInfo = CultureInfo.InvariantCulture.TextInfo;
        return textInfo.ToTitleCase(configuredLanguage.ToLowerInvariant());
    }
}

internal sealed record TvGuideSubtitleTrack(
    int Index,
    string? Language,
    string? Title,
    TvGuideSubtitleTrackKey Key);

internal sealed record TvGuideSubtitleSlot(
    BaseItem Item,
    string MediaSourceId,
    long InputStartTicks,
    long InputEndTicks,
    IReadOnlyList<TvGuideSourceSubtitle> SourceSubtitles);

internal sealed record TvGuideSourceSubtitle(
    int SourceIndex,
    string? Language,
    string NormalizedLanguage,
    string? Title,
    string NormalizedTitle,
    bool IsForced,
    bool IsHearingImpaired,
    bool IsDefault,
    bool IsExternal,
    bool IsText,
    string? Codec,
    TvGuideSubtitleTrackKey Key);

internal sealed record PreferredSubtitleLanguage(
    string CanonicalLanguage,
    string DisplayTitle,
    IReadOnlySet<string> LanguageCodes,
    IReadOnlyList<string> TitleNeedles);

internal readonly record struct TvGuideSubtitleTrackKey(
    string NormalizedLanguage,
    string NormalizedTitle,
    bool IsForced,
    bool IsHearingImpaired);

internal sealed record TvGuideCaptionEpoch(
    Guid ItemId,
    double InputSeekSeconds,
    TimeSpan Duration,
    int? SourceIndex,
    string? SourceCodec,
    Task<TvGuideWebVttDocument> Preparation,
    string? MediaSourceId = null)
{
    internal static TvGuideCaptionEpoch WithoutSource(
        Guid itemId,
        double inputSeekSeconds,
        TimeSpan duration)
        => new(
            itemId,
            inputSeekSeconds,
            duration,
            null,
            null,
            Task.FromResult(TvGuideWebVttDocument.Empty));

    internal static TvGuideCaptionEpoch Failed(
        Guid itemId,
        double inputSeekSeconds,
        TimeSpan duration)
        => new(
            itemId,
            inputSeekSeconds,
            duration,
            null,
            null,
            Task.FromResult(TvGuideWebVttDocument.Empty));
}
