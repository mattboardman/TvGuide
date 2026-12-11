#nullable enable

using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.TvGuide;

/// <summary>
/// Holds the short-lived capabilities Jellyfin returns in a live-TV media source's
/// open token. These capabilities authorize only the transition from an advertised
/// media source to an opened TvGuide stream; HLS sessions use a separate capability.
/// </summary>
internal sealed class TvGuideOpenTokenRegistry
{
    internal const int MaximumPendingTokens = 2048;
    internal static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(2);

    private readonly object _sync = new();
    private readonly Dictionary<string, OpenToken> _tokens = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _utcNow;
    private long _sequence;

    public TvGuideOpenTokenRegistry()
        : this(() => DateTime.UtcNow)
    {
    }

    internal TvGuideOpenTokenRegistry(Func<DateTime> utcNow)
    {
        ArgumentNullException.ThrowIfNull(utcNow);
        _utcNow = utcNow;
    }

    internal int PendingCount
    {
        get
        {
            lock (_sync)
            {
                RemoveExpired(_utcNow());
                return _tokens.Count;
            }
        }
    }

    public string Issue(string channelId)
        => IssueCore(channelId, mediaSourceId: null, TvGuidePlaybackMode.Progressive);

    /// <summary>
    /// Issues a capability bound to both the TvGuide channel and the stable media
    /// source identity advertised to the client.
    /// </summary>
    public string Issue(string channelId, string mediaSourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaSourceId);
        return IssueCore(channelId, mediaSourceId, TvGuidePlaybackMode.Progressive);
    }

    public string Issue(
        string channelId,
        string mediaSourceId,
        TvGuidePlaybackMode playbackMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaSourceId);
        return IssueCore(channelId, mediaSourceId, playbackMode);
    }

    private string IssueCore(
        string channelId,
        string? mediaSourceId,
        TvGuidePlaybackMode playbackMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        var now = _utcNow();

        lock (_sync)
        {
            RemoveExpired(now);
            while (_tokens.Count >= MaximumPendingTokens)
            {
                EvictOldest();
            }

            string token;
            do
            {
                token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            }
            while (_tokens.ContainsKey(token));

            _tokens.Add(
                token,
                new OpenToken(
                    channelId,
                    mediaSourceId ?? token,
                    playbackMode,
                    now + TokenLifetime,
                    ++_sequence));
            return token;
        }
    }

    /// <summary>
    /// Atomically consumes a capability. A channel mismatch also consumes the token,
    /// so a capability can authorize at most one open attempt.
    /// </summary>
    public bool TryConsume(string? token, string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return false;
        }

        return TryConsume(token, out var boundChannelId)
            && string.Equals(boundChannelId, channelId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Atomically consumes a capability and returns the channel it authorizes.
    /// This supports Jellyfin's generic media-source provider contract, whose open
    /// callback receives the capability but not the original item.
    /// </summary>
    public bool TryConsume(string? token, out string channelId)
        => TryConsume(token, out channelId, out _);

    /// <summary>
    /// Atomically consumes a capability and returns both identities needed to
    /// create the opened source. Keeping the media-source identity stable lets a
    /// client safely request new playback information for an already selected
    /// source while the live-stream identity remains generation-unique.
    /// </summary>
    public bool TryConsume(string? token, out string channelId, out string mediaSourceId)
        => TryConsume(token, out channelId, out mediaSourceId, out _);

    /// <summary>
    /// Atomically consumes a capability and returns the exact playback contract
    /// advertised with it.
    /// </summary>
    public bool TryConsume(
        string? token,
        out string channelId,
        out string mediaSourceId,
        out TvGuidePlaybackMode playbackMode)
    {
        channelId = string.Empty;
        mediaSourceId = string.Empty;
        playbackMode = TvGuidePlaybackMode.Progressive;
        if (!HlsManager.IsOpaqueStreamId(token))
        {
            return false;
        }

        var now = _utcNow();
        lock (_sync)
        {
            RemoveExpired(now);
            if (!_tokens.Remove(token!, out var entry) || entry.ExpiresUtc <= now)
            {
                return false;
            }

            channelId = entry.ChannelId;
            mediaSourceId = entry.MediaSourceId;
            playbackMode = entry.PlaybackMode;
            return true;
        }
    }

    private void RemoveExpired(DateTime now)
    {
        List<string>? expired = null;
        foreach (var entry in _tokens)
        {
            if (entry.Value.ExpiresUtc <= now)
            {
                expired ??= new List<string>();
                expired.Add(entry.Key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var token in expired)
        {
            _tokens.Remove(token);
        }
    }

    private void EvictOldest()
    {
        string? oldestToken = null;
        long oldestSequence = long.MaxValue;
        foreach (var entry in _tokens)
        {
            if (entry.Value.Sequence < oldestSequence)
            {
                oldestToken = entry.Key;
                oldestSequence = entry.Value.Sequence;
            }
        }

        if (oldestToken is not null)
        {
            _tokens.Remove(oldestToken);
        }
    }

    private sealed record OpenToken(
        string ChannelId,
        string MediaSourceId,
        TvGuidePlaybackMode PlaybackMode,
        DateTime ExpiresUtc,
        long Sequence);
}
