#nullable enable

namespace Jellyfin.Plugin.TvGuide;

/// <summary>
/// Binds an advertised media source to the transport contract used when it is opened.
/// </summary>
internal enum TvGuidePlaybackMode
{
    /// <summary>
    /// The normal progressive HLS source when native HLS captions are disabled.
    /// </summary>
    Progressive,

    /// <summary>
    /// Direct-play-only HLS with a native WebVTT rendition.
    /// </summary>
    DirectWithCaptions,

    /// <summary>
    /// Subtitle-free HLS that Jellyfin may transcode safely.
    /// </summary>
    TranscodeWithoutCaptions,
}

public enum TvGuideSubtitleMode
{
    Disabled,
    HlsWebVtt,
}
