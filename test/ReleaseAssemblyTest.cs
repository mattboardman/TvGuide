#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public class ReleaseAssemblyTest
{
    [Test]
    public void ConfigurationPage_OpensTheEmbeddedHtmlRegisteredWithJellyfin()
    {
        // Page registration is independent of the running server and its configuration.
        var plugin = (Plugin)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        var page = plugin.GetPages().Single(p => p.Name == "TvGuide");
        Assert.That(page.EmbeddedResourcePath, Is.EqualTo("TvGuide.Configuration.config.html"));
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath!);
        Assert.That(stream, Is.Not.Null, $"Missing embedded page {page.EmbeddedResourcePath}");
        using var reader = new StreamReader(stream!);
        var html = reader.ReadToEnd();
        Assert.That(html, Does.Contain("id=\"configPage\""));
        Assert.That(html, Does.Contain("id=\"startingNumber\""));
        Assert.That(html, Does.Contain("api/tvguide/channel-numbering"));
        // Jellyfin Web substitutes translation keys before executing scripts.
        Assert.That(html, Does.Not.Contain("${"));
    }

    [Test]
    public void PluginAndDeclaredPrivateAssemblies_LoadWithTheSupportedAbi()
    {
        var pluginAssembly = typeof(Jellyfin.Plugin.TvGuide.Plugin).Assembly;
        using var metadata = JsonDocument.Parse(File.ReadAllText(ResolveRunfile("meta.json")));
        var metadataRoot = metadata.RootElement;
        var expectedVersionText = metadataRoot.GetProperty("version").GetString();
        Assert.That(expectedVersionText, Is.Not.Null.And.Not.Empty);
        var expectedVersion = Version.Parse(expectedVersionText!);

        var declaredRuntimeAssemblies = metadataRoot
            .GetProperty("assemblies")
            .EnumerateArray()
            .Select(value => value.GetString()!)
            .Where(name => !string.Equals(name, "TvGuide.dll", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var runtimeDirectory = Path.GetDirectoryName(ResolveRunfile("runtime_deps_out/OpenAI.dll"))!;
        var packagedRuntimeAssemblies = Directory
            .EnumerateFiles(runtimeDirectory, "*.dll", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.DoesNotThrow(() => pluginAssembly.GetTypes());
            Assert.That(pluginAssembly.GetName().Version, Is.EqualTo(expectedVersion));
            Assert.That(
                pluginAssembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version,
                Is.EqualTo(expectedVersionText));
            Assert.That(
                pluginAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                Is.EqualTo(expectedVersionText));
            Assert.That(packagedRuntimeAssemblies, Is.EqualTo(declaredRuntimeAssemblies));
        });

        foreach (var assemblyName in declaredRuntimeAssemblies)
        {
            var assemblyPath = Path.Combine(runtimeDirectory, assemblyName);
            Assert.That(
                () => AssemblyName.GetAssemblyName(assemblyPath),
                Throws.Nothing,
                $"The packaged runtime dependency {assemblyName} must be a loadable .NET assembly.");
        }
    }

    private static string ResolveRunfile(string relativePath)
    {
        const string packagePath = "packages/jellyfin/TvGuide";
        var runfilesDirectory = Environment.GetEnvironmentVariable("RUNFILES_DIR")
            ?? Environment.GetEnvironmentVariable("TEST_SRCDIR");
        var workspace = Environment.GetEnvironmentVariable("TEST_WORKSPACE") ?? "_main";
        var candidates = new[]
        {
            runfilesDirectory is null ? null : Path.Combine(runfilesDirectory, workspace, packagePath, relativePath),
            runfilesDirectory is null ? null : Path.Combine(runfilesDirectory, "_main", packagePath, relativePath),
            Path.Combine(Directory.GetCurrentDirectory(), packagePath, relativePath),
            Path.Combine(Directory.GetCurrentDirectory(), relativePath),
            Path.Combine(AppContext.BaseDirectory, relativePath),
        };

        return candidates.FirstOrDefault(path => path is not null && File.Exists(path))
            ?? throw new FileNotFoundException($"Unable to resolve Bazel runfile {relativePath}.");
    }
}
