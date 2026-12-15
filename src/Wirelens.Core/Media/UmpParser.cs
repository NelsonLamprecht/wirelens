namespace Wirelens.Core.Media;

/// <summary>Receives the parts of a UMP body as <see cref="UmpParser"/> finds them.</summary>
internal interface IUmpHandler
{
    void OnPartStart(int type, long size);

    /// <summary>Called zero or more times per part, with the payload bytes in order.</summary>
    void OnPartData(ReadOnlySpan<byte> data);

    void OnPartEnd();
}

/// <summary>
/// Splits a UMP body into its parts. UMP is the container YouTube's SABR protocol uses for responses:
/// a plain sequence of [type][size][payload], where type and size are UMP integers (see <see cref="TryReadInt"/>).
/// It is a push parser: network reads can be split anywhere, even in the middle of an integer, and
/// payloads are passed on as they arrive, because one response can hold tens of megabytes of video.
/// </summary>
/// <remarks>The wire format follows PipePipeExtractor's UmpReader (GPL-3.0, github.com/InfinityLoop1308/PipePipeExtractor).</remarks>
internal sealed class UmpParser(IUmpHandler handler)
{
    private const int MaxIntBytes = 5;

    // Holds an incomplete [type][size] header until the rest of it arrives.
    private readonly byte[] _header = new byte[MaxIntBytes * 2];
    private int _headerLength;
    private long _remaining;
    private bool _inPart;

    /// <summary>True when everything fed so far ends exactly at the end of a part.</summary>
    public bool IsAtPartBoundary => !_inPart && _headerLength == 0;

    public void Feed(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            if (!_inPart)
            {
                _header[_headerLength++] = data[0];
                data = data[1..];
                var header = _header.AsSpan(0, _headerLength);
                if (!TryReadInt(header, out long type, out int typeBytes) ||
                    !TryReadInt(header[typeBytes..], out long size, out _))
                {
                    continue; // need more bytes
                }

                _headerLength = 0;
                _remaining = size;
                _inPart = true;
                // Part types are small numbers; anything that doesn't fit an int is one we don't know anyway.
                handler.OnPartStart(type > int.MaxValue ? -1 : (int)type, size);
            }

            int take = (int)Math.Min(_remaining, data.Length);
            if (take > 0)
            {
                handler.OnPartData(data[..take]);
                data = data[take..];
                _remaining -= take;
            }

            // Checked here rather than on the next read, so a part ends as soon as its last byte arrives
            // (and parts with an empty payload end immediately).
            if (_remaining == 0)
            {
                _inPart = false;
                handler.OnPartEnd();
            }
        }
    }

    /// <summary>
    /// Reads a UMP integer. This is not a protobuf varint: the number of leading 1 bits in the first byte gives
    /// the length (1 to 5 bytes), the rest of that byte holds the lowest bits, and the following bytes are
    /// little-endian. In the 5-byte form the first byte carries no value bits.
    /// </summary>
    /// <returns>False if <paramref name="data"/> ends before the integer does.</returns>
    internal static bool TryReadInt(ReadOnlySpan<byte> data, out long value, out int length)
    {
        value = 0;
        length = 0;
        if (data.IsEmpty)
        {
            return false;
        }

        int first = data[0];
        (int size, int firstBits) = first switch
        {
            < 0x80 => (1, 7),
            < 0xC0 => (2, 6),
            < 0xE0 => (3, 5),
            < 0xF0 => (4, 4),
            _ => (5, 0),
        };
        if (data.Length < size)
        {
            return false;
        }

        value = first & ((1 << firstBits) - 1);
        for (int i = 1; i < size; i++)
        {
            value |= (long)data[i] << (firstBits + 8 * (i - 1));
        }

        length = size;
        return true;
    }
}
