using System.Globalization;
using System.Text.RegularExpressions;

namespace AWXDownloader.Core;

public sealed record HlsKey(Uri Uri, byte[]? Iv);

/// <summary>One piece of the output file: a media segment or an initialization section.</summary>
public sealed record HlsPart(Uri Uri, long? Offset, long? Length, HlsKey? Key, long Sequence);

public sealed record HlsVariant(Uri Uri, long Bandwidth, string? Resolution, string? AudioGroup)
{
    /// <summary>Picture height from a resolution such as "1280x720"; 0 when it is not stated.</summary>
    public int Height => Resolution?.Split('x') is { Length: 2 } parts && int.TryParse(parts[1], out var height) ? height : 0;
}

/// <summary>An alternative audio track declared by a master playlist. No address means it is inside the video.</summary>
public sealed record HlsAudio(string GroupId, Uri? Uri, bool IsDefault);

public sealed class HlsPlaylist
{
    public List<HlsVariant> Variants { get; } = new();
    public List<HlsAudio> AudioTracks { get; } = new();
    public List<HlsPart> Parts { get; } = new();
    public bool IsMaster => Variants.Count > 0;
    public bool Ended { get; set; }
    public bool HasInitSection { get; set; }
}

public static partial class HlsParser
{
    [GeneratedRegex("([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)")]
    private static partial Regex AttributePattern();

    public static HlsPlaylist Parse(string text, Uri baseUri)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        if (lines.Length == 0 || !lines[0].StartsWith("#EXTM3U", StringComparison.Ordinal))
            throw new DownloadFailedException("This address is not an HLS playlist.");

        var playlist = new HlsPlaylist();
        HlsKey? key = null;
        HlsPart? currentMap = null, writtenMap = null;
        long sequence = 0;
        long? rangeLength = null, rangeOffset = null;
        long nextOffset = 0;
        Uri? previousUri = null;
        Dictionary<string, string>? pendingVariant = null;

        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                pendingVariant = Attributes(line);
            }
            else if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var attributes = Attributes(line);
                if (attributes.GetValueOrDefault("TYPE") == "AUDIO" && attributes.TryGetValue("GROUP-ID", out var group))
                    playlist.AudioTracks.Add(new HlsAudio(group,
                        attributes.TryGetValue("URI", out var audioUri) ? new Uri(baseUri, audioUri) : null,
                        attributes.GetValueOrDefault("DEFAULT") == "YES"));
            }
            else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                sequence = long.Parse(line[(line.IndexOf(':') + 1)..], CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                key = ParseKey(Attributes(line), baseUri);
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var attributes = Attributes(line);
                if (!attributes.TryGetValue("URI", out var mapUri)) continue;
                long? length = null, offset = null;
                if (attributes.TryGetValue("BYTERANGE", out var mapRange)) (length, offset) = ParseRange(mapRange, 0);
                // An encrypted init section must carry an explicit IV; otherwise it is stored in the clear.
                currentMap = new HlsPart(new Uri(baseUri, mapUri), offset, length, key?.Iv is null ? null : key, -1);
                playlist.HasInitSection = true;
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                (rangeLength, rangeOffset) = ParseRange(line[(line.IndexOf(':') + 1)..], null);
            }
            else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                playlist.Ended = true;
            }
            else if (line[0] != '#')
            {
                var uri = new Uri(baseUri, line);
                if (pendingVariant is not null)
                {
                    pendingVariant.TryGetValue("BANDWIDTH", out var bandwidth);
                    pendingVariant.TryGetValue("RESOLUTION", out var resolution);
                    playlist.Variants.Add(new HlsVariant(uri, long.TryParse(bandwidth, out var b) ? b : 0, resolution,
                        pendingVariant.GetValueOrDefault("AUDIO")));
                    pendingVariant = null;
                    continue;
                }

                if (currentMap is not null && !ReferenceEquals(currentMap, writtenMap))
                {
                    playlist.Parts.Add(currentMap);
                    writtenMap = currentMap;
                }

                long? offset = null;
                if (rangeLength is not null)
                {
                    // A range without an offset continues where the previous one in the same file ended.
                    offset = rangeOffset ?? (uri == previousUri ? nextOffset : 0);
                    nextOffset = offset.Value + rangeLength.Value;
                }
                playlist.Parts.Add(new HlsPart(uri, offset, rangeLength, key, sequence));
                previousUri = uri;
                sequence++;
                rangeLength = rangeOffset = null;
            }
        }
        return playlist;
    }

    private static HlsKey? ParseKey(Dictionary<string, string> attributes, Uri baseUri)
    {
        attributes.TryGetValue("METHOD", out var method);
        if (method is null or "NONE") return null;

        // Only the openly specified whole-segment AES-128 scheme is handled. Anything else is a
        // rights-managed stream, which this app deliberately does not download.
        var identityFormat = !attributes.TryGetValue("KEYFORMAT", out var format) || format == "identity";
        if (method != "AES-128" || !identityFormat || !attributes.TryGetValue("URI", out var uri))
            throw new NotSupportedException("This stream is copy-protected (DRM) and cannot be downloaded.");

        byte[]? iv = null;
        if (attributes.TryGetValue("IV", out var ivText))
        {
            var hex = ivText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? ivText[2..] : ivText;
            iv = Convert.FromHexString(hex.PadLeft(32, '0'));
        }
        return new HlsKey(new Uri(baseUri, uri), iv);
    }

    private static (long Length, long? Offset) ParseRange(string value, long? defaultOffset)
    {
        var pieces = value.Trim().Trim('"').Split('@');
        var length = long.Parse(pieces[0], CultureInfo.InvariantCulture);
        return (length, pieces.Length > 1 ? long.Parse(pieces[1], CultureInfo.InvariantCulture) : defaultOffset);
    }

    private static Dictionary<string, string> Attributes(string line)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in AttributePattern().Matches(line[(line.IndexOf(':') + 1)..]))
            result[match.Groups[1].Value] = match.Groups[2].Value.Trim('"');
        return result;
    }
}
