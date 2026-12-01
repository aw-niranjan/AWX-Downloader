using System.Net.Http.Headers;

namespace AWXDownloader.Core;

public static class FileNaming
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly Dictionary<string, string> ExtensionByMediaType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = ".pdf", ["application/zip"] = ".zip", ["application/json"] = ".json",
        ["application/x-msdownload"] = ".exe", ["application/x-7z-compressed"] = ".7z",
        ["application/gzip"] = ".gz", ["text/plain"] = ".txt", ["text/html"] = ".html", ["text/csv"] = ".csv",
        ["image/jpeg"] = ".jpg", ["image/png"] = ".png", ["image/gif"] = ".gif", ["image/webp"] = ".webp",
        ["video/mp4"] = ".mp4", ["video/webm"] = ".webm", ["video/x-matroska"] = ".mkv",
        ["video/mp2t"] = ".ts", ["audio/mpeg"] = ".mp3", ["audio/mp4"] = ".m4a", ["audio/ogg"] = ".ogg",
    };

    /// <summary>
    /// Turns any text into a safe file name with no directory part. Names arriving from a server
    /// or a browser are untrusted, so path separators and traversal are removed here.
    /// </summary>
    public static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "download";

        var lastSeparator = name.LastIndexOfAny(new[] { '/', '\\' });
        if (lastSeparator >= 0) name = name[(lastSeparator + 1)..];

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => c < 32 || Array.IndexOf(invalid, c) >= 0 || c is ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c);
        var clean = new string(chars.ToArray()).Trim().TrimEnd('.', ' ');

        if (clean.Length == 0 || clean.All(c => c is '.' or '_')) return "download";
        if (ReservedNames.Contains(Path.GetFileNameWithoutExtension(clean))) clean = "_" + clean;

        if (clean.Length > 180)
        {
            var ext = Path.GetExtension(clean);
            if (ext.Length > 20) ext = "";
            clean = clean[..(180 - ext.Length)] + ext;
        }
        return clean;
    }

    public static string FromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "download";
        var last = uri.Segments.LastOrDefault()?.Trim('/');
        if (string.IsNullOrEmpty(last)) return Sanitize(uri.Host);
        return Sanitize(Uri.UnescapeDataString(last));
    }

    /// <summary>Server-suggested name: Content-Disposition first, then the final URL, then a typed extension.</summary>
    public static string FromResponse(HttpResponseMessage response, string requestUrl)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var suggested = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(suggested))
            suggested = FromRawDisposition(response.Content.Headers);

        var name = !string.IsNullOrWhiteSpace(suggested)
            ? Sanitize(suggested)
            : FromUrl(response.RequestMessage?.RequestUri?.ToString() ?? requestUrl);

        if (Path.GetExtension(name).Length == 0 &&
            response.Content.Headers.ContentType?.MediaType is { } mediaType &&
            ExtensionByMediaType.TryGetValue(mediaType, out var ext))
            name += ext;

        return name;
    }

    // Some servers send a Content-Disposition that .NET refuses to parse; pull the name out by hand.
    private static string? FromRawDisposition(HttpContentHeaders headers)
    {
        if (!headers.TryGetValues("Content-Disposition", out var values)) return null;
        var raw = values.FirstOrDefault();
        if (raw is null) return null;
        var index = raw.IndexOf("filename=", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var value = raw[(index + "filename=".Length)..];
        var end = value.IndexOf(';');
        if (end >= 0) value = value[..end];
        return value.Trim().Trim('"');
    }

    /// <summary>Returns <paramref name="path"/>, or "name (1).ext" and so on when it is already taken.</summary>
    public static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var directory = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }
}
