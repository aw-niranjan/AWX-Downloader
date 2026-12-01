using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AWXDownloader.Core;

public sealed record MirrorOptions(string StartUrl, string Folder, int Depth, int MaxPages = 300, bool IncludeAssets = true);

public sealed record MirrorProgress(int Pages, int Files, long Bytes, string Current);

public sealed record MirrorResult(string StartFile, int Pages, int Files, long Bytes, int Failed);

/// <summary>
/// Saves a copy of a website that can be browsed offline: its pages, and the pictures, styles and
/// scripts they use, with the links between them rewritten to point at the saved copies.
/// It follows links only within the starting site, honours robots.txt, and pauses between pages.
/// </summary>
public sealed partial class SiteMirror : IDisposable
{
    private const int MaxPageBytes = 8 * 1024 * 1024;
    private const long MaxAssetBytes = 100 * 1024 * 1024;
    private const int MaxAssets = 5000;
    private static readonly string[] PageExtensions = { "", "html", "htm", "php", "asp", "aspx", "jsp", "shtml" };

    // A tag that links to something, with the attribute holding the address.
    [GeneratedRegex("""<(a|link|img|script|source|video|audio)\b[^>]*?\s(href|src)\s*=\s*(?:"([^"]*)"|'([^']*)')""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TagPattern();

    [GeneratedRegex("""url\(\s*(?:"([^"]+)"|'([^']+)'|([^)'"\s]+))\s*\)""", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrlPattern();

    [GeneratedRegex("""<meta[^>]+charset\s*=\s*["']?([\w-]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex MetaCharsetPattern();

    private readonly HttpClient _http;
    private readonly RateLimiter _limiter;

    /// <summary>Pause between pages, so a site is never hammered.</summary>
    public TimeSpan PageDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <param name="http">Disposed with this object.</param>
    public SiteMirror(HttpClient http, RateLimiter? limiter = null)
    {
        _http = http;
        _limiter = limiter ?? new RateLimiter();
    }

    public void Dispose() => _http.Dispose();

    public async Task<MirrorResult> RunAsync(MirrorOptions options, IProgress<MirrorProgress>? progress, CancellationToken ct)
    {
        if (!Uri.TryCreate(options.StartUrl?.Trim(), UriKind.Absolute, out var start) ||
            (start.Scheme != Uri.UriSchemeHttp && start.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Enter a web address that starts with http:// or https://.");
        if (string.IsNullOrWhiteSpace(options.Folder) || !Path.IsPathFullyQualified(options.Folder))
            throw new ArgumentException("Choose the folder to save the copy into.");

        var root = Path.GetFullPath(options.Folder);
        var depthLimit = Math.Clamp(options.Depth, 0, 5);
        var pageLimit = Math.Clamp(options.MaxPages, 1, 5000);
        var robots = new RobotsRules(async (uri, token) => (await FetchTextAsync(uri, token).ConfigureAwait(false))?.Text);

        // Every address gets its place on disk decided once, so links can point at it before it is fetched.
        var places = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string PlaceFor(Uri uri, bool isPage)
        {
            var key = Key(uri);
            if (places.TryGetValue(key, out var existing)) return existing;
            var path = LocalPath(root, uri, isPage);
            for (var n = 2; !taken.Add(path); n++) // two addresses must never share one file
                path = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-{n}{Path.GetExtension(path)}");
            return places[key] = path;
        }

        var pages = new Queue<(Uri Uri, int Depth)>();
        var assets = new Queue<Uri>();
        var queuedAssets = new HashSet<string>(StringComparer.Ordinal);
        var pagesReserved = 1;
        pages.Enqueue((start, 0));
        var startFile = PlaceFor(start, isPage: true);

        int pagesSaved = 0, filesSaved = 0, failed = 0;
        long bytes = 0;
        void Report(Uri current) => progress?.Report(new MirrorProgress(pagesSaved, filesSaved, bytes, current.AbsoluteUri));

        // Decides what a link inside a saved file should become: a relative path to a saved copy, or its full web address.
        string Rewrite(Uri owner, string ownerFile, string raw, bool isPageLink, int depth)
        {
            var text = System.Net.WebUtility.HtmlDecode(raw).Trim();
            if (text.Length == 0 || text.StartsWith('#') || !Uri.TryCreate(owner, text, out var target)) return raw;
            if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps) return raw; // mailto:, data:, javascript: and so on

            var fragment = target.Fragment;
            var extension = Path.GetExtension(target.AbsolutePath).TrimStart('.').ToLowerInvariant();
            string? place = null;

            if (isPageLink && PageExtensions.Contains(extension))
            {
                var sameSite = string.Equals(target.Host, start.Host, StringComparison.OrdinalIgnoreCase);
                if (places.TryGetValue(Key(target), out var known)) place = known;
                else if (sameSite && depth < depthLimit && pagesReserved < pageLimit)
                {
                    pagesReserved++;
                    place = PlaceFor(target, isPage: true);
                    pages.Enqueue((target, depth + 1));
                }
            }
            else if (!isPageLink && options.IncludeAssets)
            {
                if (queuedAssets.Add(Key(target)))
                {
                    if (queuedAssets.Count > MaxAssets) return target.AbsoluteUri;
                    assets.Enqueue(target);
                }
                place = PlaceFor(target, isPage: false);
            }

            if (place is null) return System.Net.WebUtility.HtmlEncode(target.AbsoluteUri); // still works when online
            var relative = Path.GetRelativePath(Path.GetDirectoryName(ownerFile)!, place).Replace('\\', '/');
            return string.Join('/', relative.Split('/').Select(part => part == ".." ? part : Uri.EscapeDataString(part))) + fragment;
        }

        while (pages.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (page, depth) = pages.Dequeue();
            var file = PlaceFor(page, isPage: true);
            Report(page);

            if (depth > 0 && !await robots.IsAllowedAsync(page, ct).ConfigureAwait(false))
            {
                failed++;
                continue;
            }

            var fetched = await FetchTextAsync(page, ct).ConfigureAwait(false);
            if (fetched is null)
            {
                if (depth == 0) throw new DownloadFailedException("That address could not be read as a web page.");
                failed++;
                continue;
            }

            var html = TagPattern().Replace(fetched.Value.Text, match =>
            {
                var value = match.Groups[3].Success ? match.Groups[3] : match.Groups[4];
                var isPageLink = match.Groups[1].Value.Equals("a", StringComparison.OrdinalIgnoreCase);
                var rewritten = Rewrite(page, file, value.Value, isPageLink, depth);
                var offset = value.Index - match.Index;
                return match.Value[..offset] + rewritten + match.Value[(offset + value.Length)..];
            });

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var data = fetched.Value.Encoding.GetBytes(html);
            await File.WriteAllBytesAsync(file, data, ct).ConfigureAwait(false);
            pagesSaved++;
            bytes += data.Length;

            // This page's pictures, styles and scripts, before moving on.
            while (assets.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var asset = assets.Dequeue();
                var assetFile = PlaceFor(asset, isPage: false);
                Report(asset);
                var size = await SaveAssetAsync(asset, assetFile, ct).ConfigureAwait(false);
                if (size < 0)
                {
                    failed++;
                    continue;
                }
                filesSaved++;
                bytes += size;

                // A stylesheet names further files (fonts, background pictures): fetch those too, one level deep.
                if (assetFile.EndsWith(".css", StringComparison.OrdinalIgnoreCase) && size <= MaxPageBytes)
                {
                    var css = await File.ReadAllTextAsync(assetFile, ct).ConfigureAwait(false);
                    var rewritten = CssUrlPattern().Replace(css, match =>
                    {
                        var value = match.Groups[1].Success ? match.Groups[1] : match.Groups[2].Success ? match.Groups[2] : match.Groups[3];
                        if (value.Value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return match.Value;
                        return $"url(\"{Rewrite(asset, assetFile, value.Value, isPageLink: false, depth)}\")";
                    });
                    if (!ReferenceEquals(rewritten, css)) await File.WriteAllTextAsync(assetFile, rewritten, ct).ConfigureAwait(false);
                }
            }

            Report(page);
            if (pages.Count > 0) await Task.Delay(PageDelay, ct).ConfigureAwait(false);
        }

        return new MirrorResult(startFile, pagesSaved, filesSaved, bytes, failed);
    }

    private static string Key(Uri uri) => uri.GetLeftPart(UriPartial.Query);

    /// <summary>
    /// Where an address is kept on disk: a folder for the site, then the address's own folders.
    /// Every part is cleaned, so nothing a website sends can place a file outside the chosen folder.
    /// </summary>
    internal static string LocalPath(string root, Uri uri, bool isPage)
    {
        var parts = new List<string> { FileNaming.Sanitize(uri.IsDefaultPort ? uri.Host : $"{uri.Host}_{uri.Port}") };
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).Where(s => s is not ("." or "..")).Select(FileNaming.Sanitize).ToList();

        var endsInFolder = uri.AbsolutePath.EndsWith('/') || segments.Count == 0;
        var name = endsInFolder ? "index.html" : segments[^1];
        parts.AddRange(endsInFolder ? segments : segments.Take(segments.Count - 1));

        var extension = Path.GetExtension(name);
        if (isPage && !extension.Equals(".html", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".htm", StringComparison.OrdinalIgnoreCase))
        {
            name += ".html"; // so the saved page opens in a browser whatever the site called it
            extension = ".html";
        }
        if (uri.Query.Length > 1)
        {
            // Different queries are different pages; a short fingerprint keeps them apart.
            var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.Query)), 0, 4).ToLowerInvariant();
            name = $"{Path.GetFileNameWithoutExtension(name)}.{tag}{extension}";
        }
        parts.Add(name);

        var path = Path.GetFullPath(Path.Combine(new[] { root }.Concat(parts).ToArray()));
        if (path.Length > 240)
        {
            // Too long for Windows: keep the site folder and give the file a fingerprint for a name.
            var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)), 0, 12).ToLowerInvariant();
            path = Path.Combine(root, parts[0], "_long", tag + extension);
        }
        return path;
    }

    private async Task<(string Text, Encoding Encoding)?> FetchTextAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", Http.DefaultUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,text/plain");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var type = response.Content.Headers.ContentType;
            var media = type?.MediaType ?? "";
            if (!media.Contains("html", StringComparison.OrdinalIgnoreCase) && !media.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) return null;
            if (response.Content.Headers.ContentLength > MaxPageBytes) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[32 * 1024];
            int read;
            while (buffer.Length < MaxPageBytes && (read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                await _limiter.AcquireAsync(read, ct).ConfigureAwait(false);
            }
            var bytes = buffer.ToArray();

            // The page is written back in the encoding it arrived in, so its own charset declaration stays true.
            var encoding = EncodingNamed(type?.CharSet)
                           ?? EncodingNamed(MetaCharsetPattern().Match(Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 4096))) is { Success: true } meta ? meta.Groups[1].Value : null)
                           ?? Encoding.UTF8;
            return (encoding.GetString(bytes), encoding);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or IOException or OperationCanceledException))
        {
            return null;
        }
    }

    private static Encoding? EncodingNamed(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try { return Encoding.GetEncoding(name.Trim('"', ' ')); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Saves one file. Returns its size, or -1 when it could not be fetched or is too large.</summary>
    private async Task<long> SaveAssetAsync(Uri uri, string file, CancellationToken ct)
    {
        var temporary = file + ".part";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", Http.DefaultUserAgent);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxAssetBytes) return -1;

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            long total = 0;
            var chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                await using var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                int read;
                while ((read = await stream.ReadAsync(chunk.AsMemory(0, _limiter.ChunkSize(chunk.Length)), timeout.Token).ConfigureAwait(false)) > 0)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    total += read;
                    if (total > MaxAssetBytes) return -1;
                    await output.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
                    await _limiter.AcquireAsync(read, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
            File.Move(temporary, file, overwrite: true);
            return total;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or IOException or OperationCanceledException))
        {
            return -1;
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { }
        }
    }
}
