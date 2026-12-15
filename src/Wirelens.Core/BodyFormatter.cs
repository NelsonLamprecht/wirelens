using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Wirelens.Core;

/// <summary>Helpers for turning captured bodies into something readable.</summary>
public static class BodyFormatter
{
    // Guards against "decompression bombs": a tiny compressed body that expands to gigabytes.
    private const int MaxDecodedBytes = 64 * 1024 * 1024;

    static BodyFormatter()
    {
        // .NET Core only ships UTF-8/16/32, ASCII and Latin-1; this registers legacy code pages
        // (windows-1252, shift_jis, gb2312...) so Encoding.GetEncoding works for charsets seen on the web.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public sealed record DecodedBody(byte[] Bytes, string? AppliedEncoding, string? Error);

    /// <summary>Undoes Content-Encoding (gzip, deflate, br). On failure returns the original bytes and an error.</summary>
    public static DecodedBody Decode(byte[] body, HeaderList headers)
    {
        var encodingHeader = headers.Get("Content-Encoding");
        if (string.IsNullOrWhiteSpace(encodingHeader) || body.Length == 0)
        {
            return new DecodedBody(body, null, null);
        }

        var encodings = encodingHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Content-Encoding is hop-agnostic compression of the payload (unlike Transfer-Encoding chunking,
        // which the proxy already stripped when relaying). Values are matched case-insensitively.
        byte[] data = body;
        try
        {
            // Encodings are listed in the order they were applied, so undo them in reverse.
            for (int i = encodings.Length - 1; i >= 0; i--)
            {
                data = encodings[i].ToLowerInvariant() switch
                {
                    "identity" => data,
                    "gzip" or "x-gzip" => Inflate(new GZipStream(new MemoryStream(data), CompressionMode.Decompress)),
                    "br" => Inflate(new BrotliStream(new MemoryStream(data), CompressionMode.Decompress)),
                    "deflate" => InflateDeflate(data),
                    var other => throw new NotSupportedException($"Can't decode Content-Encoding \"{other}\"."),
                };
            }
            return new DecodedBody(data, encodingHeader, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
        {
            return new DecodedBody(body, null, ex.Message);
        }
    }

    private static byte[] InflateDeflate(byte[] data)
    {
        // "deflate" is supposed to be zlib-wrapped, but some servers send raw deflate.
        // (zlib = 2-byte header + Adler-32 checksum, RFC 1950; raw = bare DEFLATE stream, RFC 1951; fall back if the header is invalid.)
        try
        {
            return Inflate(new ZLibStream(new MemoryStream(data), CompressionMode.Decompress));
        }
        catch (InvalidDataException)
        {
            return Inflate(new DeflateStream(new MemoryStream(data), CompressionMode.Decompress));
        }
    }

    private static byte[] Inflate(Stream decompressor)
    {
        using (decompressor)
        {
            var output = new MemoryStream();
            var buffer = new byte[81920];
            int n;
            // Decompress in chunks so the size limit can be enforced before memory is exhausted.
            while ((n = decompressor.Read(buffer)) > 0)
            {
                output.Write(buffer, 0, n);
                if (output.Length > MaxDecodedBytes)
                {
                    throw new InvalidDataException("Decoded body is larger than 64 MB; showing it raw.");
                }
            }
            return output.ToArray();
        }
    }

    public static string? MediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return null;
        }

        int semi = contentType.IndexOf(';');
        return (semi >= 0 ? contentType[..semi] : contentType).Trim().ToLowerInvariant();
    }

    public static bool IsImage(string? contentType) => MediaType(contentType) is
        "image/png" or "image/jpeg" or "image/jpg" or "image/gif" or "image/bmp" or
        "image/x-icon" or "image/vnd.microsoft.icon" or "image/webp" or "image/tiff";

    public static bool IsTextual(string? contentType, ReadOnlySpan<byte> data)
    {
        var media = MediaType(contentType);
        if (media is not null)
        {
            if (media.StartsWith("text/", StringComparison.Ordinal) ||
                media.Contains("json") || media.Contains("xml") || media.Contains("javascript") ||
                media.Contains("x-www-form-urlencoded") || media.Contains("graphql") ||
                media is "application/x-ndjson" or "image/svg+xml" or "application/manifest+json")
            {
                return true;
            }

            if (media.StartsWith("image/", StringComparison.Ordinal) || media.StartsWith("audio/", StringComparison.Ordinal) ||
                media.StartsWith("video/", StringComparison.Ordinal) || media.StartsWith("font/", StringComparison.Ordinal) ||
                media is "application/octet-stream" or "application/zip" or "application/pdf" or "application/wasm" or "application/x-protobuf" or "application/grpc")
            {
                return false;
            }
        }

        // Unknown type: sniff the first few KB for binary bytes.
        // Control characters other than tab, LF, VT, FF, CR (0x09-0x0D) and ESC (0x1B, ANSI colours) practically never appear in text.
        var sample = data[..Math.Min(data.Length, 4096)];
        foreach (var b in sample)
        {
            if (b == 0 || (b < 0x09) || (b > 0x0D && b < 0x20 && b != 0x1B))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Decodes text using the charset from Content-Type (UTF-8 by default) and pretty-prints JSON.</summary>
    public static string ToText(byte[] data, string? contentType, int maxChars = 2_000_000, bool prettyJson = true)
    {
        // The charset parameter of Content-Type decides how bytes become characters; UTF-8 is assumed otherwise.
        var encoding = GetEncoding(contentType);
        var media = MediaType(contentType);

        if (prettyJson && media is not null && media.Contains("json") && data.Length < 8 * 1024 * 1024)
        {
            var pretty = TryPrettyJson(data, encoding);
            if (pretty is not null)
            {
                return Clip(pretty, maxChars);
            }
        }

        var text = encoding.GetString(data);
        // Strip a UTF-8 byte order mark (U+FEFF); GetString keeps it as a visible zero-width character.
        if (text.Length > 0 && text[0] == '﻿')
        {
            text = text[1..];
        }

        return Clip(text, maxChars);
    }

    private static string? TryPrettyJson(byte[] data, Encoding encoding)
    {
        try
        {
            // JsonDocument only reads UTF-8, so transcode when the declared charset is something else.
            var utf8 = encoding is UTF8Encoding ? data : Encoding.UTF8.GetBytes(encoding.GetString(data));
            using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                doc.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Encoding GetEncoding(string? contentType)
    {
        if (contentType is not null)
        {
            foreach (var part in contentType.Split(';'))
            {
                var p = part.Trim();
                if (p.StartsWith("charset=", StringComparison.OrdinalIgnoreCase))
                {
                    var name = p["charset=".Length..].Trim('"', '\'', ' ');
                    try
                    {
                        return Encoding.GetEncoding(name);
                    }
                    catch (ArgumentException) { }
                }
            }
        }
        return new UTF8Encoding(false);
    }

    private static string Clip(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars] + $"\n\n… [{text.Length - maxChars:N0} more characters not shown]";

    public static string HexDump(ReadOnlySpan<byte> data, int maxBytes = 64 * 1024)
    {
        // Classic hex-editor layout: 8-digit offset, 16 hex bytes (extra gap after the 8th), then printable ASCII.
        int length = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(length * 4 + 64);
        for (int offset = 0; offset < length; offset += 16)
        {
            sb.Append(offset.ToString("X8", CultureInfo.InvariantCulture)).Append("  ");
            for (int i = 0; i < 16; i++)
            {
                if (offset + i < length)
                {
                    sb.Append(data[offset + i].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
                }
                else
                {
                    sb.Append("   ");
                }

                if (i == 7)
                {
                    sb.Append(' ');
                }
            }
            sb.Append(' ');
            for (int i = 0; i < 16 && offset + i < length; i++)
            {
                byte b = data[offset + i];
                sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }
            sb.Append('\n');
        }
        if (data.Length > length)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n… [{data.Length - length:N0} more bytes not shown]");
        }

        return sb.ToString();
    }

    // Binary (1024-based) units despite the KB/MB labels, matching what Windows Explorer shows.
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    /// <summary>Request line and headers as they were sent upstream.</summary>
    public static string RequestHeadText(Session s)
    {
        var sb = new StringBuilder();
        sb.Append(s.Method).Append(' ').Append(s.Kind == SessionKind.Tunnel ? s.Host : s.PathAndQuery)
          .Append(' ').Append(s.RequestVersion).Append("\r\n");
        s.RequestHeaders.AppendTo(sb);
        return sb.ToString();
    }

    /// <summary>Status line and headers as they were received.</summary>
    public static string ResponseHeadText(Session s)
    {
        if (!s.HasResponse)
        {
            return "";
        }

        var sb = new StringBuilder();
        sb.Append(string.IsNullOrEmpty(s.ResponseVersion) ? "HTTP/1.1" : s.ResponseVersion).Append(' ')
          .Append(s.StatusCode.ToString(CultureInfo.InvariantCulture));
        if (s.ReasonPhrase.Length > 0)
        {
            sb.Append(' ').Append(s.ReasonPhrase);
        }

        sb.Append("\r\n");
        s.ResponseHeaders.AppendTo(sb);
        return sb.ToString();
    }
}
