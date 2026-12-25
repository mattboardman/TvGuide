using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Jellyfin.Plugin.TvGuide.Tests;

[TestFixture]
public class ScheduleGeneratorTest
{
    private static List<BaseItem> CreateTestItems(int count, long runtimeMinutes = 45)
    {
        var items = new List<BaseItem>();
        for (int i = 0; i < count; i++)
        {
            items.Add(new Movie
            {
                Name = $"Movie {i}",
                Id = Guid.NewGuid(),
                RunTimeTicks = TimeSpan.FromMinutes(runtimeMinutes).Ticks,
            });
        }

        return items;
    }

    [Test]
    public void GenerateWeekSchedule_ProducesDeterministicOutput()
    {
        var gen = new ScheduleGenerator();
        var items = CreateTestItems(5);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc); // Monday

        var schedule1 = gen.GenerateWeekSchedule("test_channel", items, weekStart);
        // Clear cache to force regeneration
        var gen2 = new ScheduleGenerator();
        var schedule2 = gen2.GenerateWeekSchedule("test_channel", items, weekStart);

        Assert.That(schedule1.Count, Is.EqualTo(schedule2.Count));
        for (int i = 0; i < schedule1.Count; i++)
        {
            Assert.That(schedule1[i].Item.Name, Is.EqualTo(schedule2[i].Item.Name));
            Assert.That(schedule1[i].StartUtc, Is.EqualTo(schedule2[i].StartUtc));
            Assert.That(schedule1[i].EndUtc, Is.EqualTo(schedule2[i].EndUtc));
        }
    }

    [Test]
    public void GenerateWeekSchedule_CoversFullWeek()
    {
        var gen = new ScheduleGenerator();
        var items = CreateTestItems(3, 60);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        var schedule = gen.GenerateWeekSchedule("test_channel", items, weekStart);

        Assert.That(schedule[0].StartUtc, Is.EqualTo(weekStart));
        Assert.That(schedule[^1].EndUtc, Is.EqualTo(weekStart.AddDays(7)));
    }

    [Test]
    public void GenerateWeekSchedule_SlotsAreContiguous()
    {
        var gen = new ScheduleGenerator();
        var items = CreateTestItems(4, 30);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        var schedule = gen.GenerateWeekSchedule("test_channel", items, weekStart);

        for (int i = 1; i < schedule.Count; i++)
        {
            Assert.That(schedule[i].StartUtc, Is.EqualTo(schedule[i - 1].EndUtc),
                $"Gap between slot {i - 1} and {i}");
        }
    }

    [Test]
    public void GenerateWeekSchedule_DifferentChannelsProduceDifferentSchedules()
    {
        var gen = new ScheduleGenerator();
        var items = CreateTestItems(10);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        var schedule1 = gen.GenerateWeekSchedule("comedy", items, weekStart);
        var gen2 = new ScheduleGenerator();
        var schedule2 = gen2.GenerateWeekSchedule("drama", items, weekStart);

        // At least one slot should have a different item
        bool anyDifferent = false;
        var minCount = Math.Min(schedule1.Count, schedule2.Count);
        for (int i = 0; i < minCount; i++)
        {
            if (schedule1[i].Item.Name != schedule2[i].Item.Name)
            {
                anyDifferent = true;
                break;
            }
        }

        Assert.That(anyDifferent, Is.True, "Different channels should produce different schedules");
    }

    [Test]
    public void GenerateWeekSchedule_EmptyItems_ReturnsEmpty()
    {
        var gen = new ScheduleGenerator();
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        var schedule = gen.GenerateWeekSchedule("test", new List<BaseItem>(), weekStart);

        Assert.That(schedule, Is.Empty);
    }

    [Test]
    public void GenerateWeekSchedule_ItemWithoutRuntime_UsesFallback()
    {
        var gen = new ScheduleGenerator();
        var items = new List<BaseItem>
        {
            new Movie { Name = "No Runtime", Id = Guid.NewGuid(), RunTimeTicks = null },
        };
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        var schedule = gen.GenerateWeekSchedule("test", items, weekStart);

        // Fallback is 30 minutes, so each slot should be 30 min
        Assert.That(schedule[0].EndUtc - schedule[0].StartUtc, Is.EqualTo(TimeSpan.FromMinutes(30)));
    }

    [Test]
    public void GenerateWeekSchedule_AllShortPositiveRuntimesReturnEmpty()
    {
        var generator = new ScheduleGenerator();
        var items = CreateTestItems(2);
        foreach (var item in items)
        {
            item.RunTimeTicks = TimeSpan.FromSeconds(1).Ticks;
        }

        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);
        var schedule = generator.GenerateWeekSchedule("short-media", items, weekStart);
        var upcoming = generator.GetSlotsFromNow("short-media", items, weekStart, 2);

        Assert.That(schedule, Is.Empty);
        Assert.That(upcoming, Is.Empty);
        Assert.Throws<InvalidOperationException>(() =>
            generator.GetCurrentSlot("short-media", items, weekStart));
    }

    [Test]
    public void GenerateWeekSchedule_MixedRuntimesExcludeOnlyShortPositiveItems()
    {
        var generator = new ScheduleGenerator();
        var items = CreateTestItems(2, 45);
        var shortItem = items[0];
        var normalItem = items[1];
        shortItem.RunTimeTicks = TimeSpan.FromSeconds(30).Ticks;
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);
        var queryTime = weekStart.AddMinutes(20);

        var guide = generator.GenerateWeekSchedule("mixed-runtime", items, weekStart);
        var current = generator.GetCurrentSlot("mixed-runtime", items, queryTime);
        var upcoming = generator.GetSlotsFromNow("mixed-runtime", items, queryTime, 2);

        Assert.That(guide.Select(slot => slot.Item.Id), Does.Not.Contain(shortItem.Id));
        Assert.That(guide.Select(slot => slot.Item.Id), Is.All.EqualTo(normalItem.Id));
        Assert.That(current.Slot, Is.EqualTo(guide[0]));
        Assert.That(current.SeekPositionTicks, Is.EqualTo(TimeSpan.FromMinutes(20).Ticks));
        Assert.That(upcoming, Is.EqualTo(guide.Take(2)));
    }

    [Test]
    public void GenerateWeekSchedule_OneMinuteRuntimeHonorsMaximumCardinality()
    {
        var generator = new ScheduleGenerator();
        var items = CreateTestItems(1, 1);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        var schedule = generator.GenerateWeekSchedule("minimum-runtime", items, weekStart);

        Assert.That(schedule, Has.Count.EqualTo(ScheduleGenerator.MaximumSlotsPerWeek));
        Assert.That(schedule[0].EndUtc - schedule[0].StartUtc, Is.EqualTo(TimeSpan.FromMinutes(1)));
        Assert.That(schedule[^1].EndUtc, Is.EqualTo(weekStart.AddDays(7)));
    }

    [Test]
    public void GenerateWeekSchedule_NormalRuntimeIsUnchanged()
    {
        var generator = new ScheduleGenerator();
        var items = CreateTestItems(1, 45);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        var schedule = generator.GenerateWeekSchedule("normal-runtime", items, weekStart);

        Assert.That(schedule[0].EndUtc - schedule[0].StartUtc, Is.EqualTo(TimeSpan.FromMinutes(45)));
    }

    [Test]
    public void GetCurrentSlot_ReturnsCorrectSlotAndSeek()
    {
        var gen = new ScheduleGenerator();
        var items = CreateTestItems(3, 60);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        // 90 minutes into the week = halfway through item 2 (index 1)
        var queryTime = weekStart.AddMinutes(90);
        var (slot, seekTicks) = gen.GetCurrentSlot("test", items, queryTime);

        Assert.That(slot.StartUtc, Is.LessThanOrEqualTo(queryTime));
        Assert.That(slot.EndUtc, Is.GreaterThan(queryTime));
        Assert.That(seekTicks, Is.GreaterThan(0));
        Assert.That(TimeSpan.FromTicks(seekTicks).TotalMinutes, Is.EqualTo(30).Within(1));
    }

    [Test]
    public void GetSlotsFromNow_ReturnsRequestedCount()
    {
        var gen = new ScheduleGenerator();
        var items = CreateTestItems(10, 60);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);
        var queryTime = weekStart.AddHours(2);

        var slots = gen.GetSlotsFromNow("test", items, queryTime, 5);

        Assert.That(slots.Count, Is.EqualTo(5));
        Assert.That(slots[0].StartUtc, Is.LessThanOrEqualTo(queryTime));
        Assert.That(slots[0].EndUtc, Is.GreaterThan(queryTime));
    }

    [Test]
    public void GetSlotsFromNow_CrossesWeekBoundary()
    {
        var gen = new ScheduleGenerator();
        var items = CreateTestItems(2, 60);
        var queryTime = new DateTime(2026, 3, 15, 23, 30, 0, DateTimeKind.Utc);

        var slots = gen.GetSlotsFromNow("test", items, queryTime, 3);

        Assert.That(slots.Count, Is.EqualTo(3));
        Assert.That(slots[0].StartUtc, Is.EqualTo(new DateTime(2026, 3, 15, 23, 0, 0, DateTimeKind.Utc)));
        Assert.That(slots[1].StartUtc, Is.EqualTo(new DateTime(2026, 3, 16, 0, 0, 0, DateTimeKind.Utc)));
        Assert.That(slots[2].StartUtc, Is.EqualTo(new DateTime(2026, 3, 16, 1, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void GetWeekStart_ReturnsMonday()
    {
        // Wednesday March 11 2026
        var wednesday = new DateTime(2026, 3, 11, 14, 30, 0, DateTimeKind.Utc);
        var weekStart = ScheduleGenerator.GetWeekStart(wednesday);

        Assert.That(weekStart, Is.EqualTo(new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc)));
        Assert.That(weekStart.DayOfWeek, Is.EqualTo(DayOfWeek.Monday));
    }

    [Test]
    public void GetWeekStart_MondayReturnsItself()
    {
        var monday = new DateTime(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc);
        var weekStart = ScheduleGenerator.GetWeekStart(monday);

        Assert.That(weekStart, Is.EqualTo(new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void GetWeekStart_SundayReturnsPreviousMonday()
    {
        var sunday = new DateTime(2026, 3, 15, 23, 59, 0, DateTimeKind.Utc);
        var weekStart = ScheduleGenerator.GetWeekStart(sunday);

        Assert.That(weekStart, Is.EqualTo(new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc)));
        Assert.That(weekStart.DayOfWeek, Is.EqualTo(DayOfWeek.Monday));
    }

    [Test]
    public void DeterministicShuffle_HasStableGoldenVector()
    {
        var shuffled = ScheduleGenerator.DeterministicShuffle(
            new[] { "a", "b", "c", "d", "e", "f" },
            0x0123456789ABCDEFL);

        Assert.That(shuffled, Is.EqualTo(new[] { "b", "a", "e", "c", "f", "d" }));
    }

    [Test]
    public void MixedRotationSpacesMoviesAndEpisodesByRuntime()
    {
        var items = CreateTestItems(3, 30);
        items[0].RunTimeTicks = TimeSpan.FromMinutes(120).Ticks;
        for (int i = 0; i < 6; i++)
        {
            items.Add(new Episode { Id = Guid.NewGuid(), RunTimeTicks = TimeSpan.FromMinutes(30).Ticks });
        }

        var slots = new ScheduleGenerator().GetSlotsFromNow(
            "mixed", items, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), items.Count * 2);
        var first = slots.Take(items.Count).ToList();
        Assert.That(first.Select(slot => slot.Item.Id), Is.EquivalentTo(items.Select(item => item.Id)));
        Assert.That(slots.Skip(items.Count).Select(slot => slot.Item.Id), Is.EquivalentTo(first.Select(slot => slot.Item.Id)));
        Assert.That(slots[items.Count].Item.Id, Is.Not.EqualTo(first[^1].Item.Id));

        // Both groups total 180 minutes. Episode progress stays within one
        // episode of the time interval reserved for each movie.
        double movieMinutes = 0;
        int episodesSeen = 0;
        foreach (var slot in first)
        {
            if (slot.Item is Episode)
            {
                episodesSeen++;
                continue;
            }

            var duration = (slot.EndUtc - slot.StartUtc).TotalMinutes;
            Assert.That(episodesSeen * 30, Is.InRange(movieMinutes - 30, movieMinutes + duration + 30));
            movieMinutes += duration;
        }
    }

    [Test]
    public void RotationPlaysEveryItemBeforeRepeatingAcrossWeeks()
    {
        var items = CreateTestItems(13, 1001);
        items.Add(items[0]);
        var monday = DateTime.SpecifyKind(DateTime.MinValue.AddDays(7), DateTimeKind.Utc);
        var generator = new ScheduleGenerator();
        var slots = generator.GetSlotsFromNow("rotation", items, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), 40);
        Assert.That(slots, Has.Count.EqualTo(40));
        for (int i = 0; i + 13 <= slots.Count; i += 13)
        {
            Assert.That(slots.Skip(i).Take(13).Select(slot => slot.Item.Id).Distinct().Count(), Is.EqualTo(13));
        }

        foreach (var slot in slots)
        {
            Assert.That(slot.EndUtc - slot.StartUtc, Is.EqualTo(TimeSpan.FromMinutes(1001)));
        }

        for (int i = 1; i < slots.Count; i++)
        {
            Assert.That(slots[i].StartUtc, Is.EqualTo(slots[i - 1].EndUtc));
        }

        Assert.That(slots.Take(13).Select(s => s.Item.Id), Is.Not.EqualTo(slots.Skip(13).Take(13).Select(s => s.Item.Id)));
        Assert.That(slots[12].Item.Id, Is.Not.EqualTo(slots[13].Item.Id));
        items.Reverse();
        var current = new ScheduleGenerator().GetCurrentSlot("rotation", items, monday);
        Assert.That(current.Slot, Is.EqualTo(slots.Single(s => s.StartUtc <= monday && s.EndUtc > monday)));
    }

    [Test]
    public void GenerateWeekSchedule_ItemFingerprintInvalidatesCachedMembership()
    {
        var generator = new ScheduleGenerator();
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);
        var first = CreateTestItems(2, 60);
        var replacement = new List<BaseItem> { first[0], CreateTestItems(1, 60)[0] };

        generator.GenerateWeekSchedule("changed-items", first, weekStart);
        var updated = generator.GenerateWeekSchedule("changed-items", replacement, weekStart);

        Assert.That(updated.Select(slot => slot.Item.Id), Does.Not.Contain(first[1].Id));
        Assert.That(updated.Select(slot => slot.Item.Id), Does.Contain(replacement[1].Id));
    }

    [Test]
    public void GenerateWeekSchedule_ItemFingerprintRefreshesChangedItemMetadata()
    {
        var generator = new ScheduleGenerator();
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);
        var itemId = Guid.NewGuid();
        var original = new ScheduleMovie
        {
            Id = itemId,
            Name = "Original",
            Path = "/media/original.mkv",
            DateModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            RunTimeTicks = TimeSpan.FromHours(1).Ticks,
        };
        var changed = new ScheduleMovie
        {
            Id = itemId,
            Name = "Changed",
            Path = "/media/changed.mkv",
            DateModified = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            RunTimeTicks = TimeSpan.FromHours(1).Ticks,
        };

        generator.GenerateWeekSchedule("changed-metadata", new List<BaseItem> { original }, weekStart);
        var updated = generator.GenerateWeekSchedule(
            "changed-metadata",
            new List<BaseItem> { changed },
            weekStart);

        Assert.That(updated[0].Item, Is.SameAs(changed));
    }

    private sealed class ScheduleMovie : Movie
    {
        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
            => new[]
            {
                new MediaSourceInfo
                {
                    Id = Id.ToString("N"),
                    Path = Path,
                    RunTimeTicks = RunTimeTicks,
                    MediaStreams = new[]
                    {
                        new MediaStream { Type = MediaStreamType.Video, Index = 0 },
                    },
                },
            };
    }

    [Test]
    public void GenerateWeekSchedule_CacheIsBounded()
    {
        var generator = new ScheduleGenerator();
        var items = CreateTestItems(2, 60);
        var weekStart = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);

        for (int i = 0; i < 80; i++)
        {
            generator.GenerateWeekSchedule($"channel-{i}", items, weekStart);
        }

        Assert.That(generator.CachedScheduleCount, Is.LessThanOrEqualTo(64));
    }

    [Test]
    public void GenerateWeekSchedule_HonorsCancellation()
    {
        var generator = new ScheduleGenerator();
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.Throws<OperationCanceledException>(() => generator.GenerateWeekSchedule(
            "cancelled",
            CreateTestItems(2),
            new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc),
            source.Token));
    }
}

[TestFixture]
public class ChannelManagerTest
{
    [Test]
    public void GenreToChannelId_IsFixedLengthAndRouteSafe()
    {
        var first = ChannelManager.GenreToChannelId("Action/Adventure ? #");
        var second = ChannelManager.GenreToChannelId("Action Adventure ? #");

        Assert.That(first, Does.Match("^tvguide_genre_[a-f0-9]{32}$"));
        Assert.That(second, Does.Match("^tvguide_genre_[a-f0-9]{32}$"));
        Assert.That(first, Is.Not.EqualTo(second));
    }

    [Test]
    public void ChannelIdToGenre_RoundTrips()
    {
        var genres = new List<string> { "Action", "Comedy", "Science Fiction" };

        foreach (var genre in genres)
        {
            var channelId = ChannelManager.GenreToChannelId(genre);
            var resolved = ChannelManager.ChannelIdToGenre(channelId, genres);
            Assert.That(resolved, Is.EqualTo(genre));
        }
    }

    [Test]
    public void ChannelIdToGenre_AcceptsLegacyIdDuringMigration()
    {
        var genres = new List<string> { "Science Fiction" };

        Assert.That(
            ChannelManager.ChannelIdToGenre("tvguide_science_fiction", genres),
            Is.EqualTo("Science Fiction"));
    }

    [Test]
    public void CustomChannelId_DoesNotChangeWhenDisplayNameChanges()
    {
        var definition = new CustomChannelDefinition
        {
            Id = "018f8f6b-7f0d-7eb4-a15e-7f11f2638e21",
            Name = "First Name",
        };
        var first = ChannelManager.CustomChannelToId(definition);

        definition.Name = "Renamed / Channel";

        Assert.That(ChannelManager.CustomChannelToId(definition), Is.EqualTo(first));
        Assert.That(first, Does.Match("^tvguide_custom_[a-f0-9]{32}$"));
    }

    [Test]
    public void CreatePlayableItemsQuery_IsFailClosedAndFiltersUnavailableMedia()
    {
        var libraryId = Guid.NewGuid();
        var query = ChannelManager.CreatePlayableItemsQuery(new[] { libraryId });

        Assert.That(query.TopParentIds, Is.EqualTo(new[] { libraryId }));
        Assert.That(query.IsVirtualItem, Is.False);
        Assert.That(query.IsMissing, Is.False);
        Assert.That(query.IsPlaceHolder, Is.False);
        Assert.That(query.IsUnaired, Is.False);
        Assert.That(query.IncludeItemTypes, Is.EquivalentTo(new[]
        {
            Jellyfin.Data.Enums.BaseItemKind.Movie,
            Jellyfin.Data.Enums.BaseItemKind.Episode,
        }));

        Assert.Throws<ArgumentException>(() => ChannelManager.CreatePlayableItemsQuery(Array.Empty<Guid>()));
    }

    [Test]
    public void IsPlayableItem_RequiresResolvedNonPlaceholderVideoSource()
    {
        var playable = new MediaSourceMovie
        {
            Id = Guid.NewGuid(),
            Sources = new[]
            {
                CreateMediaSource("https://media.example/movie.mkv", VideoType.VideoFile),
            },
        };
        var placeholder = new MediaSourceMovie
        {
            Id = Guid.NewGuid(),
            Sources = new[]
            {
                new MediaSourceInfo
                {
                    Path = "/media/future.mkv",
                    Type = MediaSourceType.Placeholder,
                    MediaStreams = new List<MediaStream>
                    {
                        new() { Type = MediaStreamType.Video },
                    },
                },
            },
        };
        var disc = new MediaSourceMovie
        {
            Id = Guid.NewGuid(),
            Sources = new[]
            {
                CreateMediaSource("/media/disc", VideoType.Dvd),
            },
        };
        var audioOnly = new MediaSourceMovie
        {
            Id = Guid.NewGuid(),
            Sources = new[]
            {
                new MediaSourceInfo
                {
                    Path = "/media/audio-only.mka",
                    MediaStreams = new List<MediaStream>
                    {
                        new() { Type = MediaStreamType.Audio },
                    },
                },
            },
        };

        Assert.That(ChannelManager.IsPlayableItem(playable), Is.True);
        Assert.That(ChannelManager.IsPlayableItem(placeholder), Is.False);
        Assert.That(ChannelManager.IsPlayableItem(disc), Is.True);
        Assert.That(ChannelManager.IsPlayableItem(audioOnly), Is.False);
        Assert.That(ChannelManager.IsPlayableItem(new MediaSourceMovie { Id = Guid.NewGuid() }), Is.False);
    }

    [Test]
    public void ChannelSnapshot_BatchesFiltersDeduplicatesAndInvalidatesOnRevision()
    {
        var libraryId = Guid.NewGuid();
        var physicalFolderId = Guid.NewGuid();
        var movie = new MediaSourceMovie
        {
            Id = Guid.NewGuid(),
            Name = "Movie",
            Genres = new[] { "Drama" },
            Sources = new[] { CreateMediaSource("/media/movie.mkv", VideoType.VideoFile) },
        };
        var seriesId = Guid.NewGuid();
        var episode = new MediaSourceEpisode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            Name = "Episode",
            Genres = new[] { "Drama" },
            Sources = new[] { CreateMediaSource("/media/episode.mkv", VideoType.VideoFile) },
        };
        var custom = new CustomChannelDefinition
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "Favorites",
            ItemIds = new List<string> { movie.Id.ToString("N"), seriesId.ToString("N") },
        };
        var config = new TvGuideConfiguration
        {
            AllowedSourceLibraryIds = new List<string> { libraryId.ToString("N") },
            CustomChannels = new List<CustomChannelDefinition> { custom },
        };
        var library = TestLibraryManagerProxy.Create(
            new BaseItem[] { movie, movie, episode },
            new CollectionFolder
            {
                Id = libraryId,
                PhysicalFolderIds = new[] { physicalFolderId },
            });
        var now = new DateTime(2026, 3, 9, 0, 0, 0, DateTimeKind.Utc);
        var manager = new ChannelManager(
            library.Interface,
            NullLogger<ChannelManager>.Instance,
            () => config,
            () => now);

        var channels = manager.GetChannels();
        var genreItems = manager.ResolveItemsForChannel(ChannelManager.GenreToChannelId("Drama"));
        var customItems = manager.ResolveItemsForChannel(ChannelManager.CustomChannelToId(custom));

        Assert.Multiple(() =>
        {
            Assert.That(library.GetItemListCalls, Is.EqualTo(1));
            Assert.That(library.LastQuery.TopParentIds, Is.EqualTo(new[] { physicalFolderId }));
            Assert.That(channels.Select(channel => channel.Name), Is.EquivalentTo(new[] { "Drama", "Favorites" }));
            Assert.That(genreItems.Select(item => item.Id), Is.EquivalentTo(new[] { movie.Id, episode.Id }));
            Assert.That(customItems.Select(item => item.Id), Is.EquivalentTo(new[] { movie.Id, episode.Id }));
        });

        custom.Name = "Renamed Favorites";
        var renamedChannels = manager.GetChannels();

        Assert.That(library.GetItemListCalls, Is.EqualTo(2));
        Assert.That(renamedChannels.Select(channel => channel.Name), Does.Contain("Renamed Favorites"));
    }

    [Test]
    public void ChannelNumbers_ReserveVisibleOverridesBeforeAssigningAutomaticNumbers()
    {
        var folder = new Folder { Id = Guid.NewGuid() };
        var movie = new MediaSourceMovie
        {
            Id = Guid.NewGuid(),
            Genres = new[] { "Drama", "Comedy", "Action", "Hidden" },
        };
        var custom = new CustomChannelDefinition
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "Favorites",
            ItemIds = new() { movie.Id.ToString("N") },
        };
        var empty = new CustomChannelDefinition { Id = Guid.NewGuid().ToString("N"), Name = "Empty" };
        var config = new TvGuideConfiguration
        {
            AllowedSourceLibraryIds = new() { folder.Id.ToString("N") },
            GenreOverrides = new()
            {
                new() { Genre = "Comedy", DisplayName = "Laughs" },
                new() { Genre = "Hidden", Enabled = false },
            },
            CustomChannels = new() { empty, custom },
        };
        var library = TestLibraryManagerProxy.Create(new BaseItem[] { movie }, folder);
        var manager = new ChannelManager(library.Interface, NullLogger<ChannelManager>.Instance,
            () => config, () => DateTime.UnixEpoch);
        var original = manager.GetChannels();
        Assert.That(original.Select(c => c.Name), Is.EqualTo(new[] { "Action", "Laughs", "Drama", "Favorites" }));
        Assert.That(original.Select(c => c.Number), Is.EqualTo(new[] { "1", "2", "3", "4" }));

        var numbering = new ChannelNumbering { StartingNumber = 125 };
        Assert.That(manager.GetChannels(numbering).Select(c => c.Number), Is.EqualTo(new[] { "125", "126", "127", "128" }));
        numbering.GenreNumbers["Comedy"] = 130;
        numbering.GenreNumbers["Hidden"] = 125;
        numbering.CustomNumbers[empty.Id] = 127;
        numbering.CustomNumbers[custom.Id] = 126;
        var numbered = manager.GetChannels(numbering);
        Assert.That(numbered.Select(c => c.Number), Is.EqualTo(new[] { "125", "130", "127", "126" }));
        Assert.That(numbered.Select(c => c.Id), Is.EqualTo(original.Select(c => c.Id)));
        Assert.That(original.First().Number, Is.EqualTo("1"));
        Assert.That(library.GetItemListCalls, Is.EqualTo(1));

        custom.Name = "Renamed";
        numbering.GenreNumbers.Remove("Comedy");
        numbering.StartingNumber = int.MaxValue;
        var renamed = manager.GetChannels(numbering);
        Assert.That(renamed.Select(c => c.Number), Is.EqualTo(new[] { "2147483647", "2147483648", "2147483649", "126" }));
        Assert.That(renamed.Last().Name, Is.EqualTo("Renamed"));
    }

    [Test]
    public void ChannelSnapshot_EmptySourceAllowListDoesNotScanOrExposeMedia()
    {
        var config = new TvGuideConfiguration();
        var library = TestLibraryManagerProxy.Create(Array.Empty<BaseItem>());
        var manager = new ChannelManager(
            library.Interface,
            NullLogger<ChannelManager>.Instance,
            () => config,
            () => DateTime.UtcNow);

        Assert.That(manager.GetChannels(), Is.Empty);
        Assert.That(manager.ResolveItemsForChannel(ChannelManager.GenreToChannelId("Drama")), Is.Empty);
        Assert.That(library.GetItemListCalls, Is.Zero);
    }

    [Test]
    public void ChannelSnapshot_HonorsCancellationBeforeLibraryScan()
    {
        var config = new TvGuideConfiguration
        {
            AllowedSourceLibraryIds = new List<string> { Guid.NewGuid().ToString("N") },
        };
        var library = TestLibraryManagerProxy.Create(Array.Empty<BaseItem>());
        var manager = new ChannelManager(
            library.Interface,
            NullLogger<ChannelManager>.Instance,
            () => config,
            () => DateTime.UtcNow);
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.Throws<OperationCanceledException>(() => manager.GetChannels(source.Token));
        Assert.That(library.GetItemListCalls, Is.Zero);
    }

    private static MediaSourceInfo CreateMediaSource(string path, VideoType videoType)
        => new()
        {
            Path = path,
            VideoType = videoType,
            MediaStreams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video },
            },
        };

    private sealed class MediaSourceMovie : Movie
    {
        public IReadOnlyList<MediaSourceInfo> Sources { get; init; } = Array.Empty<MediaSourceInfo>();

        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
            => Sources;
    }

    private sealed class MediaSourceEpisode : Episode
    {
        public IReadOnlyList<MediaSourceInfo> Sources { get; init; } = Array.Empty<MediaSourceInfo>();

        public override IReadOnlyList<MediaSourceInfo> GetMediaSources(bool enablePathSubstitution)
            => Sources;
    }
}

public class TestLibraryManagerProxy : DispatchProxy
{
    private IReadOnlyList<BaseItem> _items = Array.Empty<BaseItem>();
    private readonly Dictionary<Guid, BaseItem> _itemsById = new();

    public ILibraryManager Interface { get; private set; } = null!;

    public int GetItemListCalls { get; private set; }

    public InternalItemsQuery LastQuery { get; private set; } = null!;

    public static TestLibraryManagerProxy Create(IReadOnlyList<BaseItem> items, params BaseItem[] itemsById)
    {
        var libraryManager = DispatchProxy.Create<ILibraryManager, TestLibraryManagerProxy>();
        var proxy = (TestLibraryManagerProxy)(object)libraryManager;
        proxy.Interface = libraryManager;
        proxy._items = items;
        foreach (var item in itemsById)
        {
            proxy._itemsById[item.Id] = item;
        }

        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(ILibraryManager.GetItemList)
            && args is { Length: 1 }
            && args[0] is InternalItemsQuery query)
        {
            GetItemListCalls++;
            LastQuery = query;
            return _items;
        }

        if (targetMethod?.Name == nameof(ILibraryManager.GetItemById)
            && args is { Length: 1 }
            && args[0] is Guid id)
        {
            return _itemsById.TryGetValue(id, out var item) ? item : null;
        }

        throw new NotSupportedException($"Unexpected ILibraryManager call: {targetMethod?.Name ?? "<unknown>"}");
    }
}
