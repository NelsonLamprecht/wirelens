namespace Wirelens.Core.Media;

internal enum MediaRole { None, HlsPlaylist, DashManifest, Piece, Sabr }

/// <summary>Decides from URL and headers whether a response is part of a video or audio stream.</summary>
internal static class MediaClassifier
{
    private static readonly HashSet<string> s_pieceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".m2ts", ".m4s", ".mp4", ".m4v", ".m4a", ".mov", ".webm", ".mkv", ".mp3", ".aac",
        ".cmfv", ".cmfa", ".ogg", ".oga", ".opus", ".flac", ".wav", ".mpg", ".mpeg", ".3gp", ".fmp4",
    };

    private static readonly HashSet<string> s_progressiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".m4a", ".mov", ".webm", ".mkv", ".mp3", ".ogg", ".oga", ".opus", ".flac",
        ".wav", ".mpg", ".mpeg", ".3gp",
    };

    private static readonly HashSet<string> s_segmentOnlyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".m2ts", ".m4s", ".cmfv", ".cmfa", ".aac", ".fmp4",
    };

    public static MediaRole Classify(Session session)
    {
        // 200 = whole resource, 206 = Partial Content (a byte-range response, as used by video players to seek).
        if (session.StatusCode is not (200 or 206))
        {
            return MediaRole.None;
        }

        var media = BodyFormatter.MediaType(session.ResponseContentType) ?? "";
        var ext = Extension(session.Url);

        // HLS playlists are served under several MIME types (and the extension is the more reliable hint).
        if (media is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "audio/mpegurl" or "audio/x-mpegurl" ||
            ext == ".m3u8")
        {
            return MediaRole.HlsPlaylist;
        }

        if (media == "application/dash+xml" || ext == ".mpd")
        {
            return MediaRole.DashManifest;
        }

        if (media == "application/vnd.yt-ump")
        {
            return MediaRole.Sabr;
        }

        if (media.StartsWith("video/", StringComparison.Ordinal) || media.StartsWith("audio/", StringComparison.Ordinal) ||
            media is "application/mp4" or "application/x-mpegts")
        {
            return MediaRole.Piece;
        }

        // Segment servers often label media as generic binary (or send no type), so fall back to the extension.
        if (media is "" or "application/octet-stream" or "binary/octet-stream" or "application/binary" &&
            s_pieceExtensions.Contains(ext))
        {
            return MediaRole.Piece;
        }

        return MediaRole.None;
    }

    /// <summary>True if a piece that doesn't belong to any manifest should be treated as a standalone media file.</summary>
    public static bool LooksLikeStandaloneFile(string url, string? contentType)
    {
        // Extensions that only make sense as stream fragments (MPEG-TS, CMAF/fMP4 segments, raw ADTS AAC)
        // are never saved as a standalone file; progressive formats like .mp4 or .mp3 usually are playable as is.
        var ext = Extension(url);
        var media = BodyFormatter.MediaType(contentType) ?? "";
        if (s_segmentOnlyExtensions.Contains(ext) || media is "video/mp2t" or "video/iso.segment" or "audio/aac")
        {
            return false;
        }

        return s_progressiveExtensions.Contains(ext) ||
               media is "video/mp4" or "video/webm" or "video/quicktime" or "video/x-matroska" or "video/ogg" or
                   "audio/mpeg" or "audio/mp4" or "audio/ogg" or "audio/webm" or "audio/wav" or "audio/flac" or "audio/x-m4a";
    }

    public static string Extension(string url)
    {
        // Use the parsed path so query strings ("seg.ts?token=1") don't hide the extension.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        return Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
    }
}

internal static class MediaUrl
{
    /// <summary>Canonical absolute form (no fragment) so URLs from manifests and requests compare equal.</summary>
    public static string Normalize(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        // AbsoluteUri lower-cases the scheme/host, removes default ports and escapes consistently, so
        // equivalent spellings of the same URL compare equal (used as dictionary keys).
        var s = uri.AbsoluteUri;
        int hash = s.IndexOf('#');
        return hash >= 0 ? s[..hash] : s;
    }

    public static string Resolve(string baseUrl, string relative)
    {
        // Resolves per RFC 3986: handles "../seg.ts", "/abs/path", "//host/p", and absolute URLs.
        relative = relative.Trim();
        if (Uri.TryCreate(new Uri(baseUrl), relative, out var resolved))
        {
            return Normalize(resolved.AbsoluteUri);
        }

        return relative;
    }
}
