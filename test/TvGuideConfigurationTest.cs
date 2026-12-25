using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public class TvGuideConfigurationTest
{
    [Test]
    public void ChannelNumbering_RoundTripsAndRejectsInvalidEditsBeforeReplacingTheFile()
    {
        var directory = Environment.GetEnvironmentVariable("TEST_TMPDIR") ?? TestContext.CurrentContext.WorkDirectory;
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".numbering.json");
        var store = new ChannelNumberingStore(path);
        Assert.That(store.Read().StartingNumber, Is.EqualTo(1));
        var id = Guid.NewGuid().ToString("N");
        var settings = new ChannelNumbering { StartingNumber = 125 };
        settings.GenreNumbers["Action & Adventure"] = 150;
        settings.CustomNumbers[id] = 125;
        try
        {
            store.Save(settings);
            Assert.That(new ChannelNumberingStore(path).Read(), Is.EqualTo(settings));

            foreach (var number in new[] { 0, -1 })
            {
                Assert.Throws<ArgumentException>(() => store.Save(new ChannelNumbering { StartingNumber = number }));
                var invalid = settings.Clone();
                invalid.GenreNumbers["Comedy"] = number;
                Assert.Throws<ArgumentException>(() => store.Save(invalid));
            }

            var duplicate = settings.Clone();
            duplicate.CustomNumbers[id] = 150;
            Assert.Throws<ArgumentException>(() => store.Save(duplicate));
            var malformed = settings.Clone();
            malformed.CustomNumbers["Favorites"] = 180;
            Assert.Throws<ArgumentException>(() => store.Save(malformed));
            Assert.That(store.Read(), Is.EqualTo(settings));

            store.Save(new ChannelNumbering());
            Assert.That(store.Read(), Is.EqualTo(new ChannelNumbering()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void DirectPlaySidecar_IsEnabledByDefault()
    {
        Assert.That(new TvGuideConfiguration().EnableDirectPlaySidecar, Is.True);
    }

    [Test]
    public void HlsWebVtt_IsExplicitCanaryMode()
    {
        var configuration = new TvGuideConfiguration();
        Assert.That(configuration.GetEffectiveSubtitleMode(), Is.EqualTo(TvGuideSubtitleMode.Disabled));

        configuration.SubtitleMode = TvGuideSubtitleMode.HlsWebVtt;
        Assert.That(configuration.GetEffectiveSubtitleMode(), Is.EqualTo(TvGuideSubtitleMode.HlsWebVtt));

        configuration.SubtitleMode = (TvGuideSubtitleMode)999;
        Assert.That(configuration.GetEffectiveSubtitleMode(), Is.EqualTo(TvGuideSubtitleMode.Disabled));
    }

    [Test]
    public void EffectiveBitrates_AreClampedToSupportedRanges()
    {
        var config = new TvGuideConfiguration
        {
            VideoBitrateKbps = 100,
            AudioBitrateKbps = 9999,
        };

        Assert.That(config.GetEffectiveVideoBitrateKbps(), Is.EqualTo(TvGuideConfiguration.MinVideoBitrateKbps));
        Assert.That(config.GetEffectiveAudioBitrateKbps(), Is.EqualTo(TvGuideConfiguration.MaxAudioBitrateKbps));
    }

    [Test]
    public void EffectiveClosedCaptionLanguage_DefaultsToEnglish()
    {
        var config = new TvGuideConfiguration
        {
            ClosedCaptionLanguage = "   ",
        };

        Assert.That(config.GetEffectiveClosedCaptionLanguage(), Is.EqualTo(TvGuideConfiguration.DefaultClosedCaptionLanguage));
    }

    [Test]
    public void EffectiveOutputDimensions_AreBoundedAndEven()
    {
        var config = new TvGuideConfiguration
        {
            OutputWidth = 101,
            OutputHeight = 9999,
        };

        Assert.That(config.GetEffectiveOutputWidth(), Is.EqualTo(TvGuideConfiguration.MinOutputWidth));
        Assert.That(config.GetEffectiveOutputHeight(), Is.EqualTo(TvGuideConfiguration.MaxOutputHeight));

        config.OutputWidth = 1279;
        config.OutputHeight = 719;
        Assert.That(config.GetEffectiveOutputWidth(), Is.EqualTo(1278));
        Assert.That(config.GetEffectiveOutputHeight(), Is.EqualTo(718));
    }

    [TestCase("libx264", "libx264")]
    [TestCase(" H264_NVENC ", "h264_nvenc")]
    [TestCase("h264_qsv", "h264_qsv")]
    [TestCase("h264_amf", "h264_amf")]
    [TestCase("arbitrary-command", "libx264")]
    public void EffectiveVideoEncoder_UsesAllowList(string configured, string expected)
    {
        var config = new TvGuideConfiguration { VideoEncoder = configured };
        Assert.That(config.GetEffectiveVideoEncoder(), Is.EqualTo(expected));
    }

    [TestCase("libx264", "h264_nvenc", "h264_nvenc")]
    [TestCase("h264_qsv", " H264_NVENC ", "h264_nvenc")]
    [TestCase("h264_qsv", null, "h264_qsv")]
    [TestCase("h264_qsv", "", "h264_qsv")]
    [TestCase("h264_qsv", "arbitrary-command", "h264_qsv")]
    [TestCase(null, null, "libx264")]
    public void ResolveVideoEncoder_PrefersRecognisedDeploymentOverride(
        string? configured,
        string? deploymentOverride,
        string expected)
    {
        Assert.That(
            TvGuideConfiguration.ResolveVideoEncoder(configured, deploymentOverride),
            Is.EqualTo(expected));
    }

    [Test]
    public void NormalizeStableIdentifiers_MigratesAndPreservesCustomChannelIds()
    {
        var config = new TvGuideConfiguration
        {
            CustomChannels = new List<CustomChannelDefinition>
            {
                new() { Name = "Legacy", ItemIds = new List<string>() },
            },
        };

        Assert.That(config.NormalizeStableIdentifiers(), Is.True);
        var migratedId = config.CustomChannels[0].Id;
        Assert.That(Guid.TryParseExact(migratedId, "N", out _), Is.True);

        config.CustomChannels[0].Name = "Renamed";
        Assert.That(config.NormalizeStableIdentifiers(), Is.False);
        Assert.That(config.CustomChannels[0].Id, Is.EqualTo(migratedId));
    }

    [Test]
    public void NormalizeStableIdentifiers_RepairsDuplicateIdsAndCanonicalizesLibraries()
    {
        var duplicateId = Guid.NewGuid();
        var libraryId = Guid.NewGuid();
        var config = new TvGuideConfiguration
        {
            AllowedSourceLibraryIds = new List<string>
            {
                libraryId.ToString("D"),
                libraryId.ToString("N"),
                "invalid",
            },
            CustomChannels = new List<CustomChannelDefinition>
            {
                new() { Id = duplicateId.ToString("D"), Name = "One" },
                new() { Id = duplicateId.ToString("N"), Name = "Two" },
            },
        };

        config.NormalizeStableIdentifiers();

        Assert.That(config.AllowedSourceLibraryIds, Is.EqualTo(new[] { libraryId.ToString("N") }));
        Assert.That(config.CustomChannels.Select(channel => channel.Id).Distinct().Count(), Is.EqualTo(2));
        Assert.That(config.CustomChannels.All(channel => Guid.TryParseExact(channel.Id, "N", out _)), Is.True);
    }

    [Test]
    public void ValidateChannelDefinitions_RejectsDuplicateAndEmptyNames()
    {
        var duplicate = new TvGuideConfiguration
        {
            CustomChannels = new List<CustomChannelDefinition>
            {
                new() { Name = "Movies" },
                new() { Name = " movies " },
            },
        };
        Assert.Throws<ArgumentException>(() => duplicate.ValidateChannelDefinitions());

        var empty = new TvGuideConfiguration
        {
            CustomChannels = new List<CustomChannelDefinition> { new() { Name = " " } },
        };
        Assert.Throws<ArgumentException>(() => empty.ValidateChannelDefinitions());
    }

    [Test]
    public void ScheduleFingerprint_TracksMembershipAndDisplayNames()
    {
        var itemId = Guid.NewGuid().ToString("N");
        var config = new TvGuideConfiguration
        {
            CustomChannels = new List<CustomChannelDefinition>
            {
                new() { Id = Guid.NewGuid().ToString("N"), Name = "Original", ItemIds = new List<string> { itemId } },
            },
        };
        config.NormalizeStableIdentifiers();
        var original = config.ComputeScheduleDefinitionFingerprint();

        config.CustomChannels[0].Name = "Renamed";
        Assert.That(config.ComputeScheduleDefinitionFingerprint(), Is.Not.EqualTo(original));

        var renamed = config.ComputeScheduleDefinitionFingerprint();
        config.CustomChannels[0].ItemIds.Add(Guid.NewGuid().ToString("N"));
        Assert.That(config.ComputeScheduleDefinitionFingerprint(), Is.Not.EqualTo(renamed));
    }

    [Test]
    public void JsonConfiguration_DoesNotExposeStoredOpenAiApiKey()
    {
        var config = new TvGuideConfiguration
        {
            OpenAiApiKey = "secret-value",
        };

        var json = JsonSerializer.Serialize(config);

        Assert.That(json, Does.Not.Contain("secret-value"));
        Assert.That(json, Does.Not.Contain(nameof(TvGuideConfiguration.OpenAiApiKey)));
    }
}
