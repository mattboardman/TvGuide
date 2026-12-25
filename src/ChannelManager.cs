#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvGuide;

public class ChannelManager
{
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(1);

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ChannelManager> _logger;
    private readonly Func<TvGuideConfiguration> _configurationProvider;
    private readonly Func<DateTime> _utcNow;
    private readonly object _snapshotLock = new();

    private ChannelSnapshot? _snapshot;
    private string? _lastEmptyAllowListRevision;

    public ChannelManager(ILibraryManager libraryManager, ILogger<ChannelManager> logger)
        : this(libraryManager, logger, Plugin.GetCurrentConfiguration, () => DateTime.UtcNow)
    {
    }

    internal ChannelManager(
        ILibraryManager libraryManager,
        ILogger<ChannelManager> logger,
        Func<TvGuideConfiguration> configurationProvider,
        Func<DateTime> utcNow)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _configurationProvider = configurationProvider;
        _utcNow = utcNow;
    }

    public List<string> GetGenres(CancellationToken cancellationToken = default)
        => GetSnapshot(cancellationToken).Genres.ToList();

    public List<BaseItem> GetItemsForGenre(string genre, CancellationToken cancellationToken = default)
    {
        var snapshot = GetSnapshot(cancellationToken);
        return snapshot.ItemsByGenre.TryGetValue(genre, out var items)
            ? items.ToList()
            : new List<BaseItem>();
    }

    public List<BaseItem> GetItemsForCustomChannel(
        CustomChannelDefinition channel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var snapshot = GetSnapshot(cancellationToken);

        if (TryGetCustomChannelId(channel, out var channelId)
            && snapshot.ItemsByChannelId.TryGetValue(channelId, out var items))
        {
            return items.ToList();
        }

        var legacyId = LegacyCustomChannelToId(channel.Name);
        return TryResolveAlias(snapshot, legacyId, out items)
            ? items.ToList()
            : new List<BaseItem>();
    }

    public List<BaseItem> ResolveItemsForChannel(
        string channelId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return new List<BaseItem>();
        }

        var snapshot = GetSnapshot(cancellationToken);
        if (snapshot.ItemsByChannelId.TryGetValue(channelId, out var items)
            || TryResolveAlias(snapshot, channelId, out items))
        {
            return items.ToList();
        }

        return new List<BaseItem>();
    }

    public List<ChannelInfo> GetChannels(CancellationToken cancellationToken = default)
        => GetChannels(Plugin.Instance?.Numbering.Read() ?? new ChannelNumbering(), cancellationToken);

    internal List<ChannelInfo> GetChannels(ChannelNumbering numbering, CancellationToken cancellationToken = default)
    {
        // Only published channels occupy numbers. Reserve every fixed number
        // first, including those of custom channels later in the lineup.
        var channels = GetSnapshot(cancellationToken).Channels;
        var reserved = new HashSet<long>();
        foreach (var channel in channels)
        {
            if (channel.FixedNumber(numbering) is int number) reserved.Add(number);
        }

        // A start at int.MaxValue must not wrap the next automatic number.
        long next = numbering.StartingNumber;
        var result = new List<ChannelInfo>(channels.Count);
        foreach (var channel in channels)
        {
            while (reserved.Contains(next)) next++;
            long number = channel.FixedNumber(numbering) ?? next++;
            result.Add(new ChannelInfo
            {
                Id = channel.Id,
                Name = channel.Name,
                Number = number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ChannelType = ChannelType.TV,
                ChannelGroup = channel.IsCustom ? "TvGuide Custom" : "TvGuide",
                HasImage = true,
                ImagePath = channel.ImagePath,
            });
        }

        return result;
    }

    internal static string DefaultIcon(string? genre = null)
    {
        var directory = Path.GetDirectoryName(typeof(ChannelManager).Assembly.Location)!;
        if (genre is not null)
        {
            var key = string.Concat(genre.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
            if (key.Length is > 0 and <= 64)
            {
                var path = Path.Combine(directory, key + ".png");
                if (File.Exists(path)) return path;
            }
        }

        return Path.Combine(directory, "tvguide-home-tile.png");
    }

    internal static string CustomIconPath(Guid id)
        => Path.Combine(Path.GetDirectoryName(Plugin.Instance!.ConfigurationFilePath)!,
            "TvGuide-channel-icons", id.ToString("N") + ".png");

    internal async Task ApplyCustomIconAsync(CustomChannelDefinition definition, string path, CancellationToken token)
    {
        lock (_snapshotLock)
        {
            _snapshot = null;
        }

        var externalId = CustomChannelToId(definition);
        var channel = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.LiveTvChannel },
        }).OfType<LiveTvChannel>().FirstOrDefault(c =>
            c.ExternalId == externalId && c.ServiceName == TvGuideService.ServiceName);
        if (channel is not null)
        {
            channel.SetImagePath(ImageType.Primary, path);
            await channel.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns a path- and URL-safe identity based on the exact genre value.
    /// </summary>
    public static string GenreToChannelId(string genre)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(genre);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(genre));
        return "tvguide_genre_" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    public static string ChannelIdToGenre(string channelId, List<string> genres)
    {
        foreach (var genre in genres)
        {
            if (string.Equals(GenreToChannelId(genre), channelId, StringComparison.Ordinal)
                || string.Equals(LegacyGenreToChannelId(genre), channelId, StringComparison.Ordinal))
            {
                return genre;
            }
        }

        return string.Empty;
    }

    public static string CustomChannelToId(CustomChannelDefinition channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (!TryGetCustomChannelId(channel, out var channelId))
        {
            throw new ArgumentException("Custom channel does not have a valid persisted ID.", nameof(channel));
        }

        return channelId;
    }

    /// <summary>
    /// Returns the pre-1.1 name-derived ID. It is accepted only as a migration alias and
    /// must never be emitted as a new channel identity.
    /// </summary>
    public static string LegacyCustomChannelToId(string name)
    {
        var normalized = new StringBuilder();
        bool previousWasSeparator = false;
        foreach (var character in (name ?? string.Empty).Trim().ToLowerInvariant())
        {
            if (character is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                normalized.Append(character);
                previousWasSeparator = false;
            }
            else if (!previousWasSeparator && normalized.Length > 0)
            {
                normalized.Append('_');
                previousWasSeparator = true;
            }
        }

        return "tvguide_custom_" + normalized.ToString().TrimEnd('_');
    }

    public static bool IsCustomChannel(string channelId)
        => channelId.StartsWith("tvguide_custom_", StringComparison.Ordinal);

    internal static InternalItemsQuery CreatePlayableItemsQuery(IReadOnlyCollection<Guid> allowedLibraryIds)
    {
        ArgumentNullException.ThrowIfNull(allowedLibraryIds);
        if (allowedLibraryIds.Count == 0)
        {
            throw new ArgumentException(
                "At least one explicitly allowed source library is required.",
                nameof(allowedLibraryIds));
        }

        return new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
            TopParentIds = allowedLibraryIds.ToArray(),
            Recursive = true,
            IsVirtualItem = false,
            IsMissing = false,
            IsPlaceHolder = false,
            IsUnaired = false,
            GroupByPresentationUniqueKey = false,
            EnableTotalRecordCount = false,
            OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) },
        };
    }

    internal static bool IsPlayableItem(BaseItem item)
        => item is Movie or Episode
            && item is Video video
            && !item.IsVirtualItem
            && !item.IsUnaired
            && item.ExtraType is null
            && !video.IsPlaceHolder
            && TvGuideFfmpeg.ResolveMediaSource(item) is { } mediaSource
            && mediaSource.Type != MediaSourceType.Placeholder
            && !string.IsNullOrWhiteSpace(mediaSource.Path)
            && mediaSource.MediaStreams.Any(stream => stream.Type == MediaStreamType.Video);

    // Building the channel snapshot must remain an indexed library operation.
    // Calling GetMediaSources here opens or probes every video in every selected
    // library before Jellyfin can start one channel. Media-source validation is
    // instead performed by the FFmpeg path for the program that is actually
    // about to play.
    private static bool IsSchedulableItem(BaseItem item)
        => item is Movie or Episode
            && item is Video video
            && !item.IsVirtualItem
            && !item.IsUnaired
            && item.ExtraType is null
            && !video.IsPlaceHolder;

    private ChannelSnapshot GetSnapshot(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = _configurationProvider();
        config.NormalizeStableIdentifiers();
        var revision = config.ComputeScheduleDefinitionFingerprint();
        var now = _utcNow();

        lock (_snapshotLock)
        {
            if (_snapshot is not null
                && string.Equals(_snapshot.Revision, revision, StringComparison.Ordinal)
                && _snapshot.ExpiresUtc > now)
            {
                return _snapshot;
            }

            var replacement = BuildSnapshot(config, revision, now, cancellationToken);
            _snapshot = replacement;
            return replacement;
        }
    }

    private ChannelSnapshot BuildSnapshot(
        TvGuideConfiguration config,
        string revision,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var allowedLibraryIds = config.GetAllowedSourceLibraryGuids();
        if (allowedLibraryIds.Count == 0)
        {
            if (!string.Equals(_lastEmptyAllowListRevision, revision, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "TvGuide source-library allow-list is empty; no global channels will be exposed");
                _lastEmptyAllowListRevision = revision;
            }

            return ChannelSnapshot.Empty(revision, now + SnapshotLifetime);
        }

        var topParentIds = ResolveTopParentIds(allowedLibraryIds, cancellationToken);
        if (topParentIds.Count == 0)
        {
            _logger.LogWarning(
                "TvGuide source-library allow-list does not resolve to any physical library folders; no channels will be exposed");
            return ChannelSnapshot.Empty(revision, now + SnapshotLifetime);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var queriedItems = _libraryManager.GetItemList(CreatePlayableItemsQuery(topParentIds));
        cancellationToken.ThrowIfCancellationRequested();

        var playableItems = new List<BaseItem>(queriedItems.Count);
        var seenItemIds = new HashSet<Guid>();
        foreach (var item in queriedItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Id == Guid.Empty || !seenItemIds.Add(item.Id))
            {
                continue;
            }

            try
            {
                if (IsSchedulableItem(item))
                {
                    playableItems.Add(item);
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Skipping TvGuide item {ItemId} because its media sources could not be resolved",
                    item.Id);
            }
        }

        var genreSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in playableItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var genre in item.Genres ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(genre))
                {
                    genreSet.Add(genre);
                }
            }
        }

        var genres = genreSet.ToList();
        genres.Sort((left, right) =>
        {
            int comparison = StringComparer.OrdinalIgnoreCase.Compare(left, right);
            return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left, right);
        });

        var channels = new List<Channel>();
        var itemsByGenre = new Dictionary<string, IReadOnlyList<BaseItem>>(StringComparer.Ordinal);
        var itemsByChannelId = new Dictionary<string, IReadOnlyList<BaseItem>>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguousAliases = new HashSet<string>(StringComparer.Ordinal);

        foreach (var genre in genres)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var genreOverride = config.GenreOverrides.FirstOrDefault(
                item => string.Equals(item.Genre, genre, StringComparison.Ordinal));
            if (genreOverride is not null && !genreOverride.Enabled)
            {
                continue;
            }

            var excludedIds = ParseIds(genreOverride?.ExcludedItemIds);
            var genreItems = new List<BaseItem>();
            foreach (var item in playableItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Genres?.Contains(genre, StringComparer.Ordinal) == true
                    && !IsExcluded(item, excludedIds))
                {
                    genreItems.Add(item);
                }
            }

            if (genreItems.Count == 0)
            {
                continue;
            }

            var channelId = GenreToChannelId(genre);
            if (!itemsByChannelId.TryAdd(channelId, genreItems))
            {
                _logger.LogError(
                    "TvGuide genre ID collision for {Genre}; the duplicate channel was omitted",
                    genre);
                continue;
            }

            itemsByGenre[genre] = genreItems;
            AddMigrationAlias(aliases, ambiguousAliases, LegacyGenreToChannelId(genre), channelId);

            var displayName = !string.IsNullOrWhiteSpace(genreOverride?.DisplayName)
                ? genreOverride.DisplayName
                : genre;
            channels.Add(new Channel(channelId, displayName, DefaultIcon(genre), genre));
        }

        foreach (var custom in config.CustomChannels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(custom.Name) || !custom.Enabled
                || !TryGetCustomChannelId(custom, out var channelId))
            {
                continue;
            }

            var selectedIds = ParseIds(custom.ItemIds);
            var customItems = new List<BaseItem>();
            foreach (var item in playableItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (selectedIds.Contains(item.Id)
                    || item is Episode episode && selectedIds.Contains(episode.SeriesId))
                {
                    customItems.Add(item);
                }
            }

            if (customItems.Count == 0)
            {
                continue;
            }

            if (!itemsByChannelId.TryAdd(channelId, customItems))
            {
                _logger.LogError(
                    "TvGuide custom channel ID collision for {ChannelName}; the duplicate channel was omitted",
                    custom.Name);
                continue;
            }

            AddMigrationAlias(aliases, ambiguousAliases, LegacyCustomChannelToId(custom.Name), channelId);
            var icon = Plugin.Instance is null ? null : CustomIconPath(Guid.Parse(custom.Id));
            channels.Add(new Channel(channelId, custom.Name, File.Exists(icon) ? icon : DefaultIcon(), custom.Id, IsCustom: true));
        }

        foreach (var ambiguousAlias in ambiguousAliases)
        {
            aliases.Remove(ambiguousAlias);
            _logger.LogWarning(
                "Legacy TvGuide channel ID {ChannelId} is ambiguous and will not be resolved; use the new stable ID",
                ambiguousAlias);
        }

        return new ChannelSnapshot(
            revision,
            now + SnapshotLifetime,
            genres,
            channels,
            itemsByGenre,
            itemsByChannelId,
            aliases);
    }

    private IReadOnlyList<Guid> ResolveTopParentIds(
        IReadOnlyCollection<Guid> allowedLibraryIds,
        CancellationToken cancellationToken)
    {
        var topParentIds = new HashSet<Guid>();
        foreach (var allowedLibraryId in allowedLibraryIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (_libraryManager.GetItemById(allowedLibraryId))
            {
                // The configuration page persists VirtualFolderInfo.ItemId, which
                // identifies a CollectionFolder. Jellyfin indexes its media under
                // that collection's physical folder IDs, not the collection ID.
                case CollectionFolder collectionFolder:
                    foreach (var physicalFolderId in collectionFolder.PhysicalFolderIds)
                    {
                        if (physicalFolderId != Guid.Empty)
                        {
                            topParentIds.Add(physicalFolderId);
                        }
                    }

                    break;
                // Retain compatibility with manually written legacy configuration
                // that already contains a physical-folder ID.
                case Folder folder when folder.Id != Guid.Empty:
                    topParentIds.Add(folder.Id);
                    break;
                default:
                    _logger.LogWarning(
                        "TvGuide source library {LibraryId} could not be resolved",
                        allowedLibraryId);
                    break;
            }
        }

        return topParentIds.ToList();
    }

    private static HashSet<Guid> ParseIds(IEnumerable<string>? values)
    {
        var result = new HashSet<Guid>();
        if (values is null)
        {
            return result;
        }

        foreach (var value in values)
        {
            if (Guid.TryParse(value, out var id) && id != Guid.Empty)
            {
                result.Add(id);
            }
        }

        return result;
    }

    private static bool IsExcluded(BaseItem item, HashSet<Guid> excludedIds)
        => excludedIds.Contains(item.Id)
            || item is Episode episode && excludedIds.Contains(episode.SeriesId);

    private static bool TryGetCustomChannelId(CustomChannelDefinition channel, out string channelId)
    {
        if (Guid.TryParse(channel.Id, out var id) && id != Guid.Empty)
        {
            channelId = "tvguide_custom_" + id.ToString("N");
            return true;
        }

        channelId = string.Empty;
        return false;
    }

    private static string LegacyGenreToChannelId(string genre)
        => "tvguide_" + genre.ToLowerInvariant().Replace(" ", "_", StringComparison.Ordinal);

    private static void AddMigrationAlias(
        Dictionary<string, string> aliases,
        HashSet<string> ambiguousAliases,
        string alias,
        string channelId)
    {
        if (ambiguousAliases.Contains(alias))
        {
            return;
        }

        if (aliases.TryGetValue(alias, out var existing)
            && !string.Equals(existing, channelId, StringComparison.Ordinal))
        {
            ambiguousAliases.Add(alias);
            return;
        }

        aliases[alias] = channelId;
    }

    private static bool TryResolveAlias(
        ChannelSnapshot snapshot,
        string channelId,
        out IReadOnlyList<BaseItem> items)
    {
        if (snapshot.Aliases.TryGetValue(channelId, out var stableId)
            && snapshot.ItemsByChannelId.TryGetValue(stableId, out items!))
        {
            return true;
        }

        items = Array.Empty<BaseItem>();
        return false;
    }

    private sealed record Channel(string Id, string Name, string ImagePath, string Key, bool IsCustom = false)
    {
        public int? FixedNumber(ChannelNumbering numbering)
        {
            var numbers = IsCustom ? numbering.CustomNumbers : numbering.GenreNumbers;
            return numbers.TryGetValue(Key, out var number) ? number : null;
        }
    }

    private sealed record ChannelSnapshot(
        string Revision,
        DateTime ExpiresUtc,
        IReadOnlyList<string> Genres,
        IReadOnlyList<Channel> Channels,
        IReadOnlyDictionary<string, IReadOnlyList<BaseItem>> ItemsByGenre,
        IReadOnlyDictionary<string, IReadOnlyList<BaseItem>> ItemsByChannelId,
        IReadOnlyDictionary<string, string> Aliases)
    {
        public static ChannelSnapshot Empty(string revision, DateTime expiresUtc)
            => new(
                revision,
                expiresUtc,
                Array.Empty<string>(),
                Array.Empty<Channel>(),
                new Dictionary<string, IReadOnlyList<BaseItem>>(StringComparer.Ordinal),
                new Dictionary<string, IReadOnlyList<BaseItem>>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal));
    }
}
