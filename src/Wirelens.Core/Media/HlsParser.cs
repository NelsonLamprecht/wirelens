using System.Globalization;

namespace Wirelens.Core.Media;

/// <summary>A reference to (part of) a resource: a media segment or initialization section.</summary>
internal sealed record SegmentRef(string Url, long? Offset, long? Length, double Duration = 0);

internal sealed record HlsVariant(string Url, long Bandwidth, string? Resolution, string? Codecs, string? AudioGroup);

internal sealed record HlsRendition(string Url, string Type, string? GroupId, string? Name, string? Language);

internal sealed class HlsPlaylist
{
    public bool IsMaster { get; set; }
    public List<HlsVariant> Variants { get; } = new();
    public List<HlsRendition> Renditions { get; } = new();
    public List<SegmentRef> Segments { get; } = new();
    public SegmentRef? Map { get; set; }
    public long MediaSequence { get; set; }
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
        var lines = text.Replace("\r", "").Split('\n');
        int first = Array.FindIndex(lines, l => l.Trim().Length > 0);
        if (first < 0 || !lines[first].Trim().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            throw new FormatException("Not an HLS playlist (missing #EXTM3U).");
        }

        var playlist = new HlsPlaylist();
        Dictionary<string, string>? pendingVariant = null;
        double pendingDuration = 0;
        (long Length, long? Offset)? pendingRange = null;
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
                        var durationText = value.Split(',')[0];
                        double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out pendingDuration);
                        break;
                    case "#EXT-X-BYTERANGE":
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
