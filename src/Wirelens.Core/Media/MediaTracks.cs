using System.Globalization;
using System.IO.Compression;

namespace Wirelens.Core.Media;

/// <summary>One response body saved to disk.</summary>
internal sealed class CapturedPiece
{
    public required string Url { get; init; }
    public required string FilePath { get; init; }
    public string? ContentType { get; init; }
    // Content-Encoding of the response (gzip/br/deflate). The sink decompresses such bodies when the
    // download completes (see PieceSink.Complete), so the file on disk always holds plain media bytes.
    public string? ContentEncoding { get; init; }
    public string? PageUrl { get; init; }
    // For a 206 Partial Content response, "Content-Range: bytes 100-199/1000" means this body is bytes 100..199 (inclusive)
    // of a 1000-byte resource; players fetch large files this way.
    /// <summary>Byte offset of this body within the full resource (from Content-Range), 0 for a whole response.</summary>
    public long Start { get; init; }
    /// <summary>Size of the whole resource if known (Content-Range total, or Content-Length of a 200).</summary>
    public long? TotalLength { get; set; }
    public long? ExpectedLength { get; init; }
    public long Length { get; set; }
    public bool Complete { get; set; }
    public DateTimeOffset Time { get; } = DateTimeOffset.Now;

    public long End => Start + Length;

    /// <summary>True if this piece holds the entire resource.</summary>
    public bool IsWholeResource => Complete && Start == 0 && (TotalLength is null || Length >= TotalLength);

    public Stream OpenRead()
    {
        // FileShare.ReadWrite | Delete: the file may still be open for writing by the capture sink, and "Clear" must be able to delete it.
        return new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920);
    }

    /// <summary>
    /// Replaces a compressed body on disk with its decompressed bytes and updates the lengths to match.
    /// Returns false if the encoding is unknown or the data is corrupt.
    /// </summary>
    public bool TryDecodeInPlace()
    {
        var encoding = ContentEncoding?.Trim().ToLowerInvariant();
        if (encoding is null)
        {
            return true;
        }

        var decodedPath = FilePath + ".decoded";
        try
        {
            if (encoding == "deflate")
            {
                // "deflate" is supposed to be zlib-wrapped, but some servers send raw deflate.
                try
                {
                    Decode(stream => new ZLibStream(stream, CompressionMode.Decompress));
                }
                catch (InvalidDataException)
                {
                    Decode(stream => new DeflateStream(stream, CompressionMode.Decompress));
                }
            }
            else if (encoding is "gzip" or "x-gzip")
            {
                Decode(stream => new GZipStream(stream, CompressionMode.Decompress));
            }
            else if (encoding == "br")
            {
                Decode(stream => new BrotliStream(stream, CompressionMode.Decompress));
            }
            else
            {
                return false;
            }

            File.Move(decodedPath, FilePath, overwrite: true);
            Length = new FileInfo(FilePath).Length;
            TotalLength = Length;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(decodedPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // Best effort: the leftover file sits in the cache folder, which is deleted on exit.
            }

            return false;
        }

        void Decode(Func<Stream, Stream> decompressor)
        {
            using var input = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var decoded = decompressor(input);
            using var output = new FileStream(decodedPath, FileMode.Create, FileAccess.Write, FileShare.None);
            decoded.CopyTo(output);
        }
    }

    public void Delete()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A byte range of a captured piece, used when assembling output.</summary>
internal sealed record PieceSlice(CapturedPiece Piece, long Offset, long Length)
{
    public void CopyTo(Stream output)
    {
        // A slice is "bytes [Offset, Offset+Length) of this piece": one piece (e.g. a big byte-ranged file)
        // can hold many HLS/DASH segments, and one segment is never split across the slices of different pieces.
        using var input = Piece.OpenRead();
        if (Offset > 0)
        {
            if (input.CanSeek)
            {
                input.Seek(Offset, SeekOrigin.Begin);
            }
            else
            {
                // Decompression streams can't seek, so read and discard.
                Skip(input, Offset);
            }
        }
        var buffer = new byte[81920];
        long remaining = Length;
        while (remaining > 0)
        {
            int n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (n == 0)
            {
                break;
            }

            output.Write(buffer, 0, n);
            remaining -= n;
        }
    }

    private static void Skip(Stream s, long count)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            int n = s.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (n == 0)
            {
                return;
            }

            count -= n;
        }
    }
}

// Players often request the same segment twice (seeking, quality switches, rebuffering). Keeping only the
// first copy avoids duplicates in the rebuilt file and wasted disk space.
internal enum PieceMatch
{
    /// <summary>The piece isn't part of this track.</summary>
    None,
    /// <summary>The track now owns the piece.</summary>
    Accepted,
    /// <summary>The piece belongs here but everything in it was already captured (a re-fetch); discard it.</summary>
    Duplicate,
}

/// <summary>What to write, in order, to rebuild a track from captured pieces.</summary>
internal sealed record TrackPlan(string Container, IReadOnlyList<PieceSlice> Slices, int Missing, int Total, string? Warning);

internal abstract class MediaTrack
{
    public required string Key { get; init; }
    public required MediaTrackKind Kind { get; set; }
    public long Bandwidth { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? Codecs { get; set; }
    public string? Name { get; set; }
    public string? Language { get; set; }
    // "ts" = MPEG-2 Transport Stream (HLS segments can be concatenated byte-for-byte); "mp4" = fragmented MP4/CMAF,
    // where an init segment (moov) must come first and the media fragments (moof+mdat) are appended after it.
    /// <summary>Container of the assembled output: "ts", "mp4", "webm", "aac", "mp3"…</summary>
    public string Container { get; set; } = "mp4";

    public abstract int CapturedCount { get; }
    public abstract int? TotalCount { get; }
    public abstract double? Coverage { get; }
    public abstract long CapturedBytes { get; }
    public bool HasData => CapturedCount > 0;

    /// <summary>Takes ownership of the piece if it belongs to this track and adds something new.</summary>
    public abstract PieceMatch TryAccept(CapturedPiece piece);

    public abstract IEnumerable<CapturedPiece> Pieces { get; }

    /// <summary>Snapshot of what to write. <paramref name="maxSegments"/> limits it (for thumbnails).</summary>
    public abstract TrackPlan Plan(int maxSegments = int.MaxValue);

    /// <summary>The initialization section, if one has been captured (to look for encryption boxes).</summary>
    public virtual PieceSlice? InitSlice => null;

    public string Label
    {
        get
        {
            var parts = new List<string>();
            if (Kind == MediaTrackKind.Audio)
            {
                parts.Add(Name ?? Language ?? "Audio");
            }
            else if (Width > 0 && Height > 0)
            {
                parts.Add($"{Width}×{Height}");
            }
            else if (Name is not null)
            {
                parts.Add(Name);
            }

            if (Bandwidth > 0)
            {
                parts.Add(FormatBitrate(Bandwidth));
            }

            if (Codecs is not null)
            {
                // Codec strings look like "avc1.64001f,mp4a.40.2" (RFC 6381): keep the first codec's family, e.g. "avc1".
                parts.Add(Codecs.Split(',')[0].Split('.')[0]);
            }

            if (parts.Count == 0)
            {
                parts.Add(Kind == MediaTrackKind.Muxed ? "Stream" : Kind.ToString());
            }

            return string.Join(" · ", parts);
        }
    }

    public static string FormatBitrate(long bps) => bps >= 1_000_000
        ? (bps / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps"
        : (bps / 1000).ToString(CultureInfo.InvariantCulture) + " kbps";
}

/// <summary>A track made of an ordered list of segments (HLS media playlist, DASH template or list).</summary>
internal sealed class SegmentListTrack : MediaTrack
{
    private readonly List<SegmentRef> _segments = new();
    // Segments are identified by URL plus byte offset (see KeyOf). Several segments can share one URL when a
    // playlist uses byte ranges, so URL -> list of indexes is kept too for matching incoming responses.
    private readonly Dictionary<string, int> _indexByKey = new();
    private readonly Dictionary<string, List<int>> _indexesByUrl = new();
    private readonly Dictionary<int, PieceSlice> _captured = new();
    private readonly List<CapturedPiece> _pieces = new();
    private SegmentRef? _init;
    private PieceSlice? _initCaptured;

    /// <summary>Length of the whole track, if the format declares it but no bitrate (SABR); otherwise 0.</summary>
    public long DurationMs { get; init; }

    public bool HasSegmentList => _segments.Count > 0;
    public override int CapturedCount => _captured.Count;
    public override int? TotalCount => _segments.Count;
    public override double? Coverage => _segments.Count == 0 ? null : _captured.Count / (double)_segments.Count;
    public override long CapturedBytes => _captured.Values.Sum(s => s.Length) + (_initCaptured?.Length ?? 0);
    public override IEnumerable<CapturedPiece> Pieces => _pieces;
    public override PieceSlice? InitSlice => _initCaptured;

    /// <summary>Sets or extends the segment list. Live playlists are re-fetched; new segments are appended.</summary>
    public void UpdateSegments(IEnumerable<SegmentRef> segments, SegmentRef? init)
    {
        // Live playlists slide: each refetch repeats recent segments, so already-known ones (by key) are skipped.
        _init ??= init;
        foreach (var segment in segments)
        {
            var key = KeyOf(segment);
            if (_indexByKey.ContainsKey(key))
            {
                continue;
            }

            int index = _segments.Count;
            _segments.Add(segment);
            _indexByKey[key] = index;
            if (!_indexesByUrl.TryGetValue(segment.Url, out var list))
            {
                _indexesByUrl[segment.Url] = list = new();
            }

            list.Add(index);
        }
    }

    private static string KeyOf(SegmentRef s) => s.Offset is { } o ? $"{s.Url}@{o}" : s.Url;

    public override PieceMatch TryAccept(CapturedPiece piece)
    {
        if (!piece.Complete)
        {
            return PieceMatch.None;
        }

        bool matched = false, added = false;

        // Keep the first copy of each segment; players re-fetch segments after seeking or rebuffering.
        // Only fully downloaded responses (Complete) are used; an aborted download would corrupt the output.
        if (_init is not null && piece.Url == _init.Url && Slice(_init, piece) is { } initSlice)
        {
            matched = true;
            if (_initCaptured is null)
            {
                _initCaptured = initSlice;
                added = true;
            }
        }

        if (_indexesByUrl.TryGetValue(piece.Url, out var indexes))
        {
            foreach (int index in indexes)
            {
                if (Slice(_segments[index], piece) is not { } slice)
                {
                    continue;
                }

                matched = true;
                if (_captured.TryAdd(index, slice))
                {
                    added = true;
                }
            }
        }

        if (!matched)
        {
            return PieceMatch.None;
        }

        if (!added)
        {
            return PieceMatch.Duplicate;
        }

        _pieces.Add(piece);
        return PieceMatch.Accepted;
    }

    /// <summary>The part of <paramref name="piece"/> that holds <paramref name="segment"/>, if it's all there.</summary>
    private static PieceSlice? Slice(SegmentRef segment, CapturedPiece piece)
    {
        // No byte range: the segment is a whole resource, so the piece must be a complete response.
        // With a range, the captured body must cover [offset, offset+length) of the resource.
        if (segment.Offset is not { } offset || segment.Length is not { } length)
        {
            return piece.IsWholeResource ? new PieceSlice(piece, 0, piece.Length) : null;
        }

        if (piece.Start <= offset && piece.End >= offset + length)
        {
            return new PieceSlice(piece, offset - piece.Start, length);
        }

        return null;
    }

    public override TrackPlan Plan(int maxSegments = int.MaxValue)
    {
        var slices = new List<PieceSlice>();
        if (_initCaptured is not null)
        {
            slices.Add(_initCaptured);
        }
        else if (_init is not null)
        {
            return new TrackPlan(Container, [], _segments.Count, _segments.Count,
                "The stream's initialization segment wasn't captured, so it can't be rebuilt. Reload the page and play it again.");
        }

        // Output spans from the first to the last captured segment. Gaps inside that span are counted as "missing";
        // segments before/after it simply weren't played (e.g. the viewer started mid-video).
        int written = 0, missing = 0, first = -1, last = -1;
        for (int i = 0; i < _segments.Count; i++)
        {
            if (!_captured.ContainsKey(i))
            {
                continue;
            }

            if (first < 0)
            {
                first = i;
            }

            last = i;
        }
        for (int i = Math.Max(first, 0); i <= last && written < maxSegments; i++)
        {
            if (_captured.TryGetValue(i, out var slice))
            {
                slices.Add(slice);
                written++;
            }
            else
            {
                missing++;
            }
        }
        int notPlayed = _segments.Count - _captured.Count;
        string? warning = notPlayed > 0
            ? $"{notPlayed} of {_segments.Count} segments weren't captured (parts of the video that weren't played or buffered). The saved file skips them."
            : null;
        return new TrackPlan(Container, slices, missing, _segments.Count, warning);
    }
}

/// <summary>A single file fetched whole or in byte ranges (progressive MP4, DASH SegmentBase).</summary>
internal sealed class RangeFileTrack : MediaTrack
{
    private readonly List<CapturedPiece> _pieces = new();

    public required string Url { get; init; }
    public long? TotalLength { get; private set; }

    public override int CapturedCount => _pieces.Count;
    public override int? TotalCount => null;
    public override IEnumerable<CapturedPiece> Pieces => _pieces;
    public override long CapturedBytes => CoveredBytes();
    public override double? Coverage => TotalLength is > 0 ? Math.Min(1, CoveredBytes() / (double)TotalLength.Value) : null;
    // Complete means bytes 0..TotalLength are all present without gaps (a player may only fetch the middle,
    // or the MP4 "moov" index at the end, so gaps are common).
    public bool IsComplete => TotalLength is { } total && ContiguousPrefix() >= total;

    public override PieceMatch TryAccept(CapturedPiece piece)
    {
        if (piece.Url != Url || piece.Length == 0)
        {
            return PieceMatch.None;
        }

        if (piece.TotalLength is { } total)
        {
            TotalLength = total;
        }

        if (Intervals().Any(i => i.Start <= piece.Start && i.End >= piece.End))
        {
            return PieceMatch.Duplicate;
        }

        _pieces.Add(piece);
        return PieceMatch.Accepted;
    }

    // Merges the captured byte ranges into disjoint [Start, End) intervals (classic interval-union sweep over sorted starts).
    private List<(long Start, long End)> Intervals()
    {
        var merged = new List<(long Start, long End)>();
        foreach (var p in _pieces.OrderBy(p => p.Start))
        {
            if (merged.Count > 0 && p.Start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, p.End));
            }
            else
            {
                merged.Add((p.Start, p.End));
            }
        }
        return merged;
    }

    private long CoveredBytes() => Intervals().Sum(i => i.End - i.Start);

    private long ContiguousPrefix()
    {
        var intervals = Intervals();
        return intervals.Count > 0 && intervals[0].Start == 0 ? intervals[0].End : 0;
    }

    public override TrackPlan Plan(int maxSegments = int.MaxValue)
    {
        // Write the contiguous run of bytes from offset 0, choosing pieces that reach furthest.
        // Overlapping range responses are common (players re-request ranges), so at each position pick the
        // piece that extends the output the furthest. For thumbnails only the first 4 MB is needed.
        long limit = maxSegments == int.MaxValue ? long.MaxValue : 4L * 1024 * 1024;
        var slices = new List<PieceSlice>();
        long position = 0;
        while (position < limit)
        {
            var piece = _pieces.Where(p => p.Start <= position && p.End > position).MaxBy(p => p.End);
            if (piece is null)
            {
                break;
            }

            long length = Math.Min(piece.End, limit) - position;
            slices.Add(new PieceSlice(piece, position - piece.Start, length));
            position += length;
        }

        string? warning = null;
        if (maxSegments == int.MaxValue && !IsComplete)
        {
            warning = TotalLength is { } total
                ? $"Only the first {BodyFormatter.FormatSize(position)} of {BodyFormatter.FormatSize(total)} was captured, so the saved file is cut short and may not play."
                : "The full size of this file is unknown, so the saved copy may be incomplete.";
        }
        return new TrackPlan(Container, slices, 0, 1, warning);
    }
}
