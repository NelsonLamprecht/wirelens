using System.Globalization;
using System.Text;
using System.Xml;

namespace Wirelens.Core.Media;

/// <summary>
/// Watches proxied traffic for video and audio, saves the pieces to a disk cache, groups them into
/// media items (one per HLS playlist, DASH manifest, YouTube video or media file), and rebuilds playable files.
/// Only what was actually delivered to the player is captured. Encrypted/DRM streams are detected
/// and marked as protected; they are never decrypted or exported.
/// </summary>
public sealed partial class MediaLibrary : IResponseTap, IDisposable
{
    private const int MaxManifestBytes = 16 * 1024 * 1024;

    // One lock guards all item/track state. Events are raised after leaving the lock (see RaiseChanged callers)
    // so subscribers can call back into the library without deadlocking.
    private readonly object _lock = new();
    private readonly MediaOptions _options;
    private readonly string _cacheDir;
    private readonly string _piecesDir;
    private readonly List<ItemState> _items = new();
    private readonly Dictionary<string, ItemState> _itemsByKey = new();
    // Maps each HLS media-playlist URL (from a master's variants/renditions) to its track, so when the
    // player later fetches that playlist, its segment list lands on the right track.
    private readonly Dictionary<string, (ItemState Item, SegmentListTrack Track)> _hlsTracks = new();
    // Read/updated from several proxy threads without the lock, hence Interlocked at every access.
    private long _cacheBytes;
    private int _nextPiece;
    private int _nextItem;
    private bool _cacheFullWarned;
    private bool _disposed;

    public MediaLibrary(string cacheDirectory, MediaOptions? options = null)
    {
        _options = options ?? new MediaOptions();
        _cacheDir = cacheDirectory;
        _piecesDir = Path.Combine(cacheDirectory, "pieces");
        // The cache only lives for one run; remove anything a previous run left behind.
        try
        {
            if (Directory.Exists(cacheDirectory))
            {
                Directory.Delete(cacheDirectory, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        Directory.CreateDirectory(_piecesDir);
    }

    /// <summary>When false, no new media is saved (already captured items stay).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>ffmpeg used for thumbnails. Set to a located path, or null to skip thumbnails.</summary>
    public string? FfmpegPath { get; set; }

    public long CacheBytes => Interlocked.Read(ref _cacheBytes);
    public long MaxCacheBytes => _options.MaxCacheBytes;

    /// <summary>Raised (on a worker thread) when an item is added or changes.</summary>
    public event Action<MediaItemInfo>? ItemChanged;

    /// <summary>Raised after <see cref="Clear"/>.</summary>
    public event Action? Cleared;

    /// <summary>Raised for conditions the user should know about (e.g. cache full).</summary>
    public event Action<string>? Warning;

    public IReadOnlyList<MediaItemInfo> GetItems()
    {
        lock (_lock)
        {
            return _items.Select(Snapshot).ToList();
        }
    }

    public MediaItemInfo? GetItem(int id)
    {
        lock (_lock)
        {
            return _items.FirstOrDefault(i => i.Id == id) is { } item ? Snapshot(item) : null;
        }
    }

    // ================================================================ capture

    // Explicit interface implementation: only the proxy calls this. Playlists and manifests are buffered whole
    // and parsed on completion; media pieces are streamed straight to disk because they can be large.
    IResponseSink? IResponseTap.OpenSink(Session session)
    {
        if (!Enabled || _disposed)
        {
            return null;
        }

        var role = MediaClassifier.Classify(session);
        switch (role)
        {
            case MediaRole.HlsPlaylist:
            case MediaRole.DashManifest:
                return new ManifestSink(this, role, session);

            case MediaRole.Piece:
            case MediaRole.Sabr:
                if (CacheBytes >= _options.MaxCacheBytes)
                {
                    if (!_cacheFullWarned)
                    {
                        _cacheFullWarned = true;
                        RaiseWarning($"The media cache is full ({BodyFormatter.FormatSize(_options.MaxCacheBytes)}), so new video isn't being captured. Save what you need, then clear captured media.");
                    }
                    return null;
                }
                return role == MediaRole.Sabr ? new SabrSink(this, session) : new PieceSink(this, CreatePiece(session));

            default:
                return null;
        }
    }

    private CapturedPiece CreatePiece(Session session)
    {
        long start = 0;
        long? total = null, expected = null;
        var encoding = session.ResponseHeaders.Get("Content-Encoding");
        if (encoding is not null && encoding.Trim().Equals("identity", StringComparison.OrdinalIgnoreCase))
        {
            encoding = null;
        }

        // For ranged (206) responses the expected size is the range length and the total comes from Content-Range.
        // With Content-Encoding the Content-Length counts compressed bytes, so it is not trusted as the resource size.
        if (session.StatusCode == 206 && ParseContentRange(session.ResponseHeaders.Get("Content-Range")) is { } range)
        {
            start = range.Start;
            expected = range.End - range.Start + 1;
            total = range.Total;
        }
        else if (encoding is null && long.TryParse(session.ResponseHeaders.Get("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            expected = length;
            total = length;
        }

        return new CapturedPiece
        {
            Url = MediaUrl.Normalize(session.Url),
            FilePath = NextPiecePath(),
            ContentType = session.ResponseContentType,
            ContentEncoding = encoding,
            PageUrl = PageOf(session),
            Start = start,
            TotalLength = total,
            ExpectedLength = expected,
        };
    }

    private string NextPiecePath() =>
        Path.Combine(_piecesDir, Interlocked.Increment(ref _nextPiece).ToString(CultureInfo.InvariantCulture) + ".bin");

    private static (long Start, long End, long? Total)? ParseContentRange(string? value)
    {
        // "bytes 0-1023/146515" or "bytes 0-1023/*"
        // (the end is inclusive, and "*" means the total size is unknown)
        if (value is null || !value.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var spec = value[6..].Trim();
        int dash = spec.IndexOf('-'), slash = spec.IndexOf('/');
        if (dash <= 0 || slash < dash)
        {
            return null;
        }

        if (!long.TryParse(spec[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var s) ||
            !long.TryParse(spec[(dash + 1)..slash], NumberStyles.None, CultureInfo.InvariantCulture, out var e))
        {
            return null;
        }

        long? total = long.TryParse(spec[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? t : null;
        return (s, e, total);
    }

    // The Referer/Origin identifies the web page that embedded the player, which gives the video a readable title.
    private static string? PageOf(Session session) =>
        session.RequestHeaders.Get("Referer") ?? session.RequestHeaders.Get("Origin");

    private sealed class ManifestSink(MediaLibrary library, MediaRole role, Session session) : IResponseSink, IDisposable
    {
        private readonly MemoryStream _data = new();
        private bool _tooBig;

        public int MemoryCaptureLimit => MaxManifestBytes;

        public void Write(ReadOnlySpan<byte> data)
        {
            if (_tooBig)
            {
                return;
            }

            if (_data.Length + data.Length > MaxManifestBytes)
            {
                _tooBig = true;
                return;
            }
            _data.Write(data);
        }

        public void Complete(bool success)
        {
            try
            {
                if (success && !_tooBig)
                {
                    library.OnManifest(role, session, _data.ToArray());
                }
            }
            finally
            {
                Dispose();
            }
        }

        public void Dispose() => _data.Dispose();
    }

    private sealed class PieceSink : IResponseSink, IDisposable
    {
        private readonly MediaLibrary _library;
        private readonly CapturedPiece _piece;
        private readonly FileStream _file;

        public PieceSink(MediaLibrary library, CapturedPiece piece)
        {
            _library = library;
            _piece = piece;
            // FileShare.Delete lets "Clear" remove the file even while it's still being written.
            _file = new FileStream(piece.FilePath, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, 81920);
        }

        public int MemoryCaptureLimit => _library._options.InspectorBytes;

        public void Write(ReadOnlySpan<byte> data)
        {
            _file.Write(data);
            _piece.Length += data.Length;
            Interlocked.Add(ref _library._cacheBytes, data.Length);
        }

        public void Complete(bool success)
        {
            Dispose();
            // Complete only if the transfer finished AND the byte count matches what the headers promised;
            // truncated downloads (the player aborted) are not usable and are discarded later.
            _piece.Complete = success && (_piece.ExpectedLength is null || _piece.Length == _piece.ExpectedLength);

            // A compressed body (rare for media) is decompressed now, so lengths, byte ranges and the cache size
            // all describe the real media bytes. Byte ranges of a compressed representation can't be used.
            if (_piece.Complete && _piece.ContentEncoding is not null)
            {
                long before = _piece.Length;
                _piece.Complete = _piece.Start == 0 && _piece.TryDecodeInPlace();
                Interlocked.Add(ref _library._cacheBytes, _piece.Length - before);
            }
            _library.OnPiece(_piece);
        }

        public void Dispose() => _file.Dispose();
    }

    // ================================================================ grouping

    private sealed class ItemState
    {
        public required int Id { get; init; }
        public required MediaFormat Format { get; init; }
        public required string SourceUrl { get; init; }
        public string? PageUrl { get; set; }
        /// <summary>Set when neither URL makes a useful name; otherwise the title comes from them.</summary>
        public string? Title { get; init; }
        public DateTimeOffset FirstSeen { get; } = DateTimeOffset.Now;
        public DateTimeOffset LastUpdated { get; set; } = DateTimeOffset.Now;
        public bool IsProtected { get; set; }
        public string? ProtectionNote { get; set; }
        public bool IsLive { get; set; }
        public string? Unsupported { get; set; }
        public List<MediaTrack> Tracks { get; } = new();
        public string? ThumbnailPath { get; set; }
        public int ThumbnailState { get; set; } // 0 none, 1 pending, 2 done/failed
    }

    // Runs on a proxy worker thread when a playlist/manifest finishes downloading. Parse failures are swallowed
    // because anything with a .m3u8/.mpd-like name or MIME type may not actually be a valid manifest.
    private void OnManifest(MediaRole role, Session session, byte[] raw)
    {
        var decoded = BodyFormatter.Decode(raw, session.ResponseHeaders);
        if (decoded.Error is not null)
        {
            return;
        }

        var text = Encoding.UTF8.GetString(decoded.Bytes);
        var url = MediaUrl.Normalize(session.Url);
        var page = PageOf(session);

        MediaItemInfo? changed = null;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var item = role == MediaRole.HlsPlaylist ? HandleHls(url, text, page) : HandleDash(url, text, page);
                item.LastUpdated = DateTimeOffset.Now;
                changed = Snapshot(item);
            }
            catch (Exception ex) when (ex is FormatException or XmlException or OverflowException or UriFormatException)
            {
                // Not something we understand (or not really a manifest); ignore it.
            }
        }
        if (changed is not null)
        {
            RaiseChanged(changed);
        }
    }

    private ItemState HandleHls(string url, string text, string? page)
    {
        var playlist = HlsParser.Parse(text, url);

        if (playlist.IsMaster)
        {
            var item = GetOrCreate(url, MediaFormat.Hls, page);
            if (playlist.EncryptionMethod is not null)
            {
                MarkEncrypted(item, playlist.EncryptionMethod, playlist.KeyFormat);
            }

            // A master playlist lists variants (video qualities) and renditions (alternate audio etc.). A variant
            // whose AUDIO attribute names a group of separate audio renditions carries video only; otherwise it is muxed.
            var audioGroups = playlist.Renditions
                .Where(r => r.Type.Equals("AUDIO", StringComparison.OrdinalIgnoreCase) && r.GroupId is not null)
                .Select(r => r.GroupId!).ToHashSet();

            foreach (var variant in playlist.Variants)
            {
                if (_hlsTracks.ContainsKey(variant.Url))
                {
                    continue;
                }

                var (width, height) = ParseResolution(variant.Resolution);
                // Audio-only variants (some packagers list the audio rendition as a variant too) come first.
                // (CODECS is checked before the AUDIO group, since an audio-only variant can reference a group too.)
                var kind = IsAudioOnly(variant.Codecs) ? MediaTrackKind.Audio
                    : variant.AudioGroup is not null && audioGroups.Contains(variant.AudioGroup) ? MediaTrackKind.Video
                    : MediaTrackKind.Muxed;
                var track = new SegmentListTrack
                {
                    Key = variant.Url,
                    Kind = kind,
                    Bandwidth = variant.Bandwidth,
                    Width = width,
                    Height = height,
                    Codecs = variant.Codecs,
                };
                item.Tracks.Add(track);
                _hlsTracks[variant.Url] = (item, track);
            }

            foreach (var rendition in playlist.Renditions.Where(r => r.Type.Equals("AUDIO", StringComparison.OrdinalIgnoreCase)))
            {
                if (_hlsTracks.ContainsKey(rendition.Url))
                {
                    continue;
                }

                var track = new SegmentListTrack
                {
                    Key = rendition.Url,
                    Kind = MediaTrackKind.Audio,
                    Name = rendition.Name,
                    Language = rendition.Language,
                };
                item.Tracks.Add(track);
                _hlsTracks[rendition.Url] = (item, track);
            }
            return item;
        }

        // A media playlist: either it was announced by a master playlist seen earlier, or it was opened directly
        // (then it becomes its own standalone item).
        if (!_hlsTracks.TryGetValue(url, out var entry))
        {
            var standalone = GetOrCreate(url, MediaFormat.Hls, page);
            var track = new SegmentListTrack { Key = url, Kind = MediaTrackKind.Muxed };
            standalone.Tracks.Add(track);
            entry = (standalone, track);
            _hlsTracks[url] = entry;
        }

        var (owner, mediaTrack) = entry;
        owner.PageUrl ??= page;
        if (playlist.EncryptionMethod is not null)
        {
            MarkEncrypted(owner, playlist.EncryptionMethod, playlist.KeyFormat);
        }

        if (playlist.Segments.Count > 0)
        {
            // An EXT-X-MAP init section means fragmented MP4; otherwise guess from the segment extension (default: MPEG-TS).
            mediaTrack.Container = playlist.Map is not null ? "mp4" : ContainerFromUrl(playlist.Segments[0].Url);
            if (mediaTrack.Kind == MediaTrackKind.Muxed && mediaTrack.Container is "aac" or "mp3")
            {
                mediaTrack.Kind = MediaTrackKind.Audio;
            }
        }
        mediaTrack.UpdateSegments(playlist.Segments, playlist.Map);
        owner.IsLive = !playlist.Ended;
        return owner;
    }

    private ItemState HandleDash(string url, string text, string? page)
    {
        var manifest = DashParser.Parse(text, url);
        var item = GetOrCreate(url, MediaFormat.Dash, page);

        if (manifest.IsProtected && !item.IsProtected)
        {
            item.IsProtected = true;
            item.ProtectionNote = "This video is DRM-protected (the DASH manifest declares content protection), " +
                                  "so its segments are encrypted. wirelens doesn't decrypt or save protected video.";
        }
        if (manifest.IsDynamic)
        {
            item.IsLive = true;
            // (Dynamic MPDs use time-based segment addressing that isn't expanded here.)
            item.Unsupported = "Live DASH streams aren't supported yet.";
            return item;
        }

        foreach (var rep in manifest.Representations)
        {
            // Representation ids are only unique within a manifest, so key tracks by manifest URL + id.
            var key = url + "#" + rep.Id;
            var existing = item.Tracks.FirstOrDefault(t => t.Key == key);
            string container = rep.MimeType.Contains("webm", StringComparison.OrdinalIgnoreCase) ? "webm" : "mp4";

            if (rep.SingleFileUrl is not null)
            {
                if (existing is null)
                {
                    item.Tracks.Add(new RangeFileTrack
                    {
                        Key = key,
                        Url = rep.SingleFileUrl,
                        Kind = rep.Kind,
                        Bandwidth = rep.Bandwidth,
                        Width = rep.Width,
                        Height = rep.Height,
                        Codecs = rep.Codecs,
                        Language = rep.Language,
                        Container = container,
                    });
                }
            }
            else if (rep.Segments is not null)
            {
                var track = existing as SegmentListTrack;
                if (track is null)
                {
                    track = new SegmentListTrack
                    {
                        Key = key,
                        Kind = rep.Kind,
                        Bandwidth = rep.Bandwidth,
                        Width = rep.Width,
                        Height = rep.Height,
                        Codecs = rep.Codecs,
                        Language = rep.Language,
                        Container = container,
                    };
                    item.Tracks.Add(track);
                }
                track.UpdateSegments(rep.Segments, rep.Init);
            }
        }

        if (item.Tracks.Count == 0)
        {
            item.Unsupported = "This DASH manifest uses a layout wirelens can't follow yet.";
        }

        return item;
    }

    private void OnPiece(CapturedPiece piece)
    {
        MediaItemInfo? changed = null;
        lock (_lock)
        {
            if (_disposed || piece.Length == 0)
            {
                Discard(piece);
                return;
            }

            // Offer the piece to every track, newest items first, until one claims it. Pieces that match
            // nothing may still be a standalone media file (e.g. a progressive MP4) handled below.
            ItemState? owner = null;
            MediaTrack? ownerTrack = null;
            for (int i = _items.Count - 1; i >= 0 && owner is null; i--)
            {
                foreach (var track in _items[i].Tracks)
                {
                    var match = track.TryAccept(piece);
                    if (match == PieceMatch.None)
                    {
                        continue;
                    }

                    if (match == PieceMatch.Duplicate)
                    {
                        // (A repeat fetch after a seek or rebuffer.)
                        Discard(piece); // already have this data
                        return;
                    }
                    owner = _items[i];
                    ownerTrack = track;
                    break;
                }
            }

            if (owner is null && MediaClassifier.LooksLikeStandaloneFile(piece.Url, piece.ContentType))
            {
                owner = GetOrCreate(piece.Url, MediaFormat.File, piece.PageUrl);
                var fileTrack = owner.Tracks.OfType<RangeFileTrack>().FirstOrDefault();
                if (fileTrack is null)
                {
                    var media = BodyFormatter.MediaType(piece.ContentType) ?? "";
                    var ext = MediaClassifier.Extension(piece.Url);
                    bool audio = media.StartsWith("audio/", StringComparison.Ordinal) || ext is ".mp3" or ".m4a" or ".oga" or ".opus" or ".flac" or ".wav";
                    fileTrack = new RangeFileTrack
                    {
                        Key = piece.Url,
                        Url = piece.Url,
                        Kind = audio ? MediaTrackKind.Audio : MediaTrackKind.Muxed,
                        Container = ContainerFromUrlOrType(piece.Url, media),
                    };
                    owner.Tracks.Add(fileTrack);
                }
                if (fileTrack.TryAccept(piece) != PieceMatch.Accepted)
                {
                    Discard(piece);
                    return;
                }
                ownerTrack = fileTrack;
            }

            if (owner is null)
            {
                Discard(piece);
                return;
            }

            owner.PageUrl ??= piece.PageUrl;
            owner.LastUpdated = DateTimeOffset.Now;
            // An fMP4 init section is the one place encryption is declared, so inspect it as soon as it arrives.
            if (ownerTrack?.InitSlice?.Piece == piece)
            {
                InspectInit(owner, ownerTrack);
            }

            // SABR doesn't state a bitrate, so estimate it: bytes captured so far over the playing time they cover.
            if (ownerTrack is SegmentListTrack { DurationMs: > 0, Coverage: > 0 } estimated)
            {
                estimated.Bandwidth = (long)(estimated.CapturedBytes * 8000.0 / (estimated.DurationMs * estimated.Coverage.Value));
            }

            MaybeScheduleThumbnail(owner);
            changed = Snapshot(owner);
        }
        RaiseChanged(changed);
    }

    // Deletes the piece's file and gives its bytes back to the cache budget (they were counted while writing).
    private void Discard(CapturedPiece piece)
    {
        piece.Delete();
        Interlocked.Add(ref _cacheBytes, -piece.Length);
    }

    private ItemState GetOrCreate(string key, MediaFormat format, string? page)
    {
        if (_itemsByKey.TryGetValue(key, out var existing))
        {
            existing.PageUrl ??= page;
            return existing;
        }
        var item = new ItemState { Id = ++_nextItem, Format = format, SourceUrl = key, PageUrl = page };
        _items.Add(item);
        _itemsByKey[key] = item;
        return item;
    }

    private static void MarkEncrypted(ItemState item, string method, string? keyFormat)
    {
        if (item.IsProtected)
        {
            return;
        }

        item.IsProtected = true;
        var how = keyFormat is null ? method : $"{method}, {keyFormat}";
        item.ProtectionNote = $"This stream is encrypted ({how}), so it can't be saved. wirelens doesn't decrypt protected video.";
    }

    /// <summary>Reads what the init section says about the track: whether it is encrypted, and the picture size.</summary>
    private static void InspectInit(ItemState item, MediaTrack track)
    {
        if (track.InitSlice is not { Length: <= 4 * 1024 * 1024 } init)
        {
            return;
        }

        try
        {
            using var ms = new MemoryStream();
            init.CopyTo(ms);
            var info = InitSegment.Inspect(ms.GetBuffer().AsSpan(0, (int)ms.Length));
            if (info.IsEncrypted && !item.IsProtected)
            {
                item.IsProtected = true;
                item.ProtectionNote = "This video's segments are encrypted (Common Encryption / DRM), so they can't be " +
                                      "saved. wirelens doesn't decrypt protected video.";
            }

            // Manifests usually give the size already; SABR doesn't.
            if (track.Width == 0 && track.Height == 0)
            {
                track.Width = info.Width;
                track.Height = info.Height;
            }
        }
        catch (IOException) { }
    }

    // ================================================================ track selection & snapshots

    private static (MediaTrack? Primary, MediaTrack? Audio) Select(ItemState item, string? videoKey, string? audioKey)
    {
        static MediaTrack? Pick(IEnumerable<MediaTrack> tracks) => tracks
            .Where(t => t.HasData)
            // Prefer the track with the most complete capture, bucketed into 5% steps (coverage*20 rounded), so a
            // slightly less complete but higher-quality track still wins; then highest bandwidth, then most bytes.
            .OrderByDescending(t => Math.Round((t.Coverage ?? 0) * 20)) // within ~5%, prefer quality
            .ThenByDescending(t => t.Bandwidth)
            .ThenByDescending(t => t.CapturedBytes)
            .FirstOrDefault();

        var primary = videoKey is not null
            ? item.Tracks.FirstOrDefault(t => t.Key == videoKey && t.Kind != MediaTrackKind.Audio)
            : Pick(item.Tracks.Where(t => t.Kind != MediaTrackKind.Audio));

        // A separate audio track is only needed when the main track is video-only (DASH, or HLS with audio
        // renditions); a muxed track already contains sound.
        MediaTrack? audio = null;
        if (primary is null || primary.Kind == MediaTrackKind.Video)
        {
            audio = audioKey is not null
                ? item.Tracks.FirstOrDefault(t => t.Key == audioKey && t.Kind == MediaTrackKind.Audio)
                : Pick(item.Tracks.Where(t => t.Kind == MediaTrackKind.Audio));
        }
        return (primary, audio);
    }

    private static MediaItemInfo Snapshot(ItemState item)
    {
        var (primary, audio) = Select(item, null, null);
        var tracks = item.Tracks
            .OrderBy(t => t.Kind == MediaTrackKind.Audio)
            .ThenByDescending(t => t.Bandwidth)
            .Select(t => new MediaTrackInfo(t.Key, t.Kind, t.Label, t.Bandwidth, t.CapturedCount, t.TotalCount,
                t.Coverage, t.CapturedBytes, t == primary || t == audio))
            .ToList();

        long bytes = item.Tracks.Sum(t => t.CapturedBytes);
        var main = primary ?? audio;
        double? coverage = main?.Coverage;
        bool canExport = !item.IsProtected && item.Unsupported is null && main is not null;

        var summary = new List<string> { item.Format switch { MediaFormat.Hls => "HLS", MediaFormat.Dash => "DASH", MediaFormat.Sabr => "SABR", _ => item.Tracks.FirstOrDefault()?.Container.ToUpperInvariant() ?? "File" } };
        if (main is not null)
        {
            summary.Add(main.Label);
        }

        if (bytes > 0)
        {
            summary.Add(BodyFormatter.FormatSize(bytes));
        }

        // Coverage >= 0.999 counts as complete to absorb floating-point rounding.
        string status = item.IsProtected ? "Protected"
            : item.Unsupported is not null ? "Not supported"
            : main is null ? "Waiting for video data"
            : item.IsLive ? $"Live · {main.CapturedCount} segments"
            : coverage is >= 0.999 ? "Complete"
            : coverage is { } c ? $"{Math.Floor(c * 100).ToString(CultureInfo.InvariantCulture)}% captured"
            : $"{BodyFormatter.FormatSize(bytes)} captured";

        return new MediaItemInfo(
            item.Id, item.Format, TitleOf(item), HostOf(item.PageUrl ?? item.SourceUrl),
            item.SourceUrl, item.PageUrl, item.FirstSeen, item.LastUpdated, item.IsProtected, item.ProtectionNote,
            item.IsLive, item.Unsupported, tracks, bytes, coverage, item.ThumbnailPath, canExport,
            string.Join(" · ", summary), status);
    }

    private static readonly HashSet<string> s_genericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "index", "master", "playlist", "manifest", "video", "videos", "stream", "main", "prog_index",
        "chunklist", "media", "watch", "embed", "player", "play", "default", "output", "out",
    };

    private static string TitleOf(ItemState item) => item.Title ?? MakeTitle(item.SourceUrl, item.PageUrl);

    private static string MakeTitle(string sourceUrl, string? pageUrl)
    {
        foreach (var candidate in new[] { LastPathPart(pageUrl), LastPathPart(sourceUrl) })
        {
            if (candidate is not null && !s_genericNames.Contains(candidate) && !long.TryParse(candidate, out _))
            {
                return candidate.Replace('-', ' ').Replace('_', ' ');
            }
        }
        return HostOf(pageUrl ?? sourceUrl) + " video";
    }

    private static string? LastPathPart(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var last = uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "";
        return Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(last));
    }

    private static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    private static (int Width, int Height) ParseResolution(string? resolution)
    {
        var parts = resolution?.Split('x', 'X');
        if (parts is { Length: 2 } && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
        {
            return (w, h);
        }

        return (0, 0);
    }

    private static bool IsAudioOnly(string? codecs) =>
        codecs is not null && codecs.Split(',').All(c =>
        {
            var name = c.Trim().ToLowerInvariant();
            return name.StartsWith("mp4a", StringComparison.Ordinal) || name.StartsWith("ac-3", StringComparison.Ordinal) ||
                   name.StartsWith("ec-3", StringComparison.Ordinal) || name is "opus" or "flac" or "mp3" or "vorbis";
        });

    private static string ContainerFromUrl(string url) => MediaClassifier.Extension(url) switch
    {
        ".aac" => "aac",
        ".mp3" => "mp3",
        ".m4s" or ".mp4" or ".m4a" or ".m4v" or ".cmfv" or ".cmfa" or ".fmp4" => "mp4",
        ".webm" => "webm",
        _ => "ts",
    };

    private static string ContainerFromUrlOrType(string url, string media) => MediaClassifier.Extension(url) switch
    {
        ".webm" => "webm",
        ".mkv" => "mkv",
        ".mp3" => "mp3",
        ".ogg" or ".oga" or ".opus" => "ogg",
        ".flac" => "flac",
        ".wav" => "wav",
        ".mpg" or ".mpeg" => "mpg",
        ".mov" => "mov",
        ".mp4" or ".m4v" or ".m4a" or ".3gp" => "mp4",
        _ => media switch
        {
            "video/webm" or "audio/webm" => "webm",
            "audio/mpeg" => "mp3",
            "video/x-matroska" => "mkv",
            "audio/ogg" or "video/ogg" => "ogg",
            _ => "mp4",
        },
    };

    // ================================================================ thumbnails

    private void MaybeScheduleThumbnail(ItemState item)
    {
        var ffmpeg = FfmpegPath;
        if (item.ThumbnailState != 0 || item.IsProtected || ffmpeg is null)
        {
            return;
        }

        var (primary, _) = Select(item, null, null);
        if (primary is null || primary.Kind == MediaTrackKind.Audio)
        {
            return;
        }

        bool enough = primary is RangeFileTrack ? primary.CapturedBytes >= 1024 * 1024 : primary.CapturedCount >= 2;
        if (!enough)
        {
            return;
        }

        // Only the first few segments are needed for a preview frame; Plan() is taken under the lock, but the
        // slow ffmpeg work runs on a background task.
        item.ThumbnailState = 1;
        var plan = primary.Plan(maxSegments: 3);
        int id = item.Id;
        _ = Task.Run(() => CreateThumbnailAsync(id, plan, ffmpeg));
    }

    private async Task CreateThumbnailAsync(int itemId, TrackPlan plan, string ffmpeg)
    {
        string? result = null;
        var dir = Path.Combine(_cacheDir, "thumbs");
        var source = Path.Combine(dir, $"{itemId}.src.{plan.Container}");
        var output = Path.Combine(dir, $"{itemId}.jpg");
        try
        {
            Directory.CreateDirectory(dir);
            if (plan.Slices.Count > 0)
            {
                WritePlan(plan, source);
                var (code, _) = await Ffmpeg.RunAsync(ffmpeg,
                    // -y: overwrite; "thumbnail=30" picks the most representative frame out of each batch of 30 (avoids
                    // black first frames); scale=320:-2 sets width 320 and a height that keeps aspect ratio and stays even
                    // (many codecs need even dimensions); -frames:v 1 writes one image.
                    ["-y", "-i", source, "-vf", "thumbnail=30,scale=320:-2", "-frames:v", "1", output],
                    CancellationToken.None).ConfigureAwait(false);
                if (code == 0 && File.Exists(output))
                {
                    result = output;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
        }
        finally
        {
            try
            {
                File.Delete(source);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        MediaItemInfo? changed = null;
        lock (_lock)
        {
            if (_items.FirstOrDefault(i => i.Id == itemId) is { } item)
            {
                item.ThumbnailState = 2;
                item.ThumbnailPath = result;
                if (result is not null)
                {
                    changed = Snapshot(item);
                }
            }
        }
        if (changed is not null)
        {
            RaiseChanged(changed);
        }
    }

    // ================================================================ export & preview

    /// <summary>
    /// Rebuilds the item from captured pieces and writes a playable file to <see cref="MediaExportRequest.OutputFolder"/>.
    /// With ffmpeg, tracks are combined into one MP4 (or MKV/WebM) without re-encoding; without it, the
    /// rebuilt track files are saved as-is.
    /// </summary>
    public async Task<MediaExportResult> ExportAsync(int itemId, MediaExportRequest request,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        TrackPlan? videoPlan, audioPlan;
        string baseName;
        bool audioMissing;
        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.Id == itemId);
            if (item is null)
            {
                return Fail("This video is no longer in the list.");
            }

            if (item.IsProtected)
            {
                return Fail(item.ProtectionNote ?? "This video is protected and can't be saved.");
            }

            if (item.Unsupported is not null)
            {
                return Fail(item.Unsupported);
            }

            var (primary, audio) = Select(item, request.VideoTrackKey, request.AudioTrackKey);
            if (primary is null && audio is null)
            {
                return Fail("Nothing has been captured for this video yet. Play it first.");
            }

            videoPlan = primary?.Plan();
            audioPlan = audio?.Plan();
            audioMissing = primary?.Kind == MediaTrackKind.Video && audio is null;
            baseName = SafeFileName(request.FileName ?? TitleOf(item)) +
                       " " + item.FirstSeen.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture);
        }

        // Assembling files is blocking disk I/O, so it runs on the thread pool instead of the caller's (UI) thread.
        return await Task.Run(() => BuildAsync(videoPlan, audioPlan, audioMissing, request, baseName, progress, ct), ct).ConfigureAwait(false);
    }

    /// <summary>Builds a temporary playable file for previewing in the app.</summary>
    public Task<MediaExportResult> CreatePreviewAsync(int itemId, string? ffmpegPath, string? videoTrackKey = null,
        string? audioTrackKey = null, CancellationToken ct = default)
    {
        var folder = Path.Combine(_cacheDir, "previews", Guid.NewGuid().ToString("N"));
        return ExportAsync(itemId, new MediaExportRequest(folder, ffmpegPath, videoTrackKey, audioTrackKey, $"preview {itemId}"), null, ct);
    }

    private async Task<MediaExportResult> BuildAsync(TrackPlan? video, TrackPlan? audio, bool audioMissing,
        MediaExportRequest request, string baseName, IProgress<string>? progress, CancellationToken ct)
    {
        var warnings = new List<string>();
        foreach (var plan in new[] { video, audio })
        {
            if (plan is null)
            {
                continue;
            }

            if (plan.Slices.Count == 0)
            {
                return Fail(plan.Warning ?? "Nothing usable was captured for this video.");
            }

            if (plan.Warning is not null)
            {
                warnings.Add(plan.Warning);
            }
        }
        if (audioMissing)
        {
            warnings.Add("No audio track was captured, so the saved file has no sound.");
        }

        var work = Path.Combine(_cacheDir, "work", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(request.OutputFolder);
        try
        {
            progress?.Report("Rebuilding the video from captured pieces…");
            string? videoFile = video is null ? null : Path.Combine(work, "video." + video.Container);
            string? audioFile = audio is null ? null : Path.Combine(work, "audio." + audio.Container);
            if (video is not null)
            {
                WritePlan(video, videoFile!, ct);
            }

            if (audio is not null)
            {
                WritePlan(audio, audioFile!, ct);
            }

            var ffmpeg = Ffmpeg.Locate(request.FfmpegPath);
            if (ffmpeg is not null)
            {
                progress?.Report("Combining into one file with ffmpeg…");
                string ext = OutputExtension(video, audio);
                // Try the preferred container first, then fall back to Matroska, which accepts almost any codec combination.
                foreach (var candidate in ext == ".mkv" ? [".mkv"] : new[] { ext, ".mkv" })
                {
                    var output = UniquePath(request.OutputFolder, baseName, candidate);
                    // Combine without re-encoding: -c copy remuxes the streams into a new container. Video comes from
                    // input 0 and audio from input 1; "0:v?"/"0:a?" use "?" so a missing stream type isn't an error.
                    var args = new List<string> { "-y" };
                    bool separateTracks = videoFile is not null && audioFile is not null;
                    if (separateTracks)
                    {
                        // By default ffmpeg shifts each input to start at 0. If playback began mid-video, the first captured
                        // video and audio segments rarely start at the same moment, so that would put them out of sync.
                        // Keep the original timestamps here; make_zero below then shifts both tracks by the same amount.
                        args.Add("-copyts");
                    }

                    if (videoFile is not null)
                    {
                        args.Add("-i");
                        args.Add(videoFile);
                    }
                    if (audioFile is not null)
                    {
                        args.Add("-i");
                        args.Add(audioFile);
                    }
                    if (separateTracks)
                    {
                        args.AddRange(["-map", "0:v:0", "-map", "1:a:0", "-avoid_negative_ts", "make_zero"]);
                    }
                    else
                    {
                        args.AddRange(["-map", "0:v?", "-map", "0:a?"]);
                    }

                    args.AddRange(["-c", "copy"]);
                    if (candidate is ".mp4" or ".m4a")
                    {
                        // +faststart moves the MP4 index (moov) to the start so playback can begin before the whole file loads.
                        args.AddRange(["-movflags", "+faststart"]);
                    }

                    args.Add(output);

                    var (code, errors) = await Ffmpeg.RunAsync(ffmpeg, args, ct).ConfigureAwait(false);
                    if (code == 0 && File.Exists(output) && new FileInfo(output).Length > 0)
                    {
                        return Succeed(output, [output], warnings);
                    }

                    try
                    {
                        File.Delete(output);
                    }
                    catch (IOException) { }
                    if (candidate == ".mkv" || ext == ".mkv")
                    {
                        warnings.Add("ffmpeg couldn't combine the tracks (" + FirstLine(errors) + "), so the pieces were saved as-is.");
                    }
                }
            }

            // No ffmpeg (or it failed): save the rebuilt tracks directly.
            // (Concatenated MPEG-TS segments are a valid .ts file; an init segment plus fMP4 fragments is a valid fragmented .mp4.)
            var files = new List<string>();
            if (videoFile is not null)
            {
                var target = UniquePath(request.OutputFolder, baseName + (audioFile is not null ? " video" : ""), RawExtension(video!, MediaTrackKind.Video));
                File.Move(videoFile, target);
                files.Add(target);
            }
            if (audioFile is not null)
            {
                var target = UniquePath(request.OutputFolder, baseName + (videoFile is not null ? " audio" : ""), RawExtension(audio!, MediaTrackKind.Audio));
                File.Move(audioFile, target);
                files.Add(target);
            }
            if (ffmpeg is null && files.Count > 1)
            {
                warnings.Insert(0, "Video and audio were saved as separate files. Set up ffmpeg to combine them into one MP4 automatically.");
            }
            else if (ffmpeg is null && video?.Container == "ts")
            {
                warnings.Insert(0, "Saved as an MPEG-TS (.ts) file. Set up ffmpeg to get an MP4 instead.");
            }

            return Succeed(files[0], files, warnings);
        }
        catch (OperationCanceledException)
        {
            return Fail("Cancelled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Fail("Couldn't save the video: " + ex.Message);
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void WritePlan(TrackPlan plan, string path, CancellationToken ct = default)
    {
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
        foreach (var slice in plan.Slices)
        {
            ct.ThrowIfCancellationRequested();
            slice.CopyTo(output);
        }
    }

    private static string OutputExtension(TrackPlan? video, TrackPlan? audio)
    {
        // WebM only allows VP8/VP9/AV1 + Vorbis/Opus, so mixing it with other containers needs Matroska instead.
        var containers = new[] { video?.Container, audio?.Container }.Where(c => c is not null).ToList();
        if (video is null)
        {
            return audio!.Container switch { "mp3" => ".mp3", "webm" => ".webm", "ogg" => ".ogg", "flac" => ".flac", "wav" => ".wav", _ => ".m4a" };
        }

        if (containers.All(c => c == "webm"))
        {
            return ".webm";
        }

        if (containers.Any(c => c is "webm" or "mkv" or "ogg"))
        {
            return ".mkv";
        }

        return ".mp4";
    }

    private static string RawExtension(TrackPlan plan, MediaTrackKind kind) => plan.Container switch
    {
        "mp4" => kind == MediaTrackKind.Audio ? ".m4a" : ".mp4",
        var c => "." + c,
    };

    private static string UniquePath(string folder, string baseName, string extension)
    {
        var path = Path.Combine(folder, baseName + extension);
        for (int n = 2; File.Exists(path); n++)
        {
            path = Path.Combine(folder, $"{baseName} {n}{extension}");
        }

        return path;
    }

    /// <summary>Keeps letters, digits, spaces and . _ - so the name is safe everywhere.</summary>
    private static string SafeFileName(string name)
    {
        var sb = new StringBuilder();
        foreach (char ch in name)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is ' ' or '.' or '_' or '-' ? ch : ' ');
        }

        var cleaned = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80].Trim();
        }

        return cleaned.Length == 0 ? "video" : cleaned;
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "unknown error";
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    private static MediaExportResult Fail(string message) => new(false, null, [], message);

    private static MediaExportResult Succeed(string output, IReadOnlyList<string> files, List<string> warnings) =>
        new(true, output, files, warnings.Count == 0 ? "Saved." : string.Join(" ", warnings.Distinct()));

    // ================================================================ housekeeping

    /// <summary>Forgets every captured item and deletes the cached pieces (saved exports are untouched).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            foreach (var item in _items)
            {
                foreach (var track in item.Tracks)
                {
                    foreach (var piece in track.Pieces)
                    {
                        piece.Delete();
                    }
                }
            }

            _items.Clear();
            _itemsByKey.Clear();
            _hlsTracks.Clear();
            // In-flight downloads still hold open files that Delete() may fail on; FileShare.Delete makes that safe on Windows.
            Interlocked.Exchange(ref _cacheBytes, 0);
            _cacheFullWarned = false;
            foreach (var sub in new[] { "thumbs", "previews", "work" })
            {
                try
                {
                    Directory.Delete(Path.Combine(_cacheDir, sub), recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        try
        {
            Cleared?.Invoke();
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }
        try
        {
            Directory.Delete(_cacheDir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void RaiseChanged(MediaItemInfo info)
    {
        try
        {
            ItemChanged?.Invoke(info);
        }
        catch (Exception) { }
    }

    private void RaiseWarning(string message)
    {
        try
        {
            Warning?.Invoke(message);
        }
        catch (Exception) { }
    }
}
