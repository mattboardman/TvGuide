#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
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
