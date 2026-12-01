using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AWXDownloader.Core;

/// <summary>One quality level of a DASH stream: either the picture or the sound.</summary>
public sealed record DashRepresentation(
    string Id, bool IsVideo, long Bandwidth, int Height, string MimeType, bool Protected, IReadOnlyList<HlsPart> Parts)
{
    /// <summary>File extension for this track on its own.</summary>
    public string Extension => MimeType.ToLowerInvariant() switch
    {
        "video/mp4" => ".mp4",
        "audio/mp4" => ".m4a",
        "video/webm" => ".webm",
        "audio/webm" => ".weba",
        _ => IsVideo ? ".mp4" : ".m4a",
    };
}

public sealed class DashManifest
{
    public bool Live { get; set; }
    public bool MultiplePeriods { get; set; }
    public List<DashRepresentation> Video { get; } = new();
    public List<DashRepresentation> Audio { get; } = new();
}

/// <summary>Reads a DASH manifest (.mpd) into the list of files each quality level is made of.</summary>
public static partial class DashParser
{
    private const int MaxParts = 100_000;

    [GeneratedRegex(@"\$(RepresentationID|Bandwidth|Number|Time)(?:%0(\d+)d)?\$")]
    private static partial Regex TemplatePattern();

    public static DashManifest Parse(string xml, Uri manifestUri)
    {
        XElement mpd;
        try
        {
            // DTDs are never needed for a manifest; refusing them closes off entity-expansion tricks.
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            mpd = XDocument.Load(reader).Root ?? throw new XmlException("empty document");
        }
        catch (XmlException)
        {
            throw new DownloadFailedException("This address is not a readable DASH manifest.");
        }
        if (mpd.Name.LocalName != "MPD") throw new DownloadFailedException("This address is not a DASH manifest.");

        var manifest = new DashManifest { Live = (string?)mpd.Attribute("type") == "dynamic" };
        var periods = Children(mpd, "Period").ToList();
        if (periods.Count == 0) return manifest;
        manifest.MultiplePeriods = periods.Count > 1;
        var period = periods[0];

        var length = Duration(period.Attribute("duration")) ?? Duration(mpd.Attribute("mediaPresentationDuration"));
        var periodBase = Resolve(Resolve(manifestUri, mpd), period);

        foreach (var set in Children(period, "AdaptationSet"))
        {
            var setBase = Resolve(periodBase, set);
            var setProtected = Children(set, "ContentProtection").Any();

            foreach (var representation in Children(set, "Representation"))
            {
                var mime = (string?)representation.Attribute("mimeType") ?? (string?)set.Attribute("mimeType") ?? "";
                var contentType = (string?)set.Attribute("contentType") ?? mime.Split('/')[0];
                if (contentType is not ("video" or "audio")) continue; // subtitles, thumbnails and the like

                var id = (string?)representation.Attribute("id") ?? "";
                var bandwidth = (long?)representation.Attribute("bandwidth") ?? 0;
                var address = Resolve(setBase, representation);
                var template = Children(representation, "SegmentTemplate").FirstOrDefault()
                               ?? Children(set, "SegmentTemplate").FirstOrDefault()
                               ?? Children(period, "SegmentTemplate").FirstOrDefault();
                var list = Children(representation, "SegmentList").FirstOrDefault() ?? Children(set, "SegmentList").FirstOrDefault();

                var parts = template is not null ? FromTemplate(template, address, id, bandwidth, length)
                    : list is not null ? FromList(list, address)
                    : new List<HlsPart> { new(address, null, null, null, 0) }; // the whole track is one file

                var item = new DashRepresentation(id, contentType == "video", bandwidth,
                    (int?)representation.Attribute("height") ?? (int?)set.Attribute("height") ?? 0, mime,
                    setProtected || Children(representation, "ContentProtection").Any(), parts);
                (item.IsVideo ? manifest.Video : manifest.Audio).Add(item);
            }
        }
        return manifest;
    }

    private static List<HlsPart> FromTemplate(XElement template, Uri address, string id, long bandwidth, TimeSpan? length)
    {
        var timescale = (long?)template.Attribute("timescale") ?? 1;
        var number = (long?)template.Attribute("startNumber") ?? 1;
        var media = (string?)template.Attribute("media")
                    ?? throw new DownloadFailedException("The stream's manifest does not say where its segments are.");
        var parts = new List<HlsPart>();

        Uri Fill(string pattern, long n, long time) => new(address, TemplatePattern().Replace(pattern.Replace("$$", "\u0001"), m =>
        {
            var value = m.Groups[1].Value switch
            {
                "RepresentationID" => id,
                "Bandwidth" => bandwidth.ToString(CultureInfo.InvariantCulture),
                "Number" => n.ToString(CultureInfo.InvariantCulture),
                _ => time.ToString(CultureInfo.InvariantCulture),
            };
            return m.Groups[2].Success ? value.PadLeft(int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), '0') : value;
        }).Replace("\u0001", "$"));

        void Add(long n, long time)
        {
            if (parts.Count >= MaxParts) throw new DownloadFailedException("The stream has too many segments to download.");
            parts.Add(new HlsPart(Fill(media, n, time), null, null, null, n));
        }

        if ((string?)template.Attribute("initialization") is { } initialization)
            parts.Add(new HlsPart(Fill(initialization, 0, 0), null, null, null, -1));

        var timeline = Children(template, "SegmentTimeline").FirstOrDefault();
        if (timeline is not null)
        {
            long time = 0;
            foreach (var entry in Children(timeline, "S"))
            {
                time = (long?)entry.Attribute("t") ?? time;
                var duration = (long?)entry.Attribute("d") ?? 0;
                if (duration <= 0) continue;
                var repeat = (long?)entry.Attribute("r") ?? 0;
                if (repeat < 0)
                {
                    // "Repeat to the end": only answerable when the total length is known.
                    if (length is null) throw new DownloadFailedException("The stream's length is not stated, so it cannot be downloaded.");
                    repeat = Math.Max(0, (long)Math.Ceiling((length.Value.TotalSeconds * timescale - time) / duration) - 1);
                }
                for (long i = 0; i <= repeat; i++)
                {
                    Add(number++, time);
                    time += duration;
                }
            }
            return parts;
        }

        var segmentDuration = (long?)template.Attribute("duration") ?? 0;
        if (segmentDuration <= 0 || length is null)
            throw new DownloadFailedException("The stream's length is not stated, so it cannot be downloaded.");
        var count = (long)Math.Ceiling(length.Value.TotalSeconds * timescale / segmentDuration);
        for (long i = 0; i < count; i++) Add(number + i, i * segmentDuration);
        return parts;
    }

    private static List<HlsPart> FromList(XElement list, Uri address)
    {
        var parts = new List<HlsPart>();
        void Add(string? url, string? range, long sequence)
        {
            long? offset = null, size = null;
            if (range?.Split('-') is { Length: 2 } ends && long.TryParse(ends[0], out var first) && long.TryParse(ends[1], out var last))
            {
                offset = first;
                size = last - first + 1;
            }
            parts.Add(new HlsPart(url is null ? address : new Uri(address, url), offset, size, null, sequence));
        }

        if (Children(list, "Initialization").FirstOrDefault() is { } init)
            Add((string?)init.Attribute("sourceURL"), (string?)init.Attribute("range"), -1);
        long n = 0;
        foreach (var segment in Children(list, "SegmentURL"))
        {
            if (parts.Count >= MaxParts) throw new DownloadFailedException("The stream has too many segments to download.");
            Add((string?)segment.Attribute("media"), (string?)segment.Attribute("mediaRange"), n++);
        }
        return parts;
    }

    // Manifests come with or without the XML namespace, so elements are matched by local name.
    private static IEnumerable<XElement> Children(XElement parent, string name) =>
        parent.Elements().Where(e => e.Name.LocalName == name);

    /// <summary>Applies the element's BaseURL, if it has one, to the address inherited from above.</summary>
    private static Uri Resolve(Uri inherited, XElement element)
    {
        var baseUrl = Children(element, "BaseURL").FirstOrDefault()?.Value.Trim();
        return string.IsNullOrEmpty(baseUrl) ? inherited : new Uri(inherited, baseUrl);
    }

    private static TimeSpan? Duration(XAttribute? attribute)
    {
        if (attribute is null) return null;
        try { return XmlConvert.ToTimeSpan(attribute.Value); }
        catch (FormatException) { return null; }
    }
}
