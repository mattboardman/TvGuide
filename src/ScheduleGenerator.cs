#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;

namespace Jellyfin.Plugin.TvGuide;

public record ScheduleSlot(BaseItem Item, DateTime StartUtc, DateTime EndUtc);

public class ScheduleGenerator
{
    private const int MaxCachedSchedules = 64;
    internal const int MaximumSlotsPerWeek = 10_080;
    private static readonly TimeSpan FallbackDuration = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MinimumScheduledRuntime = TimeSpan.FromMinutes(1);

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private long _accessSequence;

    internal int CachedScheduleCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _cache.Count;
            }
        }
    }

    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _cache.Clear();
        }
    }

    public List<ScheduleSlot> GenerateWeekSchedule(
        string channelId,
        List<BaseItem> items,
        DateTime weekStart,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (items.Count == 0)
        {
            return new List<ScheduleSlot>();
        }

        // Scheduling a source for longer than its real runtime leaves live clients
        // frozen after FFmpeg reaches EOF. Exclude implausibly short, positive
        // runtimes instead; only absent/nonpositive metadata receives a fallback.
        var candidates = BuildScheduleCandidates(items, cancellationToken);
        if (candidates.Count == 0)
        {
            return new List<ScheduleSlot>();
        }

        var config = Plugin.GetCurrentConfiguration();
        var itemFingerprint = ComputeItemFingerprint(items, cancellationToken);
        var cacheKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{config.ScheduleEpoch}:{config.ScheduleRevision}:{weekStart:O}:{channelId}:{itemFingerprint}");
        if (TryGetCached(cacheKey, out var cached))
        {
            return cached;
        }

        candidates.Sort((left, right) => left.Item.Id.CompareTo(right.Item.Id));
        var seed = ComputeSeed(channelId, config.ScheduleEpoch);
        Int128 cycleTicks = 0;
        foreach (var candidate in candidates)
        {
            cycleTicks += candidate.Duration.Ticks;
        }

        // Each pass lasts exactly cycleTicks regardless of its shuffle. This
        // lets a guide request jump straight to the pass containing Monday.
        long cycle = (long)(weekStart.Ticks / cycleTicks);
        List<ScheduleCandidate> Draw(long pass)
        {
            long passSeed = unchecked(seed + pass);
            var shuffled = DeterministicShuffle(candidates, passSeed);
            return InterleaveByAirtime(shuffled, passSeed);
        }

        // Two titles have only one repeat-free circular order.
        var rotation = Draw(candidates.Count <= 2 ? 0 : cycle);
        if (candidates.Count > 2 && cycle > 0)
        {
            JoinRotations(Draw(cycle - 1), rotation);
        }

        long offset = (long)(weekStart.Ticks % cycleTicks);
        int index = 0;
        while (offset >= rotation[index].Duration.Ticks)
        {
            offset -= rotation[index++].Duration.Ticks;
        }

        var cursor = weekStart.AddTicks(-offset);
        var weekEnd = weekStart.AddDays(7);
        var schedule = new List<ScheduleSlot>();
        while (cursor < weekEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = rotation[index];
            var end = cursor.AddTicks(Math.Min(candidate.Duration.Ticks, DateTime.MaxValue.Ticks - cursor.Ticks));
            schedule.Add(new ScheduleSlot(candidate.Item, cursor, end));
            cursor = end;
            index++;
            if (index == rotation.Count && cursor < weekEnd)
            {
                index = 0;
                if (rotation.Count > 2)
                {
                    var next = Draw(++cycle);
                    JoinRotations(rotation, next);
                    rotation = next;
                }
            }
        }

        AddCached(cacheKey, schedule);
        return schedule;
    }

    public (ScheduleSlot Slot, long SeekPositionTicks) GetCurrentSlot(
        string channelId,
        List<BaseItem> items,
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        var weekStart = GetWeekStart(utcNow);
        var schedule = GenerateWeekSchedule(channelId, items, weekStart, cancellationToken);

        foreach (var slot in schedule)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (utcNow >= slot.StartUtc && utcNow < slot.EndUtc)
            {
                var seekTicks = (utcNow - slot.StartUtc).Ticks;
                return (slot, seekTicks);
            }
        }

        if (schedule.Count == 0)
        {
            throw new InvalidOperationException($"No scheduled items are available for channel '{channelId}'.");
        }

        // Fallback to the first slot if the caller supplied a non-UTC/out-of-range time.
        return (schedule[0], 0);
    }

    public List<ScheduleSlot> GetSlotsFromNow(
        string channelId,
        List<BaseItem> items,
        DateTime utcNow,
        int count,
        CancellationToken cancellationToken = default)
    {
        var result = new List<ScheduleSlot>();
        if (items.Count == 0 || count <= 0)
        {
            return result;
        }

        var weekStart = GetWeekStart(utcNow);
        var cursor = utcNow;

        while (result.Count < count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var schedule = GenerateWeekSchedule(channelId, items, weekStart, cancellationToken);
            if (schedule.Count == 0)
            {
                return result;
            }

            bool found = false;

            foreach (var slot in schedule)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!found && cursor >= slot.StartUtc && cursor < slot.EndUtc)
                {
                    found = true;
                }

                if (!found)
                {
                    continue;
                }

                result.Add(slot);
                if (result.Count >= count)
                {
                    break;
                }
            }

            if (result.Count >= count)
            {
                break;
            }

            cursor = result[^1].EndUtc;
            weekStart = GetWeekStart(cursor);
        }

        return result;
    }

    private static void JoinRotations(List<ScheduleCandidate> previous, List<ScheduleCandidate> next)
    {
        var last = previous[^1].Item;
        bool lastWasMovie = last is Movie;
        // Favor a type change when a run would continue across the seam.
        // Keep the final title fixed so random access can reproduce the seam
        // using just the previous raw draw, without replaying earlier passes.
        bool continuesRun = (next[0].Item is Movie) == lastWasMovie;
        if (continuesRun)
        {
            int opposite = next.FindIndex(1, next.Count - 2, c => (c.Item is Movie) != lastWasMovie);
            if (opposite >= 0)
            {
                (next[0], next[opposite]) = (next[opposite], next[0]);
            }
        }

        if (next[0].Item.Id == last.Id)
        {
            (next[0], next[1]) = (next[1], next[0]);
        }
    }

    private static List<ScheduleCandidate> InterleaveByAirtime(List<ScheduleCandidate> shuffled, long seed)
    {
        var movieTicks = shuffled.Where(c => c.Item is Movie).Sum(c => (decimal)c.Duration.Ticks);
        var episodeTicks = shuffled.Where(c => c.Item is not Movie).Sum(c => (decimal)c.Duration.Ticks);
        if (movieTicks == 0 || episodeTicks == 0)
        {
            return shuffled;
        }

        // Place each program at a seeded point within its share of its group's timeline.
        // Sorting these positions merges the two shuffled groups in airtime order.
        var random = new SplitMix64(unchecked((ulong)seed ^ 0xC6BC279692B5CC83UL));
        decimal moviesElapsed = 0;
        decimal episodesElapsed = 0;
        var positioned = new List<(decimal Position, ScheduleCandidate Candidate)>(shuffled.Count);
        foreach (var candidate in shuffled)
        {
            decimal duration = candidate.Duration.Ticks;
            decimal withinSlot = duration * ((random.NextInt32(901) + 50) / 1000m);
            decimal position;
            if (candidate.Item is Movie)
            {
                position = (moviesElapsed + withinSlot) / movieTicks;
                moviesElapsed += duration;
            }
            else
            {
                position = (episodesElapsed + withinSlot) / episodeTicks;
                episodesElapsed += duration;
            }

            positioned.Add((position, candidate));
        }

        return positioned.OrderBy(entry => entry.Position).Select(entry => entry.Candidate).ToList();
    }

    private static List<ScheduleCandidate> BuildScheduleCandidates(
        IReadOnlyList<BaseItem> items,
        CancellationToken cancellationToken)
    {
        var candidates = new List<ScheduleCandidate>(items.Count);
        var seen = new HashSet<Guid>();
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // RuntimeTicks is indexed Jellyfin metadata. Resolving a media
            // source here would probe every eligible item merely to construct
            // the virtual schedule, delaying live playback by tens of seconds
            // for large libraries. The encoder resolves the selected item's
            // concrete media source immediately before it starts FFmpeg.
            var runtimeTicks = item.RunTimeTicks;
            if (runtimeTicks is > 0 && runtimeTicks.Value < MinimumScheduledRuntime.Ticks)
            {
                continue;
            }

            var duration = runtimeTicks is > 0
                ? TimeSpan.FromTicks(runtimeTicks.Value)
                : FallbackDuration;
            if (seen.Add(item.Id))
            {
                candidates.Add(new ScheduleCandidate(item, duration));
            }
        }

        return candidates;
    }

    public static DateTime GetWeekStart(DateTime utc)
    {
        // Monday 00:00:00 UTC of the current ISO week.
        int difference = ((int)utc.DayOfWeek - 1 + 7) % 7;
        return utc.Date.AddDays(-difference);
    }

    private static long ComputeSeed(string channelId, int epoch)
    {
        var input = string.Create(
            CultureInfo.InvariantCulture,
            $"{channelId}:{epoch}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return BinaryPrimitives.ReadInt64LittleEndian(hash);
    }

    /// <summary>
    /// Fisher-Yates shuffle driven by the explicitly specified SplitMix64 generator.
    /// This is a persisted schedule contract and must not be replaced with System.Random.
    /// </summary>
    internal static List<T> DeterministicShuffle<T>(IReadOnlyList<T> source, long seed)
    {
        var random = new SplitMix64(unchecked((ulong)seed));
        var list = new List<T>(source);
        for (int i = list.Count - 1; i > 0; i--)
        {
            int swapIndex = random.NextInt32(i + 1);
            (list[i], list[swapIndex]) = (list[swapIndex], list[i]);
        }

        return list;
    }

    internal static string ComputeItemFingerprint(
        IReadOnlyList<BaseItem> items,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder(items.Count * 48);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Keep the snapshot comparison metadata-only. Media-source
            // resolution can open a backing file and must not be performed for
            // every item whenever the schedule is queried.
            var path = item.Path ?? string.Empty;
            var runtimeTicks = item.RunTimeTicks.GetValueOrDefault();
            builder.Append(item.Id.ToString("N"))
                .Append(':')
                .Append(runtimeTicks.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(item.DateModified.Ticks.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(path.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(path)
                .Append(';');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 16));
    }

    private bool TryGetCached(string key, out List<ScheduleSlot> schedule)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var entry))
            {
                entry.LastAccess = ++_accessSequence;
                schedule = entry.Schedule;
                return true;
            }
        }

        schedule = null!;
        return false;
    }

    private void AddCached(string key, List<ScheduleSlot> schedule)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var existing))
            {
                existing.LastAccess = ++_accessSequence;
                return;
            }

            if (_cache.Count >= MaxCachedSchedules)
            {
                string? oldestKey = null;
                long oldestAccess = long.MaxValue;
                foreach (var pair in _cache)
                {
                    if (pair.Value.LastAccess < oldestAccess)
                    {
                        oldestKey = pair.Key;
                        oldestAccess = pair.Value.LastAccess;
                    }
                }

                if (oldestKey is not null)
                {
                    _cache.Remove(oldestKey);
                }
            }

            _cache[key] = new CacheEntry(schedule, ++_accessSequence);
        }
    }

    private sealed class CacheEntry
    {
        public CacheEntry(List<ScheduleSlot> schedule, long lastAccess)
        {
            Schedule = schedule;
            LastAccess = lastAccess;
        }

        public List<ScheduleSlot> Schedule { get; }

        public long LastAccess { get; set; }
    }

    private sealed record ScheduleCandidate(BaseItem Item, TimeSpan Duration);

    /// <summary>
    /// SplitMix64 as specified by Steele, Lea, and Flood. The constants and unsigned
    /// overflow behavior are part of TvGuide's deterministic schedule format.
    /// </summary>
    private struct SplitMix64
    {
        private ulong _state;

        public SplitMix64(ulong seed)
        {
            _state = seed;
        }

        public int NextInt32(int exclusiveMaximum)
        {
            if (exclusiveMaximum <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(exclusiveMaximum));
            }

            return (int)(NextUInt64() % (uint)exclusiveMaximum);
        }

        private ulong NextUInt64()
        {
            _state = unchecked(_state + 0x9E3779B97F4A7C15UL);
            ulong value = _state;
            value = unchecked((value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL);
            value = unchecked((value ^ (value >> 27)) * 0x94D049BB133111EBUL);
            return value ^ (value >> 31);
        }
    }
}
