using System.Buffers.Binary;

namespace Wirelens.Core.Media;

/// <summary>What the start of an MP4 or WebM stream says about the track. Size is 0×0 for audio or if unknown.</summary>
internal readonly record struct InitSegment(bool IsEncrypted, int Width, int Height)
{
    public static InitSegment Inspect(ReadOnlySpan<byte> data)
    {
        // Every WebM/Matroska file starts with the EBML header, whose id is 1A 45 DF A3.
        if (data.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]))
        {
            bool encrypted = false;
            int width = 0, height = 0;
            WalkWebM(data, ref encrypted, ref width, ref height);
            return new InitSegment(encrypted, width, height);
        }

        return InspectMp4(data);
    }

    // ISO-BMFF files are sequences of "boxes" identified by 4-character codes. "encv"/"enca" are the sample entries
    // that replace avc1/mp4a etc. when a track is encrypted, and "pssh" carries DRM system data. A plain byte search
    // is enough for this heuristic; boxes are not parsed.
    private static InitSegment InspectMp4(ReadOnlySpan<byte> data)
    {
        bool encrypted = data.IndexOf("encv"u8) >= 0 || data.IndexOf("enca"u8) >= 0 || data.IndexOf("pssh"u8) >= 0;

        // A box is [32-bit size][code][payload]. The track header box ("tkhd") ends with width and height as
        // 16.16 fixed-point numbers, so the top 16 bits of each are the size in pixels.
        int code = data.IndexOf("tkhd"u8);
        if (code >= 4)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(data[(code - 4)..]);
            if (size >= 16 && size <= data.Length - (code - 4))
            {
                var end = data.Slice(code - 4, (int)size)[^8..];
                return new InitSegment(encrypted, BinaryPrimitives.ReadUInt16BigEndian(end), BinaryPrimitives.ReadUInt16BigEndian(end[4..]));
            }
        }

        return new InitSegment(encrypted, 0, 0);
    }

    // WebM is a tree of EBML elements: [id][size][payload], where some payloads are child elements. Unlike the MP4
    // codes, the ids are only 1-4 bytes long and would turn up in unrelated data by chance, so the tree is walked.
    private static void WalkWebM(ReadOnlySpan<byte> data, ref bool encrypted, ref int width, ref int height)
    {
        while (TryReadElement(ref data, out uint id, out var payload))
        {
            switch (id)
            {
                case 0x18538067: // Segment
                case 0x1654AE6B: // Tracks
                case 0xAE: // TrackEntry
                case 0xE0: // Video
                case 0x6D80: // ContentEncodings
                case 0x6240: // ContentEncoding
                    WalkWebM(payload, ref encrypted, ref width, ref height);
                    break;
                case 0x5035: // ContentEncryption
                    encrypted = true;
                    break;
                case 0xB0: // PixelWidth
                    width = ReadNumber(payload);
                    break;
                case 0xBA: // PixelHeight
                    height = ReadNumber(payload);
                    break;
            }
        }
    }

    private static bool TryReadElement(ref ReadOnlySpan<byte> data, out uint id, out ReadOnlySpan<byte> payload)
    {
        id = 0;
        payload = default;
        // The number of leading zero bits in the first byte gives the length of the id and of the size.
        // The marker bit that ends them is part of an id, but not of a size.
        if (data.IsEmpty)
        {
            return false;
        }

        int idLength = int.LeadingZeroCount(data[0]) - 24 + 1;
        if (idLength > 4 || data.Length <= idLength)
        {
            return false;
        }

        for (int i = 0; i < idLength; i++)
        {
            id = (id << 8) | data[i];
        }

        data = data[idLength..];
        int sizeLength = int.LeadingZeroCount(data[0]) - 24 + 1;
        if (sizeLength > 8 || data.Length < sizeLength)
        {
            return false;
        }

        ulong size = data[0] & ((1u << (8 - sizeLength)) - 1);
        for (int i = 1; i < sizeLength; i++)
        {
            size = (size << 8) | data[i];
        }

        data = data[sizeLength..];
        // The Segment element spans the whole file (or has an "unknown" size, all ones), so it is larger than the
        // init data we have; use what is there.
        int available = (int)Math.Min(size, (ulong)data.Length);
        payload = data[..available];
        data = data[available..];
        return true;
    }

    private static int ReadNumber(ReadOnlySpan<byte> payload)
    {
        int value = 0;
        foreach (byte b in payload.Length <= 3 ? payload : default)
        {
            value = (value << 8) | b;
        }

        return value;
    }
}
