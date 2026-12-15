using System.Globalization;

namespace Wirelens.Core.Media;

// Offset/Length describe an HTTP byte range (null = the whole resource), used by EXT-X-BYTERANGE where
// many segments live inside one big file.
/// <summary>A reference to (part of) a resource: a media segment or initialization section.</summary>
internal sealed record SegmentRef(string Url, long? Offset, long? Length, double Duration = 0);

// A variant is one quality level (EXT-X-STREAM-INF) of a master playlist; BANDWIDTH is in bits per second.
// AudioGroup names the EXT-X-MEDIA audio group (rendition set) that this variant is played together with.
internal sealed record HlsVariant(string Url, long Bandwidth, string? Resolution, string? Codecs, string? AudioGroup);

// A rendition (EXT-X-MEDIA) is an alternate track such as a separate audio language, subtitles, or a
// camera angle; such audio is not muxed into the variant's own segments.
internal sealed record HlsRendition(string Url, string Type, string? GroupId, string? Name, string? Language);

internal sealed class HlsPlaylist
{
    public bool IsMaster { get; set; }
    public List<HlsVariant> Variants { get; } = new();
    public List<HlsRendition> Renditions { get; } = new();
    public List<SegmentRef> Segments { get; } = new();
    // EXT-X-MAP: the initialization section (e.g. the fMP4 "moov" header) that must precede the media segments.
    public SegmentRef? Map { get; set; }
    // Sequence number of the first segment; in live playlists it grows as old segments drop off the window,
    // which lets repeated playlist fetches be aligned to each other.
    public long MediaSequence { get; set; }
    // True for VOD / finished playlists (EXT-X-ENDLIST or PLAYLIST-TYPE:VOD); false means a live stream
    // whose playlist keeps growing.
    public bool Ended { get; set; }
    /// <summary>EXT-X-KEY method other than NONE, if any segment is encrypted.</summary>
    public string? EncryptionMethod { get; set; }
    public string? KeyFormat { get; set; }
}

/// <summary>Parses HLS (RFC 8216) master and media playlists.</summary>
internal static class HlsParser
{
    public static HlsPlaylist Parse(string text, string playlistUrl)
    {
        // Playlists may use CRLF or LF; the spec requires the first line to be exactly #EXTM3U (a BOM/blank lines are tolerated here).
        var lines = text.Replace("\r", "").Split('\n');
        int first = Array.FindIndex(lines, l => l.Trim().Length > 0);
        if (first < 0 || !lines[first].Trim().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            throw new FormatException("Not an HLS playlist (missing #EXTM3U).");
        }

        var playlist = new HlsPlaylist();
        // Tags describe the URI line that FOLLOWS them, so their data is held here until that line is reached.
        Dictionary<string, string>? pendingVariant = null;
        double pendingDuration = 0;
        (long Length, long? Offset)? pendingRange = null;
        // For EXT-X-BYTERANGE, an omitted "@offset" means "start right after the previous range of the same
        // resource", so remember where the last range for each URL ended.
        var lastRangeEnd = new Dictionary<string, long>();

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('#'))
            {
                var (tag, value) = SplitTag(line);
                switch (tag)
                {
                    case "#EXT-X-STREAM-INF":
                        pendingVariant = ParseAttributes(value);
                        break;
                    case "#EXT-X-MEDIA":
                        var media = ParseAttributes(value);
                        if (media.TryGetValue("URI", out var mediaUri))
                        {
                            playlist.Renditions.Add(new HlsRendition(MediaUrl.Resolve(playlistUrl, mediaUri),
                                media.GetValueOrDefault("TYPE", ""), media.GetValueOrDefault("GROUP-ID"),
                                media.GetValueOrDefault("NAME"), media.GetValueOrDefault("LANGUAGE")));
                        }

                        break;
                    case "#EXTINF":
                        // "#EXTINF:<seconds>,<title>": only the duration before the comma matters.
                        var durationText = value.Split(',')[0];
                        double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out pendingDuration);
                        break;
                    case "#EXT-X-BYTERANGE":
                        // Applies to the next segment only: "<length>[@<offset>]".
                        pendingRange = ParseByteRange(value);
                        break;
                    case "#EXT-X-MAP":
                        var map = ParseAttributes(value);
                        if (map.TryGetValue("URI", out var mapUri))
                        {
                            var range = map.TryGetValue("BYTERANGE", out var br) ? ParseByteRange(br) : ((long, long?)?)null;
                            playlist.Map ??= new SegmentRef(MediaUrl.Resolve(playlistUrl, mapUri),
                                range is null ? null : range.Value.Item2 ?? 0, range?.Item1);
                        }
                        break;
                    // EXT-X-KEY applies to the segments after it; SESSION-KEY (in a master playlist) announces keys
                    // up front. METHOD other than NONE (AES-128, SAMPLE-AES, ...) means the media is encrypted;
                    // KEYFORMAT identifies the DRM system (the default is a plain key file, others are e.g. FairPlay).
                    case "#EXT-X-KEY":
                    case "#EXT-X-SESSION-KEY":
                        var key = ParseAttributes(value);
                        var method = key.GetValueOrDefault("METHOD", "NONE");
                        if (!string.Equals(method, "NONE", StringComparison.OrdinalIgnoreCase))
                        {
                            playlist.EncryptionMethod = method;
                            playlist.KeyFormat ??= key.GetValueOrDefault("KEYFORMAT");
                        }
                        break;
                    case "#EXT-X-MEDIA-SEQUENCE":
                        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seq);
                        playlist.MediaSequence = seq;
                        break;
                    case "#EXT-X-ENDLIST":
                        playlist.Ended = true;
                        break;
                    case "#EXT-X-PLAYLIST-TYPE":
                        if (value.Trim() == "VOD")
                        {
                            playlist.Ended = true;
                        }

                        break;
                }
                continue;
            }

            // A URI line.
            // (Not a tag: it is either a variant playlist, after STREAM-INF, or a media segment.)
            var url = MediaUrl.Resolve(playlistUrl, line);
            if (pendingVariant is not null)
            {
                long.TryParse(pendingVariant.GetValueOrDefault("BANDWIDTH", "0"), NumberStyles.None, CultureInfo.InvariantCulture, out var bw);
                playlist.Variants.Add(new HlsVariant(url, bw, pendingVariant.GetValueOrDefault("RESOLUTION"),
                    pendingVariant.GetValueOrDefault("CODECS"), pendingVariant.GetValueOrDefault("AUDIO")));
                playlist.IsMaster = true;
                pendingVariant = null;
                continue;
            }

            // With a byte range, many segments can share one URL, differing only in offset/length.
            if (pendingRange is { } r)
            {
                long offset = r.Offset ?? lastRangeEnd.GetValueOrDefault(url);
                playlist.Segments.Add(new SegmentRef(url, offset, r.Length, pendingDuration));
                lastRangeEnd[url] = offset + r.Length;
            }
            else
            {
                playlist.Segments.Add(new SegmentRef(url, null, null, pendingDuration));
            }
            pendingRange = null;
            pendingDuration = 0;
        }

        return playlist;
    }

    private static (string Tag, string Value) SplitTag(string line)
    {
        int colon = line.IndexOf(':');
        return colon < 0 ? (line, "") : (line[..colon], line[(colon + 1)..]);
    }

    private static (long Length, long? Offset) ParseByteRange(string value)
    {
        var parts = value.Trim().Split('@');
        long length = long.Parse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture);
        long? offset = parts.Length > 1 ? long.Parse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture) : null;
        return (length, offset);
    }

    /// <summary>Parses KEY=VALUE,KEY="quoted, value" attribute lists.</summary>
    // Quoted values may contain commas, so a plain Split(',') would break them.
    internal static Dictionary<string, string> ParseAttributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < text.Length)
        {
            int eq = text.IndexOf('=', i);
            if (eq < 0)
            {
                break;
            }

            var key = text[i..eq].Trim().TrimStart(',').Trim();
            i = eq + 1;
            string value;
            if (i < text.Length && text[i] == '"')
            {
                int close = text.IndexOf('"', i + 1);
                if (close < 0)
                {
                    close = text.Length;
                }

                value = text[(i + 1)..close];
                i = close + 1;
                int comma = text.IndexOf(',', i);
                i = comma < 0 ? text.Length : comma + 1;
            }
            else
            {
                int comma = text.IndexOf(',', i);
                int end = comma < 0 ? text.Length : comma;
                value = text[i..end].Trim();
                i = end + 1;
            }
            if (key.Length > 0)
            {
                result[key] = value;
            }
        }
        return result;
    }
}
