#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Google.Protobuf;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.TvGuide;

public class Plugin : BasePlugin<TvGuideConfiguration>, IHasWebPages
{
    private readonly object _configurationUpdateSync = new();

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Numbering = new ChannelNumberingStore(Path.ChangeExtension(ConfigurationFilePath, "numbering.json"));
        Instance = this;

        // Persist stable IDs for configurations created before custom channels had an
        // identity independent of their display name.
        if (Configuration.NormalizeStableIdentifiers())
        {
            base.SaveConfiguration(Configuration);
        }

        RestrictConfigurationPermissions();
    }

    public static Plugin? Instance { get; private set; }

    internal ChannelNumberingStore Numbering { get; }

    public static TvGuideConfiguration GetCurrentConfiguration()
        => Instance?.Configuration ?? new TvGuideConfiguration();

    public override void SaveConfiguration(TvGuideConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_configurationUpdateSync)
        {
            config.NormalizeStableIdentifiers();
            base.SaveConfiguration(config);
            RestrictConfigurationPermissions();
        }
    }

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration is not TvGuideConfiguration incoming)
        {
            throw new ArgumentException(
                $"Expected {nameof(TvGuideConfiguration)}.",
                nameof(configuration));
        }

        lock (_configurationUpdateSync)
        {
            incoming.NormalizeStableIdentifiers();
            incoming.ValidateChannelDefinitions();

            var current = Configuration;
            current.NormalizeStableIdentifiers();

            // OpenAiApiKey is intentionally absent from dashboard JSON. Preserve
            // the current secret when Jellyfin replaces the rest of the object.
            incoming.OpenAiApiKey = current.OpenAiApiKey;

            if (!string.Equals(
                    current.ComputeScheduleDefinitionFingerprint(),
                    incoming.ComputeScheduleDefinitionFingerprint(),
                    StringComparison.Ordinal))
            {
                incoming.ScheduleRevision = current.ScheduleRevision == long.MaxValue
                    ? 0
                    : current.ScheduleRevision + 1;
            }
            else
            {
                // ScheduleRevision is server-owned; ignore a value supplied by a client.
                incoming.ScheduleRevision = current.ScheduleRevision;
            }

            base.UpdateConfiguration(incoming);
            RestrictConfigurationPermissions();
        }
    }

    public void SetOpenAiApiKey(string apiKey)
    {
        lock (_configurationUpdateSync)
        {
            Configuration.OpenAiApiKey = apiKey.Trim();
            base.SaveConfiguration(Configuration);
            RestrictConfigurationPermissions();
        }
    }

    public override string Name => "TvGuide";

    public override string Description => "Live TV channels from library with weekly schedules";

    public override Guid Id => new Guid("b7e3c1d4-5f2a-4890-abcd-9e8f76543210");

    private void RestrictConfigurationPermissions()
    {
        // Jellyfin has no plugin secret store, so the API key remains in the
        // plugin XML. On Unix, make it readable only by the Jellyfin service
        // account. Windows retains the configuration directory's ACL.
        if (!OperatingSystem.IsWindows() && File.Exists(ConfigurationFilePath))
        {
            File.SetUnixFileMode(
                ConfigurationFilePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = GetType().Assembly.GetName().Name + ".Configuration.config.html",
        };
    }
}

// Keep the protobuf settings alongside Jellyfin's XML configuration. Numbering
// is read only for the dashboard and guide refresh, never on the playback path.
internal sealed class ChannelNumberingStore(string path)
{
    public ChannelNumbering Read()
    {
        if (!File.Exists(path)) return new ChannelNumbering();
        var settings = ChannelNumbering.Parser.ParseJson(File.ReadAllText(path));
        Validate(settings);
        return settings;
    }

    public void Save(ChannelNumbering settings)
    {
        Validate(settings);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonFormatter.Default.Format(settings));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void Validate(ChannelNumbering settings)
    {
        if (settings.StartingNumber <= 0)
            throw new ArgumentException("The starting channel number must be positive.");
        if (settings.GenreNumbers.Keys.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("A channel number requires a genre name.");
        if (settings.CustomNumbers.Keys.Any(key =>
                !Guid.TryParseExact(key, "N", out var id) || id == Guid.Empty || key != id.ToString("N")))
            throw new ArgumentException("Invalid custom channel ID.");

        var assigned = new HashSet<int>();
        foreach (var number in settings.GenreNumbers.Values.Concat(settings.CustomNumbers.Values))
        {
            if (number <= 0)
                throw new ArgumentException("Fixed channel numbers must be positive.");
            if (!assigned.Add(number))
                throw new ArgumentException($"Channel number {number} is assigned more than once.");
        }
    }
}
