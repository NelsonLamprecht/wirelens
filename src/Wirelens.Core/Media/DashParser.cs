using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Wirelens.Core.Media;

internal sealed class DashRepresentation
{
    public required string Id { get; init; }
    public required MediaTrackKind Kind { get; init; }
    // Bandwidth is in bits per second (same unit as HLS BANDWIDTH).
    public long Bandwidth { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string? Codecs { get; init; }
    public string? Language { get; init; }
    public string MimeType { get; init; } = "";
    public SegmentRef? Init { get; init; }
    /// <summary>Explicit segment list (SegmentTemplate expanded, or SegmentList).</summary>
    public List<SegmentRef>? Segments { get; init; }
    /// <summary>Whole-file representation (SegmentBase / BaseURL only), fetched in byte ranges.</summary>
    public string? SingleFileUrl { get; init; }
}

internal sealed class DashManifest
{
    public bool IsDynamic { get; set; }
    // True if any ContentProtection element exists (DRM such as Widevine/PlayReady, or CENC), meaning
    // segments are encrypted and cannot be played from a plain copy.
    public bool IsProtected { get; set; }
    public TimeSpan? Duration { get; set; }
    public int PeriodCount { get; set; }
    public List<DashRepresentation> Representations { get; } = new();
}

/// <summary>
/// Parses static MPEG-DASH manifests (first period) into explicit per-representation segment lists.
/// Supports SegmentTemplate (with SegmentTimeline or fixed duration), SegmentList and single-file
/// representations.
/// </summary>
internal static partial class DashParser
{
    // Safety cap so a huge or malicious timeline (e.g. r="1000000000") can't exhaust memory.
    private const int MaxSegmentsPerTrack = 200_000;

    public static DashManifest Parse(string text, string mpdUrl)
    {
        // MPD files are namespaced XML (urn:mpeg:dash:schema:mpd:2011); element lookups here compare LocalName
        // only, so the namespace and its version don't matter.
        var doc = XDocument.Parse(text);
        var mpd = doc.Root ?? throw new FormatException("Empty MPD.");
        if (mpd.Name.LocalName != "MPD")
        {
            throw new FormatException("Not a DASH manifest.");
        }

        var manifest = new DashManifest
        {
            // type="dynamic" is a live manifest (segments keep appearing); "static" is on-demand.
            IsDynamic = string.Equals((string?)mpd.Attribute("type"), "dynamic", StringComparison.OrdinalIgnoreCase),
            // Durations are ISO 8601, e.g. "PT1H2M3.5S".
            Duration = ParseDuration((string?)mpd.Attribute("mediaPresentationDuration")),
        };

        var periods = Children(mpd, "Period").ToList();
        manifest.PeriodCount = periods.Count;
        // A Period is a time slice of the presentation (ads, chapters); only the first is expanded.
        var period = periods.FirstOrDefault();
        if (period is null)
        {
            return manifest;
        }

        var periodDuration = ParseDuration((string?)period.Attribute("duration")) ?? manifest.Duration;
        // BaseURL cascades: the MPD URL is the root, and BaseURL elements at MPD, Period, AdaptationSet and
        // Representation level each resolve relative to the level above, so segment URLs are built outward in.
        string mpdBase = ResolveBase(mpdUrl, mpd);
        string periodBase = ResolveBase(mpdBase, period);

        foreach (var set in Children(period, "AdaptationSet"))
        {
            string setBase = ResolveBase(periodBase, set);
            // An AdaptationSet groups interchangeable Representations (e.g. all video qualities, or one audio language).
            if (Children(set, "ContentProtection").Any())
            {
                manifest.IsProtected = true;
            }

            foreach (var rep in Children(set, "Representation"))
            {
                if (Children(rep, "ContentProtection").Any())
                {
                    manifest.IsProtected = true;
                }

                string mime = Attr(rep, "mimeType") ?? Attr(set, "mimeType") ?? "";
                string contentType = Attr(set, "contentType") ?? (mime.Contains('/') ? mime[..mime.IndexOf('/')] : "");
                MediaTrackKind? kind = contentType switch
                {
                    "video" => MediaTrackKind.Video,
                    "audio" => MediaTrackKind.Audio,
                    _ => null, // subtitles, thumbnail tiles, etc.
                };
                if (kind is null)
                {
                    continue;
                }

                string repBase = ResolveBase(setBase, rep);
                string id = Attr(rep, "id") ?? $"rep{manifest.Representations.Count}";
                long bandwidth = ParseLong(Attr(rep, "bandwidth"));

                // Attributes may be declared on the AdaptationSet and overridden per Representation; there are
                // three ways to describe segments: SegmentTemplate, SegmentList, or neither (single file via BaseURL/SegmentBase).
                var template = Merge(Child(set, "SegmentTemplate"), Child(rep, "SegmentTemplate"));
                var list = Child(rep, "SegmentList") ?? Child(set, "SegmentList");

                SegmentRef? init = null;
                List<SegmentRef>? segments = null;
                string? singleFile = null;

                if (template is not null)
                {
                    (init, segments) = ExpandTemplate(template, repBase, id, bandwidth, periodDuration);
                }
                else if (list is not null)
                {
                    (init, segments) = ExpandList(list, repBase);
                }
                // No segment description: the representation is one whole file (read in byte ranges), but only if
                // a BaseURL actually pointed somewhere other than the manifest itself.
                else if (repBase != mpdUrl)
                {
                    singleFile = repBase;
                }

                manifest.Representations.Add(new DashRepresentation
                {
                    Id = id,
                    Kind = kind.Value,
                    Bandwidth = bandwidth,
                    Width = (int)ParseLong(Attr(rep, "width") ?? Attr(set, "width")),
                    Height = (int)ParseLong(Attr(rep, "height") ?? Attr(set, "height")),
                    Codecs = Attr(rep, "codecs") ?? Attr(set, "codecs"),
                    Language = Attr(set, "lang"),
                    MimeType = mime,
                    Init = init,
                    Segments = segments,
                    SingleFileUrl = singleFile,
                });
            }
        }

        return manifest;
    }

    // ---------------------------------------------------------------- SegmentTemplate

    /// <summary>Combines AdaptationSet- and Representation-level templates (the latter wins per attribute).</summary>
    private static XElement? Merge(XElement? outer, XElement? inner)
    {
        if (outer is null)
        {
            return inner;
        }

        if (inner is null)
        {
            return outer;
        }

        var merged = new XElement(inner.Name);
        foreach (var a in outer.Attributes())
        {
            merged.SetAttributeValue(a.Name, a.Value);
        }

        foreach (var a in inner.Attributes())
        {
            merged.SetAttributeValue(a.Name, a.Value);
        }

        var timeline = Child(inner, "SegmentTimeline") ?? Child(outer, "SegmentTimeline");
        if (timeline is not null)
        {
            merged.Add(new XElement(timeline));
        }

        return merged;
    }

    // Turns a SegmentTemplate into a concrete segment list. Two flavours: a SegmentTimeline (explicit durations)
    // or a fixed "duration" with segments numbered from startNumber until the period ends.
    private static (SegmentRef? Init, List<SegmentRef>? Segments) ExpandTemplate(
        XElement template, string baseUrl, string repId, long bandwidth, TimeSpan? periodDuration)
    {
        string? media = Attr(template, "media");
        string? initialization = Attr(template, "initialization");
        long startNumber = Attr(template, "startNumber") is { } sn ? ParseLong(sn) : 1;
        // Timescale = ticks per second for all time values (t, d, duration); defaults to 1 per the spec.
        long timescale = Math.Max(1, Attr(template, "timescale") is { } ts ? ParseLong(ts) : 1);

        SegmentRef? init = initialization is null
            ? null
            : new SegmentRef(MediaUrl.Resolve(baseUrl, Substitute(initialization, repId, bandwidth, 0, 0)), null, null);
        if (media is null)
        {
            return (init, null);
        }

        var segments = new List<SegmentRef>();
        var timeline = Child(template, "SegmentTimeline");
        long? periodEnd = periodDuration is { } pd ? (long)(pd.TotalSeconds * timescale) : null;

        if (timeline is not null)
        {
            var entries = Children(timeline, "S").ToList();
            // SegmentTimeline: each S element is "d" ticks long, optionally starts at "t" (otherwise it follows the
            // previous segment), and repeats "r" extra times (so r=2 means 3 segments in total).
            long time = 0, number = startNumber;
            for (int i = 0; i < entries.Count && segments.Count < MaxSegmentsPerTrack; i++)
            {
                var s = entries[i];
                if (Attr(s, "t") is { } t)
                {
                    time = ParseLong(t);
                }

                long d = ParseLong(Attr(s, "d"));
                if (d <= 0)
                {
                    break;
                }

                long repeat = ParseLong(Attr(s, "r")); // missing or malformed => 0 (no repeats)
                if (repeat < 0)
                {
                    // Repeat until the next entry's start time or the end of the period.
                    // (r="-1" means "repeat until the next S starts", so work out how many segments fit.)
                    long? until = i + 1 < entries.Count && Attr(entries[i + 1], "t") is { } nt ? ParseLong(nt) : periodEnd;
                    repeat = until is { } u ? Math.Max(0, (long)Math.Ceiling((u - time) / (double)d) - 1) : 0;
                }
                for (long k = 0; k <= repeat && segments.Count < MaxSegmentsPerTrack; k++)
                {
                    segments.Add(new SegmentRef(
                        MediaUrl.Resolve(baseUrl, Substitute(media, repId, bandwidth, number, time)), null, null, d / (double)timescale));
                    time += d;
                    number++;
                }
            }
        }
        else if (Attr(template, "duration") is { } durationText && periodDuration is { } total)
        {
            long duration = ParseLong(durationText);
            if (duration > 0)
            {
                long count = (long)Math.Ceiling(total.TotalSeconds * timescale / duration);
                for (long i = 0; i < count && segments.Count < MaxSegmentsPerTrack; i++)
                {
                    long number = startNumber + i;
                    segments.Add(new SegmentRef(
                        MediaUrl.Resolve(baseUrl, Substitute(media, repId, bandwidth, number, i * duration)), null, null, duration / (double)timescale));
                }
            }
        }

        return (init, segments.Count > 0 ? segments : null);
    }

    // Matches DASH template identifiers like $Number$, $Time$, $RepresentationID$, and $Number%05d$ (printf-style
    // zero-padded width). "$$" (empty identifier) is the escape for a literal dollar sign.
    [GeneratedRegex(@"\$(\w*)(?:%0(\d+)[diuxX])?\$")]
    private static partial Regex TemplateIdentifier();

    internal static string Substitute(string template, string repId, long bandwidth, long number, long time) =>
        TemplateIdentifier().Replace(template, m =>
        {
            int width = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            // Only the zero-padding width of the printf format is honoured (the d/i/u/x/X conversion is not).
            string Pad(long v) => v.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');
            return m.Groups[1].Value switch
            {
                "" => "$",
                // (empty identifier = the "$$" escape)
                "RepresentationID" => repId,
                "Number" => Pad(number),
                "Bandwidth" => Pad(bandwidth),
                "Time" => Pad(time),
                _ => m.Value,
                // (unknown identifiers are left untouched)
            };
        });

    // ---------------------------------------------------------------- SegmentList

    private static (SegmentRef? Init, List<SegmentRef>? Segments) ExpandList(XElement list, string baseUrl)
    {
        SegmentRef? init = null;
        if (Child(list, "Initialization") is { } initElement)
        {
            var source = Attr(initElement, "sourceURL");
            var (offset, length) = ParseRange(Attr(initElement, "range"));
            init = new SegmentRef(source is null ? baseUrl : MediaUrl.Resolve(baseUrl, source), offset, length);
        }

        var segments = new List<SegmentRef>();
        foreach (var seg in Children(list, "SegmentURL"))
        {
            var media = Attr(seg, "media");
            var (offset, length) = ParseRange(Attr(seg, "mediaRange"));
            segments.Add(new SegmentRef(media is null ? baseUrl : MediaUrl.Resolve(baseUrl, media), offset, length));
        }
        return (init, segments.Count > 0 ? segments : null);
    }

    private static (long? Offset, long? Length) ParseRange(string? range)
    {
        if (range is null)
        {
            return (null, null);
        }

        // DASH/HTTP style inclusive "first-last" byte range; converted to (offset, length), hence the +1.
        var parts = range.Split('-');
        if (parts.Length != 2)
        {
            return (null, null);
        }

        long start = ParseLong(parts[0]);
        if (parts[1].Length == 0)
        {
            // Open-ended "first-" range: the length isn't known.
            return (start, null);
        }

        long end = ParseLong(parts[1]);
        return end >= start ? (start, end - start + 1) : (null, null);
    }

    // ---------------------------------------------------------------- helpers

    // BaseURL is resolved against the enclosing level's URL (it may be relative or absolute).
    private static string ResolveBase(string current, XElement element) =>
        Child(element, "BaseURL") is { } b && !string.IsNullOrWhiteSpace(b.Value)
            ? MediaUrl.Resolve(current, b.Value)
            : current;

    private static IEnumerable<XElement> Children(XElement e, string localName) =>
        e.Elements().Where(c => c.Name.LocalName == localName);

    private static XElement? Child(XElement e, string localName) => Children(e, localName).FirstOrDefault();

    private static string? Attr(XElement e, string name) => (string?)e.Attribute(name);

    private static long ParseLong(string? s) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    // ISO 8601 duration: P[nY][nM][nD][T[nH][nM][nS]]. Note "M" means months before the "T" and minutes after it.
    [GeneratedRegex(@"^P(?:(?<y>[\d.]+)Y)?(?:(?<mo>[\d.]+)M)?(?:(?<d>[\d.]+)D)?(?:T(?:(?<h>[\d.]+)H)?(?:(?<mi>[\d.]+)M)?(?:(?<s>[\d.]+)S)?)?$")]
    private static partial Regex IsoDuration();

    internal static TimeSpan? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var m = IsoDuration().Match(text.Trim());
        if (!m.Success)
        {
            return null;
        }

        double Part(string g) => m.Groups[g].Success ? double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        // Calendar units are approximated (365-day year, 30-day month); real manifests only use H/M/S.
        double seconds = Part("y") * 365 * 86400 + Part("mo") * 30 * 86400 + Part("d") * 86400 +
                         Part("h") * 3600 + Part("mi") * 60 + Part("s");
        return TimeSpan.FromSeconds(seconds);
    }
}
