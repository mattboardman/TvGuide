#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TvGuide;

public class GenreChannelOverride
{
    public string Genre { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string DisplayName { get; set; } = string.Empty;
    public List<string> ExcludedItemIds { get; set; } = new();
}

public class CustomChannelDefinition
{
    /// <summary>
    /// Gets or sets the channel's persisted identity. The value is generated once and is
    /// deliberately independent of the mutable display name.
    /// </summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public List<string> ItemIds { get; set; } = new();
}

public class TvGuideConfiguration : BasePluginConfiguration
{
    public const int DefaultVideoBitrateKbps = 4000;
    public const int DefaultAudioBitrateKbps = 384;
    public const int DefaultOutputWidth = 1920;
    public const int DefaultOutputHeight = 1080;
    public const int MinOutputWidth = 320;
    public const int MaxOutputWidth = 7680;
    public const int MinOutputHeight = 180;
    public const int MaxOutputHeight = 4320;
    public const string DefaultVideoEncoder = "libx264";
    public const string DefaultClosedCaptionLanguage = "english";
    public const int MinVideoBitrateKbps = 500;
    public const int MaxVideoBitrateKbps = 40000;
    public const int MinAudioBitrateKbps = 64;
    public const int MaxAudioBitrateKbps = 512;

    public int VideoBitrateKbps { get; set; } = DefaultVideoBitrateKbps;

    public int AudioBitrateKbps { get; set; } = DefaultAudioBitrateKbps;

    public int OutputWidth { get; set; } = DefaultOutputWidth;

    public int OutputHeight { get; set; } = DefaultOutputHeight;

    public string VideoEncoder { get; set; } = DefaultVideoEncoder;

    public string ClosedCaptionLanguage { get; set; } = DefaultClosedCaptionLanguage;

    /// <summary>
    /// Gets or sets the live subtitle transport. HLS WebVTT is opt-in while its
    /// installed-client compatibility matrix is being validated.
    /// </summary>
    public TvGuideSubtitleMode SubtitleMode { get; set; } = TvGuideSubtitleMode.Disabled;

    /// <summary>
    /// Gets or sets a value indicating whether TvGuide advertises its progressive
    /// HLS source through a plugin-owned media-source provider. Disable this to
    /// roll playback back to Jellyfin's built-in Live TV provider.
    /// </summary>
    public bool EnableDirectPlaySidecar { get; set; } = true;

    public int GetEffectiveVideoBitrateKbps()
        => Math.Clamp(VideoBitrateKbps, MinVideoBitrateKbps, MaxVideoBitrateKbps);

    public int GetEffectiveAudioBitrateKbps()
        => Math.Clamp(AudioBitrateKbps, MinAudioBitrateKbps, MaxAudioBitrateKbps);

    public int GetEffectiveOutputWidth()
        => ClampEven(OutputWidth, MinOutputWidth, MaxOutputWidth);

    public int GetEffectiveOutputHeight()
        => ClampEven(OutputHeight, MinOutputHeight, MaxOutputHeight);

    /// <summary>
    /// Environment variable through which a deployment pins the encoder that
    /// its hardware supports, such as h264_nvenc on a GPU guest. A recognised
    /// value takes precedence over the saved <see cref="VideoEncoder"/>.
    /// </summary>
    public const string VideoEncoderEnvironmentVariable = "TVGUIDE_VIDEO_ENCODER";

    public string GetEffectiveVideoEncoder()
        => ResolveVideoEncoder(
            VideoEncoder,
            Environment.GetEnvironmentVariable(VideoEncoderEnvironmentVariable));

    public static string ResolveVideoEncoder(string? configured, string? deploymentOverride)
        => NormalizeVideoEncoder(deploymentOverride)
            ?? NormalizeVideoEncoder(configured)
            ?? DefaultVideoEncoder;

    private static string? NormalizeVideoEncoder(string? encoder)
        => encoder?.Trim().ToLowerInvariant() switch
        {
            "libx264" => "libx264",
            "h264_nvenc" => "h264_nvenc",
            "h264_qsv" => "h264_qsv",
            "h264_amf" => "h264_amf",
            _ => null,
        };

    public string GetEffectiveClosedCaptionLanguage()
        => string.IsNullOrWhiteSpace(ClosedCaptionLanguage) ? DefaultClosedCaptionLanguage : ClosedCaptionLanguage.Trim();

    public TvGuideSubtitleMode GetEffectiveSubtitleMode()
        => SubtitleMode == TvGuideSubtitleMode.HlsWebVtt
            ? TvGuideSubtitleMode.HlsWebVtt
            : TvGuideSubtitleMode.Disabled;

    public List<GenreChannelOverride> GenreOverrides { get; set; } = new();

    public List<CustomChannelDefinition> CustomChannels { get; set; } = new();

    /// <summary>
    /// Gets or sets the top-level Jellyfin collection folders whose media may be exposed
    /// through the global TvGuide service. An empty list intentionally exposes no media.
    /// </summary>
    public List<string> AllowedSourceLibraryIds { get; set; } = new();

    // Persisted by Jellyfin's XML configuration serializer, but intentionally
    // omitted from the dashboard configuration JSON. A dedicated elevated API
    // supports write/clear operations without returning the secret to the page.
    [JsonIgnore]
    public string OpenAiApiKey { get; set; } = string.Empty;

    public string OpenAiModel { get; set; } = "gpt-5-mini";

    public int ScheduleEpoch { get; set; } = 0;

    /// <summary>
    /// Gets or sets the server-maintained schedule definition revision. Clients should
    /// preserve this value but must not increment it themselves.
    /// </summary>
    public long ScheduleRevision { get; set; }

    internal bool NormalizeStableIdentifiers()
    {
        bool changed = false;
        GenreOverrides ??= new List<GenreChannelOverride>();
        CustomChannels ??= new List<CustomChannelDefinition>();
        AllowedSourceLibraryIds ??= new List<string>();

        var normalizedLibraries = NormalizeGuids(AllowedSourceLibraryIds);
        if (!AllowedSourceLibraryIds.SequenceEqual(normalizedLibraries, StringComparer.Ordinal))
        {
            AllowedSourceLibraryIds = normalizedLibraries;
            changed = true;
        }

        var seenChannelIds = new HashSet<Guid>();
        foreach (var channel in CustomChannels)
        {
            channel.ItemIds ??= new List<string>();

            if (!Guid.TryParse(channel.Id, out var id) || id == Guid.Empty || !seenChannelIds.Add(id))
            {
                do
                {
                    id = Guid.NewGuid();
                }
                while (!seenChannelIds.Add(id));

                channel.Id = id.ToString("N");
                changed = true;
            }
            else
            {
                var normalizedId = id.ToString("N");
                if (!string.Equals(channel.Id, normalizedId, StringComparison.Ordinal))
                {
                    channel.Id = normalizedId;
                    changed = true;
                }
            }

            var normalizedItems = NormalizeGuids(channel.ItemIds);
            if (!channel.ItemIds.SequenceEqual(normalizedItems, StringComparer.Ordinal))
            {
                channel.ItemIds = normalizedItems;
                changed = true;
            }
        }

        foreach (var genreOverride in GenreOverrides)
        {
            genreOverride.ExcludedItemIds ??= new List<string>();
            var normalizedExclusions = NormalizeGuids(genreOverride.ExcludedItemIds);
            if (!genreOverride.ExcludedItemIds.SequenceEqual(normalizedExclusions, StringComparer.Ordinal))
            {
                genreOverride.ExcludedItemIds = normalizedExclusions;
                changed = true;
            }
        }

        return changed;
    }

    internal void ValidateChannelDefinitions()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in CustomChannels)
        {
            var name = channel.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                throw new ArgumentException("Custom channel names must not be empty.", nameof(CustomChannels));
            }

            if (!names.Add(name))
            {
                throw new ArgumentException(
                    $"Custom channel names must be unique; '{name}' is duplicated.",
                    nameof(CustomChannels));
            }

            channel.Name = name;
        }
    }

    internal string ComputeScheduleDefinitionFingerprint()
    {
        var builder = new StringBuilder();
        AppendValues(builder, AllowedSourceLibraryIds.OrderBy(id => id, StringComparer.Ordinal));

        foreach (var genreOverride in GenreOverrides.OrderBy(item => item.Genre, StringComparer.Ordinal))
        {
            AppendValue(builder, genreOverride.Genre ?? string.Empty);
            AppendValue(builder, genreOverride.Enabled ? "1" : "0");
            AppendValue(builder, genreOverride.DisplayName ?? string.Empty);
            AppendValues(builder, genreOverride.ExcludedItemIds.OrderBy(id => id, StringComparer.Ordinal));
        }

        foreach (var channel in CustomChannels.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            AppendValue(builder, channel.Id);
            AppendValue(builder, channel.Enabled ? "1" : "0");
            AppendValue(builder, channel.Name ?? string.Empty);
            AppendValues(builder, channel.ItemIds.OrderBy(id => id, StringComparer.Ordinal));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    internal IReadOnlyList<Guid> GetAllowedSourceLibraryGuids()
    {
        var result = new List<Guid>(AllowedSourceLibraryIds.Count);
        foreach (var value in AllowedSourceLibraryIds)
        {
            if (Guid.TryParse(value, out var id) && id != Guid.Empty)
            {
                result.Add(id);
            }
        }

        return result;
    }

    private static List<string> NormalizeGuids(IEnumerable<string> values)
    {
        var result = new List<string>();
        var seen = new HashSet<Guid>();
        foreach (var value in values)
        {
            if (Guid.TryParse(value, out var id) && id != Guid.Empty && seen.Add(id))
            {
                result.Add(id.ToString("N"));
            }
        }

        return result;
    }

    private static void AppendValues(StringBuilder builder, IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            AppendValue(builder, value);
        }

        builder.Append('|');
    }

    private static void AppendValue(StringBuilder builder, string value)
        => builder.Append(value.Length).Append(':').Append(value).Append(';');

    private static int ClampEven(int value, int minimum, int maximum)
    {
        var clamped = Math.Clamp(value, minimum, maximum);
        return clamped - (clamped % 2);
    }
}
