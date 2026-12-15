using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Wirelens.Core.Media;

internal sealed class DashRepresentation
{
    public required string Id { get; init; }
    public required MediaTrackKind Kind { get; init; }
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
    private const int MaxSegmentsPerTrack = 200_000;

    public static DashManifest Parse(string text, string mpdUrl)
    {
        var doc = XDocument.Parse(text);
        var mpd = doc.Root ?? throw new FormatException("Empty MPD.");
        if (mpd.Name.LocalName != "MPD")
        {
            throw new FormatException("Not a DASH manifest.");
        }

        var manifest = new DashManifest
        {
            IsDynamic = string.Equals((string?)mpd.Attribute("type"), "dynamic", StringComparison.OrdinalIgnoreCase),
            Duration = ParseDuration((string?)mpd.Attribute("mediaPresentationDuration")),
        };

        var periods = Children(mpd, "Period").ToList();
        manifest.PeriodCount = periods.Count;
        var period = periods.FirstOrDefault();
        if (period is null)
        {
            return manifest;
        }

        var periodDuration = ParseDuration((string?)period.Attribute("duration")) ?? manifest.Duration;
        string mpdBase = ResolveBase(mpdUrl, mpd);
        string periodBase = ResolveBase(mpdBase, period);

        foreach (var set in Children(period, "AdaptationSet"))
        {
            string setBase = ResolveBase(periodBase, set);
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

    private static (SegmentRef? Init, List<SegmentRef>? Segments) ExpandTemplate(
        XElement template, string baseUrl, string repId, long bandwidth, TimeSpan? periodDuration)
    {
        string? media = Attr(template, "media");
        string? initialization = Attr(template, "initialization");
        long startNumber = Attr(template, "startNumber") is { } sn ? ParseLong(sn) : 1;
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

                long repeat = Attr(s, "r") is { } r ? long.Parse(r, CultureInfo.InvariantCulture) : 0;
                if (repeat < 0)
                {
                    // Repeat until the next entry's start time or the end of the period.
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

    [GeneratedRegex(@"\$(\w*)(?:%0(\d+)[diuxX])?\$")]
    private static partial Regex TemplateIdentifier();

    internal static string Substitute(string template, string repId, long bandwidth, long number, long time) =>
        TemplateIdentifier().Replace(template, m =>
        {
            int width = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            string Pad(long v) => v.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');
            return m.Groups[1].Value switch
            {
                "" => "$",
                "RepresentationID" => repId,
                "Number" => Pad(number),
                "Bandwidth" => Pad(bandwidth),
                "Time" => Pad(time),
                _ => m.Value,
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

        var parts = range.Split('-');
        if (parts.Length != 2)
        {
            return (null, null);
        }

        long start = ParseLong(parts[0]);
        long end = ParseLong(parts[1]);
        return (start, end - start + 1);
    }

    // ---------------------------------------------------------------- helpers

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
        double seconds = Part("y") * 365 * 86400 + Part("mo") * 30 * 86400 + Part("d") * 86400 +
                         Part("h") * 3600 + Part("mi") * 60 + Part("s");
        return TimeSpan.FromSeconds(seconds);
    }
}
