using System.Globalization;

namespace Wirelens.Core.Media;

// SABR ("Server Adaptive Bitrate") is how YouTube delivers video. Instead of fetching segments by URL, the player
// keeps POSTing its state to one address, and each response carries the next audio and video segments for it,
// wrapped in UMP parts. The player handles the conversation; wirelens only unwraps the segments that pass through.
//
// Segments get made-up "sabr:" URLs so the rest of the library can treat a SABR format like any other segment list.
public sealed partial class MediaLibrary
{
    private const string JoinedLateNote =
        "Capture started after this video did, so its description was missed. Reload the page and play it again.";

    // Segments are a few seconds long, so this allows for videos lasting days. It only guards against bad data.
    private const long MaxSabrSegments = 200_000;

    private static string SabrItemKey(string videoId) => "sabr:" + videoId;

    private static string SabrTrackKey(string videoId, SabrFormatId format) => $"sabr:{videoId}/{format}";

    private static string SabrInitUrl(string trackKey) => trackKey + "/init";

    private static string SabrSegmentUrl(string trackKey, long sequence) =>
        trackKey + "/" + sequence.ToString(CultureInfo.InvariantCulture);

    /// <summary>Unwraps the segments in one SABR response. Each one becomes a <see cref="PieceSink"/> of its own.</summary>
    private sealed class SabrSink : IResponseSink, IUmpHandler, IDisposable
    {
        // Control parts are normally well under a kilobyte.
        private const int MaxControlBytes = 256 * 1024;

        private readonly MediaLibrary _library;
        private readonly string? _page;
        private readonly UmpParser _parser;
        // Payload of the current part, for the small parts that are parsed as a whole.
        private readonly MemoryStream _control = new();
        // Segments that have started but not ended. Audio and video can be interleaved, so there can be several.
        private readonly Dictionary<int, PieceSink> _open = new();
        private int _partType;
        private bool _mediaIdRead;
        private PieceSink? _target;
        private bool _failed;

        public SabrSink(MediaLibrary library, Session session)
        {
            _library = library;
            _page = PageOf(session);
            _parser = new UmpParser(this);
        }

        public int MemoryCaptureLimit => _library._options.InspectorBytes;

        public void Write(ReadOnlySpan<byte> data)
        {
            if (_failed)
            {
                return;
            }

            try
            {
                _parser.Feed(data);
            }
            catch (InvalidDataException)
            {
                // Not the format we expect, so nothing after this point can be trusted.
                _failed = true;
                AbandonOpenSegments();
            }
        }

        public void Complete(bool success)
        {
            // Finished segments were handed over as they ended, so a response that is cut short (the player does this
            // when you seek) only loses the segment that was in progress.
            AbandonOpenSegments();
            Dispose();
        }

        void IUmpHandler.OnPartStart(int type, long size)
        {
            _partType = type;
            _mediaIdRead = false;
            _target = null;
            _control.SetLength(0);
        }

        void IUmpHandler.OnPartData(ReadOnlySpan<byte> data)
        {
            switch (_partType)
            {
                case UmpPartType.Media:
                    if (!_mediaIdRead)
                    {
                        _mediaIdRead = true;
                        _target = _open.GetValueOrDefault(data[0]);
                        data = data[1..];
                    }

                    _target?.Write(data);
                    break;

                case UmpPartType.MediaHeader:
                case UmpPartType.MediaEnd:
                case UmpPartType.LiveMetadata:
                case UmpPartType.FormatInitialization:
                    if (_control.Length + data.Length > MaxControlBytes)
                    {
                        throw new InvalidDataException("UMP control part is too large.");
                    }

                    _control.Write(data);
                    break;
            }
        }

        void IUmpHandler.OnPartEnd()
        {
            var payload = _control.GetBuffer().AsSpan(0, (int)_control.Length);
            switch (_partType)
            {
                case UmpPartType.FormatInitialization:
                    _library.OnSabrFormat(SabrFormatInfo.Parse(payload), _page);
                    break;

                case UmpPartType.LiveMetadata:
                    _library.OnSabrLive(payload, _page);
                    break;

                case UmpPartType.MediaHeader:
                    StartSegment(SabrMediaHeader.Parse(payload));
                    break;

                case UmpPartType.MediaEnd when payload.Length > 0:
                    if (_open.Remove(payload[0], out var finished))
                    {
                        // This checks the length against the header and passes the segment to its track.
                        finished.Complete(success: true);
                    }
                    break;
            }
        }

        private void StartSegment(SabrMediaHeader header)
        {
            // Ids are reused within a response once their segment has ended.
            if (_open.Remove(header.Id, out var unfinished))
            {
                unfinished.Complete(success: false);
            }

            if (_library.CreateSabrPiece(header, _page) is { } piece)
            {
                _open[header.Id] = new PieceSink(_library, piece);
            }
        }

        private void AbandonOpenSegments()
        {
            foreach (var segment in _open.Values)
            {
                segment.Complete(success: false);
            }

            _open.Clear();
            _target = null;
        }

        public void Dispose() => _control.Dispose();
    }

    private void OnSabrFormat(SabrFormatInfo info, string? page)
    {
        if (!IsVideoId(info.VideoId))
        {
            return;
        }

        MediaItemInfo changed;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var item = GetOrCreateSabr(info.VideoId, page);
            var key = SabrTrackKey(info.VideoId, info.Format);
            // Sent once per format and player session, so it repeats when the page is reloaded.
            if (item.Tracks.Any(t => t.Key == key))
            {
                return;
            }

            if (info.SegmentCount is <= 0 or > MaxSabrSegments)
            {
                item.Unsupported ??= "The length of this YouTube video isn't known, so wirelens can't rebuild it.";
            }
            else
            {
                if (item.Unsupported == JoinedLateNote)
                {
                    item.Unsupported = null;
                }

                var track = new SegmentListTrack
                {
                    Key = key,
                    Kind = info.Kind,
                    Container = info.Container,
                    Codecs = info.Codecs,
                    DurationMs = info.DurationMs,
                };
                track.UpdateSegments(
                    Enumerable.Range(1, (int)info.SegmentCount).Select(n => new SegmentRef(SabrSegmentUrl(key, n), null, null)),
                    new SegmentRef(SabrInitUrl(key), null, null));
                item.Tracks.Add(track);
            }

            item.LastUpdated = DateTimeOffset.Now;
            changed = Snapshot(item);
        }
        RaiseChanged(changed);
    }

    private void OnSabrLive(ReadOnlySpan<byte> message, string? page)
    {
        var videoId = "";
        var reader = new ProtoReader(message);
        while (reader.Read())
        {
            if (reader.Field == 6)
            {
                videoId = reader.Text;
            }
        }

        if (!IsVideoId(videoId))
        {
            return;
        }

        MediaItemInfo changed;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            var item = GetOrCreateSabr(videoId, page);
            if (item.IsLive)
            {
                return; // repeated in every response
            }

            item.IsLive = true;
            item.Unsupported = "Live YouTube streams aren't supported yet.";
            changed = Snapshot(item);
        }
        RaiseChanged(changed);
    }

    /// <summary>Where to store a segment that is about to arrive, or null if it isn't wanted.</summary>
    private CapturedPiece? CreateSabrPiece(SabrMediaHeader header, string? page)
    {
        // Without a position a segment can't be placed (some older non-SABR responses are like this). Segments sent in
        // several parts aren't put back together; they count as not captured.
        if (!IsVideoId(header.VideoId) || (!header.IsInit && header.Sequence is null) || header.IsPartial)
        {
            return null;
        }

        var trackKey = SabrTrackKey(header.VideoId, header.Format);
        MediaItemInfo? changed = null;
        lock (_lock)
        {
            if (_disposed)
            {
                return null;
            }

            var item = GetOrCreateSabr(header.VideoId, page);
            if (!item.Tracks.Any(t => t.Key == trackKey))
            {
                // The format was described before wirelens was watching (or before "Clear captured").
                if (item.Tracks.Count == 0 && item.Unsupported is null)
                {
                    item.Unsupported = JoinedLateNote;
                    changed = Snapshot(item);
                }
            }
            else if (!item.IsProtected && item.Unsupported is null && CacheBytes < _options.MaxCacheBytes)
            {
                return new CapturedPiece
                {
                    Url = header.IsInit ? SabrInitUrl(trackKey) : SabrSegmentUrl(trackKey, header.Sequence!.Value),
                    FilePath = NextPiecePath(),
                    ContentEncoding = header.Compression,
                    PageUrl = page,
                    ExpectedLength = header.Length,
                };
            }
        }

        if (changed is not null)
        {
            RaiseChanged(changed);
        }

        return null;
    }

    private ItemState GetOrCreateSabr(string videoId, string? page)
    {
        var key = SabrItemKey(videoId);
        if (_itemsByKey.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var item = new ItemState
        {
            Id = ++_nextItem,
            Format = MediaFormat.Sabr,
            SourceUrl = "https://www.youtube.com/watch?v=" + videoId,
            PageUrl = page,
            // Neither the page address nor the video address contains the video's real title.
            Title = "YouTube " + videoId,
        };
        _items.Add(item);
        _itemsByKey[key] = item;
        return item;
    }

    // Ids end up in a URL that is shown to the user, so only accept the characters YouTube uses.
    private static bool IsVideoId(string id) =>
        id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
