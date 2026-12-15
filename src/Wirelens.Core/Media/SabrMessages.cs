using System.Text;

namespace Wirelens.Core.Media;

/// <summary>The UMP part types wirelens uses. The other types carry instructions for the player and are skipped.</summary>
internal static class UmpPartType
{
    /// <summary>Announces a segment: which video, format and position it belongs to, and a short id for it.</summary>
    public const int MediaHeader = 20;
    /// <summary>One byte with the id from the header, then segment bytes.</summary>
    public const int Media = 21;
    /// <summary>One byte with the id: the segment is complete.</summary>
    public const int MediaEnd = 22;
    /// <summary>Only present for live streams (and recordings of them that are still being processed).</summary>
    public const int LiveMetadata = 31;
    /// <summary>Describes a format: MIME type, codecs, duration and number of segments.</summary>
    public const int FormatInitialization = 42;
}

/// <summary>
/// Minimal reader for protobuf messages, the encoding of the small control parts. A message is a sequence of
/// [tag][value]; the tag holds the field number and the wire type, which says how to read (or skip) the value.
/// </summary>
internal ref struct ProtoReader(ReadOnlySpan<byte> data)
{
    private ReadOnlySpan<byte> _rest = data;

    public int Field { get; private set; }
    /// <summary>Value of a number field; 0 for other fields.</summary>
    public long Number { get; private set; }
    /// <summary>Value of a string, bytes or nested message field; empty for other fields.</summary>
    public ReadOnlySpan<byte> Bytes { get; private set; }

    public readonly string Text => Encoding.UTF8.GetString(Bytes);

    /// <summary>Moves to the next field; false at the end of the message.</summary>
    /// <exception cref="InvalidDataException">The message is malformed.</exception>
    public bool Read()
    {
        if (_rest.IsEmpty)
        {
            return false;
        }

        ulong tag = ReadVarint();
        Field = (int)(tag >> 3);
        Number = 0;
        Bytes = default;
        switch (tag & 7)
        {
            case 0:
                Number = (long)ReadVarint();
                break;
            case 1:
                Take(8); // fixed 64-bit: not used by the fields we need
                break;
            case 2:
                Bytes = Take(ReadVarint());
                break;
            case 5:
                Take(4); // fixed 32-bit: likewise
                break;
            default:
                throw new InvalidDataException("Unknown protobuf wire type.");
        }
        return true;
    }

    private ReadOnlySpan<byte> Take(ulong count)
    {
        if (count > (ulong)_rest.Length)
        {
            throw new InvalidDataException("Truncated protobuf message.");
        }

        var taken = _rest[..(int)count];
        _rest = _rest[(int)count..];
        return taken;
    }

    // Base-128 varint: 7 bits per byte, lowest first; the top bit says whether another byte follows.
    private ulong ReadVarint()
    {
        ulong value = 0;
        for (int i = 0; i < 10 && i < _rest.Length; i++)
        {
            value |= (ulong)(_rest[i] & 0x7F) << (7 * i);
            if (_rest[i] < 0x80)
            {
                _rest = _rest[(i + 1)..];
                return value;
            }
        }

        throw new InvalidDataException("Invalid protobuf varint.");
    }
}

/// <summary>
/// Identifies one encoding of a video. The itag is YouTube's number for a codec/quality combination, but it isn't
/// unique within a video: dubbed audio tracks share an itag and differ in xtags, and a re-encode changes lastModified.
/// </summary>
internal readonly record struct SabrFormatId(long Itag, long LastModified, string XTags)
{
    public static SabrFormatId Parse(ReadOnlySpan<byte> data)
    {
        long itag = 0, lastModified = 0;
        var xtags = "";
        var reader = new ProtoReader(data);
        while (reader.Read())
        {
            switch (reader.Field)
            {
                case 1:
                    itag = reader.Number;
                    break;
                case 2:
                    lastModified = reader.Number;
                    break;
                case 3:
                    xtags = reader.Text;
                    break;
            }
        }
        return new SabrFormatId(itag, lastModified, xtags);
    }

    public override string ToString() => FormattableString.Invariant($"{Itag}.{LastModified}.{XTags}");
}

/// <remarks>Field numbers here and in <see cref="SabrFormatInfo"/> follow PipePipeExtractor (GPL-3.0) and LuanRT/googlevideo (MIT).</remarks>
internal sealed record SabrMediaHeader(
    int Id,
    string VideoId,
    SabrFormatId Format,
    bool IsInit,
    /// <summary>Position of the segment in the video, starting at 1; null if the header doesn't say.</summary>
    long? Sequence,
    /// <summary>Content-Encoding name of the segment's own compression, or null if it isn't compressed.</summary>
    string? Compression,
    long? Length,
    /// <summary>True if only a later part of the segment is being sent.</summary>
    bool IsPartial)
{
    public static SabrMediaHeader Parse(ReadOnlySpan<byte> data)
    {
        int id = 0;
        long itag = 0, lastModified = 0, compression = 0, offset = 0;
        long? sequence = null, length = null;
        string videoId = "", xtags = "";
        bool isInit = false;
        SabrFormatId? format = null;
        var reader = new ProtoReader(data);
        while (reader.Read())
        {
            switch (reader.Field)
            {
                case 1:
                    id = (int)reader.Number;
                    break;
                case 2:
                    videoId = reader.Text;
                    break;
                case 3:
                    itag = reader.Number;
                    break;
                case 4:
                    lastModified = reader.Number;
                    break;
                case 5:
                    xtags = reader.Text;
                    break;
                case 7:
                    compression = reader.Number;
                    break;
                case 8:
                    isInit = reader.Number != 0;
                    break;
                case 9:
                    sequence = reader.Number;
                    break;
                case 13:
                    format = SabrFormatId.Parse(reader.Bytes);
                    break;
                case 14:
                    length = reader.Number;
                    break;
                case 17:
                    offset = reader.Number;
                    break;
            }
        }

        return new SabrMediaHeader(id, videoId,
            // The format is sent both as separate fields and as one nested message; either can be left out.
            format ?? new SabrFormatId(itag, lastModified, xtags),
            isInit, sequence,
            // An unknown value is passed on as an unknown encoding, so the segment is rejected instead of saved as garbage.
            compression switch { 0 => null, 1 => "gzip", 2 => "br", _ => "unknown" },
            length, offset > 0);
    }
}

internal sealed record SabrFormatInfo(
    string VideoId,
    SabrFormatId Format,
    long DurationMs,
    /// <summary>Number of the last segment. Segments start at 1, so this is also how many there are.</summary>
    long SegmentCount,
    string MimeType)
{
    public static SabrFormatInfo Parse(ReadOnlySpan<byte> data)
    {
        string videoId = "", mimeType = "";
        long durationMs = 0, segmentCount = 0;
        SabrFormatId format = new(0, 0, "");
        var reader = new ProtoReader(data);
        while (reader.Read())
        {
            switch (reader.Field)
            {
                case 1:
                    videoId = reader.Text;
                    break;
                case 2:
                    format = SabrFormatId.Parse(reader.Bytes);
                    break;
                case 3:
                    durationMs = reader.Number;
                    break;
                case 4:
                    segmentCount = reader.Number;
                    break;
                case 5:
                    mimeType = reader.Text;
                    break;
            }
        }
        return new SabrFormatInfo(videoId, format, durationMs, segmentCount, mimeType);
    }

    public string Container => MimeType.Contains("webm", StringComparison.OrdinalIgnoreCase) ? "webm" : "mp4";

    /// <summary>The codecs="…" parameter of the MIME type, e.g. "avc1.640028".</summary>
    public string? Codecs
    {
        get
        {
            const string Marker = "codecs=\"";
            int start = MimeType.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return null;
            }

            start += Marker.Length;
            int end = MimeType.IndexOf('"', start);
            return end > start ? MimeType[start..end] : null;
        }
    }

    public MediaTrackKind Kind =>
        MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ? MediaTrackKind.Audio
        // Two codecs in a video format mean it contains its own sound.
        : Codecs?.Contains(',', StringComparison.Ordinal) == true ? MediaTrackKind.Muxed
        : MediaTrackKind.Video;
}
