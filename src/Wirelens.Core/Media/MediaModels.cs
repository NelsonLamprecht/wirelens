namespace Wirelens.Core.Media;

public enum MediaFormat
{
    /// <summary>HTTP Live Streaming (.m3u8 playlist + segments).</summary>
    Hls,
    /// <summary>MPEG-DASH (.mpd manifest + segments).</summary>
    Dash,
    /// <summary>YouTube's SABR protocol (segments wrapped in UMP responses).</summary>
    Sabr,
    /// <summary>A single media file, possibly fetched in byte ranges.</summary>
    File,
}

public enum MediaTrackKind
{
    /// <summary>Video and audio in one stream.</summary>
    Muxed,
    Video,
    Audio,
}

public sealed class MediaOptions
{
    /// <summary>Stop saving new media pieces once the cache reaches this size.</summary>
    public long MaxCacheBytes { get; set; } = 8L * 1024 * 1024 * 1024;

    /// <summary>Bytes of each media response still kept in memory for the traffic inspector.</summary>
    public int InspectorBytes { get; set; } = 256 * 1024;
}

public sealed record MediaTrackInfo(
    string Key,
    MediaTrackKind Kind,
    string Label,
    long Bandwidth,
    int CapturedSegments,
    int? TotalSegments,
    /// <summary>0–1, or null when the total size isn't known.</summary>
    double? Coverage,
    long CapturedBytes,
    bool IsAutoSelected);

public sealed record MediaItemInfo(
    int Id,
    MediaFormat Format,
    string Title,
    string Host,
    string SourceUrl,
    string? PageUrl,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastUpdated,
    bool IsProtected,
    string? ProtectionNote,
    bool IsLive,
    string? UnsupportedReason,
    IReadOnlyList<MediaTrackInfo> Tracks,
    long CapturedBytes,
    double? Coverage,
    string? ThumbnailPath,
    bool CanExport,
    string Summary,
    string Status);

public sealed record MediaExportRequest(
    string OutputFolder,
    string? FfmpegPath,
    string? VideoTrackKey = null,
    string? AudioTrackKey = null,
    string? FileName = null);

public sealed record MediaExportResult(bool Success, string? OutputPath, IReadOnlyList<string> Files, string Message);
