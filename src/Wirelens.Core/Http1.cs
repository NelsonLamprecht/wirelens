using System.Buffers;
using System.Globalization;
using System.Text;

namespace Wirelens.Core;

internal sealed record RequestHead(string Method, string Target, string Version, HeaderList Headers);

internal sealed record ResponseHead(string Version, int StatusCode, string ReasonPhrase, HeaderList Headers);

internal enum BodyKind { None, ContentLength, Chunked, UntilClose }

/// <summary>Minimal HTTP/1.x message parsing and body relaying.</summary>
internal static class Http1
{
    // Limits protect the proxy from memory exhaustion by malformed or hostile peers.
    private const int MaxLineLength = 64 * 1024;
    private const int MaxHeaderBytes = 256 * 1024;
    private const int MaxHeaderCount = 500;

    public static async Task<RequestHead?> ReadRequestHeadAsync(HttpStreamReader reader, CancellationToken ct)
    {
        string? line;
        int blankLines = 0;
        do
        {
            line = await reader.ReadLineAsync(MaxLineLength, ct).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }
            // Tolerate stray CRLFs between pipelined requests.
            if (line.Length == 0 && ++blankLines > 8)
            {
                throw new HttpProtocolException("Too many blank lines.");
            }
        } while (line.Length == 0);

        // Request line is "METHOD SP request-target SP HTTP-version". The target is kept as a raw string
        // (not System.Uri) so it can be forwarded byte-for-byte; Uri would normalize/escape it.
        var parts = line.Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.Ordinal))
        {
            throw new HttpProtocolException($"Malformed request line: {Truncate(line)}");
        }

        var headers = await ReadHeadersAsync(reader, ct).ConfigureAwait(false);
        return new RequestHead(parts[0], parts[1], parts[2], headers);
    }

    public static async Task<ResponseHead?> ReadResponseHeadAsync(HttpStreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(MaxLineLength, ct).ConfigureAwait(false);
        if (line is null)
        {
            return null;
        }

        // Status line is "HTTP-version SP status-code SP reason-phrase". The reason phrase may contain
        // spaces (hence the limit of 3 parts) and may legally be empty or absent.
        var parts = line.Split(' ', 3);
        if (parts.Length < 2 || !parts[0].StartsWith("HTTP/", StringComparison.Ordinal) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status))
        {
            throw new HttpProtocolException($"Malformed status line: {Truncate(line)}");
        }

        var headers = await ReadHeadersAsync(reader, ct).ConfigureAwait(false);
        return new ResponseHead(parts[0], status, parts.Length > 2 ? parts[2] : "", headers);
    }

    private static async Task<HeaderList> ReadHeadersAsync(HttpStreamReader reader, CancellationToken ct)
    {
        var headers = new HeaderList();
        int total = 0;
        string? lastName = null;
        // Headers are collected first and added together once the blank line (end of header block) is seen.
        var pending = new List<KeyValuePair<string, string>>();

        while (true)
        {
            var line = await reader.ReadLineAsync(MaxLineLength, ct).ConfigureAwait(false)
                ?? throw new IOException("Connection closed while reading headers.");
            if (line.Length == 0)
            {
                break;
            }

            total += line.Length;
            if (total > MaxHeaderBytes || pending.Count > MaxHeaderCount)
            {
                throw new HttpProtocolException("Headers are too large.");
            }

            if ((line[0] == ' ' || line[0] == '\t') && lastName is not null && pending.Count > 0)
            {
                // Obsolete line folding: append to the previous header value.
                // (obs-fold, RFC 7230 3.2.4: a line starting with space/tab continues the previous header's value.
                // Deprecated, but old servers still send it.)
                var prev = pending[^1];
                pending[^1] = new(prev.Key, prev.Value + " " + line.Trim());
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                throw new HttpProtocolException($"Malformed header: {Truncate(line)}");
            }

            lastName = line[..colon].Trim();
            pending.Add(new(lastName, line[(colon + 1)..].Trim()));
        }

        foreach (var h in pending)
        {
            headers.Add(h.Key, h.Value);
        }

        return headers;
    }

    public static byte[] SerializeRequestHead(string method, string target, string version, HeaderList headers)
    {
        // Header bytes are Latin-1 (ISO-8859-1): each char maps 1:1 to a byte, so non-ASCII header
        // bytes pass through unchanged instead of being re-encoded as UTF-8.
        var sb = new StringBuilder(512);
        sb.Append(method).Append(' ').Append(target).Append(' ').Append(version).Append("\r\n");
        headers.AppendTo(sb);
        sb.Append("\r\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    public static byte[] SerializeResponseHead(string version, int status, string reason, HeaderList headers)
    {
        var sb = new StringBuilder(512);
        // The reason phrase is optional in HTTP/1.1 (and absent entirely in HTTP/2), so omit the space when it's empty.
        sb.Append(version).Append(' ').Append(status.ToString(CultureInfo.InvariantCulture));
        if (reason.Length > 0)
        {
            sb.Append(' ').Append(reason);
        }

        sb.Append("\r\n");
        headers.AppendTo(sb);
        sb.Append("\r\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    // Message framing for requests: unlike responses, a request with neither Transfer-Encoding nor
    // Content-Length has no body (there is no "read until close" for requests, since the client
    // still needs the connection open to receive the response).
    public static (BodyKind Kind, long Length) GetRequestFraming(HeaderList headers)
    {
        // Transfer-Encoding: chunked takes priority over Content-Length (RFC 7230 3.3.3).
        if (headers.HasToken("Transfer-Encoding", "chunked"))
        {
            return (BodyKind.Chunked, 0);
        }

        var cl = ParseContentLength(headers);
        return cl > 0 ? (BodyKind.ContentLength, cl) : (BodyKind.None, 0);
    }

    // Response body framing, in RFC 7230 3.3.3 priority order: no body at all for some messages,
    // then chunked, then Content-Length, otherwise the body runs until the server closes the connection.
    public static (BodyKind Kind, long Length) GetResponseFraming(string requestMethod, int status, HeaderList headers)
    {
        // These never have a body even if headers claim otherwise: responses to HEAD (they describe
        // the body a GET would return, with its Content-Length), 1xx interim responses, 204 No Content
        // and 304 Not Modified.
        if (string.Equals(requestMethod, "HEAD", StringComparison.OrdinalIgnoreCase) ||
            status is >= 100 and < 200 or 204 or 304)
        {
            return (BodyKind.None, 0);
        }

        if (headers.HasToken("Transfer-Encoding", "chunked"))
        {
            return (BodyKind.Chunked, 0);
        }

        var cl = ParseContentLength(headers);
        if (cl >= 0)
        {
            return cl == 0 ? (BodyKind.None, 0) : (BodyKind.ContentLength, cl);
        }

        return (BodyKind.UntilClose, 0);
    }

    private static long ParseContentLength(HeaderList headers)
    {
        var value = headers.Get("Content-Length");
        if (value is null)
        {
            return -1;
        }
        // Some servers send "123, 123"; take the first value.
        int comma = value.IndexOf(',');
        if (comma >= 0)
        {
            value = value[..comma];
        }

        if (!long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long n))
        {
            throw new HttpProtocolException($"Invalid Content-Length: {Truncate(value)}");
        }

        return n;
    }

    /// <summary>True if the sender of this message intends to close the connection after it.</summary>
    public static bool WantsClose(string version, HeaderList headers)
    {
        if (headers.HasToken("Connection", "close"))
        {
            return true;
        }

        // HTTP/1.1 connections are persistent by default; HTTP/1.0 closes unless keep-alive is requested.
        if (version == "HTTP/1.0")
        {
            return !headers.HasToken("Connection", "keep-alive");
        }

        return false;
    }

    /// <summary>
    /// Copies one message body from <paramref name="source"/> to <paramref name="destination"/>,
    /// keeping its original framing, while teeing the decoded payload into <paramref name="capture"/>.
    /// Output is batched while data is already buffered and flushed whenever the source would block,
    /// so streaming responses (server-sent events, long polls) are delivered promptly.
    /// </summary>
    public static async Task RelayBodyAsync(
        HttpStreamReader source, BufferedStream destination, BodyKind kind, long length,
        BodyCapture capture, CancellationToken ct)
    {
        if (kind == BodyKind.None)
        {
            return;
        }

        // Rent a pooled buffer to avoid allocating 64 KB per message; returned in the finally block below.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            switch (kind)
            {
                case BodyKind.ContentLength:
                    await CopyExactAsync(length).ConfigureAwait(false);
                    break;

                case BodyKind.UntilClose:
                    while (true)
                    {
                        await FlushIfStarvedAsync().ConfigureAwait(false);
                        int n = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (n == 0)
                        {
                            break;
                        }

                        await destination.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        capture.Append(buffer.AsSpan(0, n));
                    }
                    break;

                // Chunked encoding: repeat { chunk-size in hex [;extensions] CRLF, data, CRLF } and end
                // with a zero-size chunk, optional trailer headers, and a blank line. The framing lines are
                // forwarded unchanged (so the destination sees the same chunking) while only the data is captured.
                case BodyKind.Chunked:
                    while (true)
                    {
                        await FlushIfStarvedAsync().ConfigureAwait(false);
                        var sizeLine = await source.ReadLineAsync(MaxLineLength, ct).ConfigureAwait(false)
                            ?? throw new IOException("Connection closed while reading a chunk header.");
                        await WriteLineAsync(sizeLine).ConfigureAwait(false);

                        var sizeText = sizeLine;
                        // Chunk extensions ("1a;name=value") follow a semicolon and are ignored.
                        int semi = sizeText.IndexOf(';');
                        if (semi >= 0)
                        {
                            sizeText = sizeText[..semi];
                        }

                        if (!long.TryParse(sizeText.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long size) || size < 0)
                        {
                            throw new HttpProtocolException($"Invalid chunk size: {Truncate(sizeLine)}");
                        }

                        if (size == 0)
                        {
                            // Trailers, terminated by an empty line.
                            // (Last chunk reached: trailer headers are rare, e.g. checksums.)
                            while (true)
                            {
                                await FlushIfStarvedAsync().ConfigureAwait(false);
                                var trailer = await source.ReadLineAsync(MaxLineLength, ct).ConfigureAwait(false)
                                    ?? throw new IOException("Connection closed while reading chunk trailers.");
                                await WriteLineAsync(trailer).ConfigureAwait(false);
                                if (trailer.Length == 0)
                                {
                                    break;
                                }
                            }
                            break;
                        }

                        await CopyExactAsync(size).ConfigureAwait(false);
                        await FlushIfStarvedAsync().ConfigureAwait(false);
                        var crlf = await source.ReadLineAsync(MaxLineLength, ct).ConfigureAwait(false)
                            ?? throw new IOException("Connection closed after a chunk.");
                        if (crlf.Length != 0)
                        {
                            throw new HttpProtocolException("Missing CRLF after chunk data.");
                        }

                        await WriteLineAsync("").ConfigureAwait(false);
                    }
                    break;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        async ValueTask CopyExactAsync(long remaining)
        {
            while (remaining > 0)
            {
                await FlushIfStarvedAsync().ConfigureAwait(false);
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int n = await source.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    throw new IOException("Connection closed before the body was complete.");
                }

                await destination.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                capture.Append(buffer.AsSpan(0, n));
                remaining -= n;
            }
        }

        ValueTask WriteLineAsync(string line) =>
            destination.WriteAsync(Encoding.Latin1.GetBytes(line + "\r\n"), ct);

        async ValueTask FlushIfStarvedAsync()
        {
            if (source.BufferedCount == 0)
            {
                await destination.FlushAsync(ct).ConfigureAwait(false);
            }
        }
    }

    // Keeps error messages (and logs) small when a peer sends a huge malformed line.
    private static string Truncate(string s) => s.Length <= 200 ? s : s[..200] + "…";
}

/// <summary>
/// Collects a copy of a body up to a size limit while tracking its full length, and forwards every
/// byte to an optional <see cref="IResponseSink"/>.
/// </summary>
internal sealed class BodyCapture(int limit, IResponseSink? sink = null)
{
    // Allocated lazily so bodies that are never appended (or only streamed to the sink) cost nothing.
    private MemoryStream? _data;
    private IResponseSink? _sink = sink;

    public long TotalLength { get; private set; }
    public bool Truncated { get; private set; }

    /// <summary>Tells the sink (if any) that the body ended. Safe to call more than once.</summary>
    public void CompleteSink(bool success)
    {
        // Atomic swap-to-null guarantees Complete() runs at most once even if called concurrently.
        var s = Interlocked.Exchange(ref _sink, null);
        if (s is null)
        {
            return;
        }

        try
        {
            s.Complete(success);
        }
        catch (Exception) { /* a faulty sink must not break proxying */ }
    }

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (_sink is { } s)
        {
            try
            {
                s.Write(bytes);
            }
            catch (Exception)
            {
                _sink = null;
                try
                {
                    s.Complete(false);
                }
                catch (Exception) { }
            }
        }

        TotalLength += bytes.Length;
        _data ??= new MemoryStream();
        int room = limit - (int)_data.Length;
        if (room <= 0)
        {
            if (bytes.Length > 0)
            {
                Truncated = true;
            }

            return;
        }
        if (bytes.Length > room)
        {
            _data.Write(bytes[..room]);
            Truncated = true;
        }
        else
        {
            _data.Write(bytes);
        }
    }

    public byte[] ToArray() => _data?.ToArray() ?? [];
}
