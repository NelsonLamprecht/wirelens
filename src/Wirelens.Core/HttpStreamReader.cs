using System.Buffers;
using System.Text;

namespace Wirelens.Core;

internal sealed class HttpProtocolException(string message) : Exception(message);

/// <summary>
/// Buffered reader over a network stream that can read CRLF-terminated lines and raw bytes,
/// without losing bytes that were read ahead of a line boundary.
/// </summary>
internal sealed class HttpStreamReader
{
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _pos;
    private int _len;

    public HttpStreamReader(Stream stream) => _stream = stream;

    public Stream BaseStream => _stream;

    /// <summary>Number of bytes already buffered and available without touching the network.</summary>
    public int BufferedCount => _len - _pos;

    // Refills the buffer only when it is fully consumed; returns false on end of stream.
    // A single read may return fewer bytes than requested, so callers must loop.
    private async ValueTask<bool> FillAsync(CancellationToken ct)
    {
        if (_pos < _len)
        {
            return true;
        }

        _pos = 0;
        _len = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
        return _len > 0;
    }

    /// <summary>Reads one line (without the CRLF). Returns null on a clean end of stream.</summary>
    public async ValueTask<string?> ReadLineAsync(int maxLength, CancellationToken ct)
    {
        // A line can span several network reads, so accumulate bytes until '\n' is found.
        var line = new ArrayBufferWriter<byte>(128);
        while (true)
        {
            if (!await FillAsync(ct).ConfigureAwait(false))
            {
                if (line.WrittenCount == 0)
                {
                    return null;
                }

                throw new IOException("Connection closed in the middle of a line.");
            }

            // Split on '\n' alone and drop an optional preceding '\r' afterwards: tolerates bare-LF peers.
            var span = _buffer.AsSpan(_pos, _len - _pos);
            int nl = span.IndexOf((byte)'\n');
            if (nl >= 0)
            {
                line.Write(span[..nl]);
                _pos += nl + 1;
                break;
            }

            line.Write(span);
            _pos = _len;
            if (line.WrittenCount > maxLength)
            {
                throw new HttpProtocolException("Header line is too long.");
            }
        }

        var bytes = line.WrittenSpan;
        if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
        {
            bytes = bytes[..^1];
        }

        // Latin-1 maps every byte to one char, so arbitrary header bytes survive a round trip.
        return Encoding.Latin1.GetString(bytes);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
    {
        if (_pos < _len)
        {
            int n = Math.Min(destination.Length, _len - _pos);
            _buffer.AsMemory(_pos, n).CopyTo(destination);
            _pos += n;
            return n;
        }
        return await _stream.ReadAsync(destination, ct).ConfigureAwait(false);
    }

    public int Read(Span<byte> destination)
    {
        if (_pos < _len)
        {
            int n = Math.Min(destination.Length, _len - _pos);
            _buffer.AsSpan(_pos, n).CopyTo(destination);
            _pos += n;
            return n;
        }
        return _stream.Read(destination);
    }

    /// <summary>Returns the next byte without consuming it, or -1 at end of stream.</summary>
    // Used by the proxy to sniff whether a CONNECT tunnel starts with a TLS handshake (record type 0x16).
    public async ValueTask<int> PeekByteAsync(CancellationToken ct)
    {
        if (!await FillAsync(ct).ConfigureAwait(false))
        {
            return -1;
        }

        return _buffer[_pos];
    }
}

/// <summary>
/// Exposes an <see cref="HttpStreamReader"/> as a Stream: reads drain the reader's buffer first,
/// writes go straight to the underlying stream. Used to start TLS on a connection after
/// the CONNECT request has been read.
/// </summary>
internal sealed class ReaderStream(HttpStreamReader reader) : Stream
{
    private readonly Stream _inner = reader.BaseStream;

    // Reads must come from the reader (which may hold bytes already pulled off the socket, such as
    // the start of a TLS ClientHello); writes can bypass it because the reader never buffers output.
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) => reader.Read(buffer);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        reader.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        reader.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        _inner.WriteAsync(buffer, cancellationToken);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        _inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
