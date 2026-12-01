using System.Net;
using System.Text.RegularExpressions;

namespace AWXDownloader.Core;

public sealed record GrabberOptions(
    string StartUrl,
    int Depth,
    bool SameSiteOnly,
    IReadOnlyCollection<string> Extensions,
    int MaxPages = 150);

public sealed record GrabbedFile(string Url, string FileName, string FoundOn);

public sealed record GrabberProgress(int PagesRead, int FilesFound, string CurrentPage);

/// <summary>
/// Reads a web page, and optionally the pages it links to, and lists the files of the wanted
/// types that they link to. It only reads pages; nothing is downloaded until the user chooses.
/// </summary>
public sealed partial class SiteGrabber
{
    private const int MaxPageBytes = 4 * 1024 * 1024;
    private static readonly string[] PageExtensions = { "", "html", "htm", "php", "asp", "aspx", "jsp", "shtml" };

    [GeneratedRegex("""(?:href|src)\s*=\s*(?:"([^"]+)"|'([^']+)')""", RegexOptions.IgnoreCase)]
    private static partial Regex LinkPattern();

    private readonly HttpClient _http;

    /// <summary>Pause between page requests, so a site is never hammered.</summary>
    public TimeSpan PageDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    public SiteGrabber(HttpClient http) => _http = http;

    public async Task<IReadOnlyList<GrabbedFile>> RunAsync(GrabberOptions options, IProgress<GrabberProgress>? progress, CancellationToken ct)
    {
        if (!Uri.TryCreate(options.StartUrl?.Trim(), UriKind.Absolute, out var start) ||
            (start.Scheme != Uri.UriSchemeHttp && start.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Enter a web address that starts with http:// or https://.");

        var wanted = new HashSet<string>(options.Extensions.Select(e => e.Trim().TrimStart('.').ToLowerInvariant()).Where(e => e.Length > 0));
        if (wanted.Count == 0) throw new ArgumentException("Choose at least one file type to look for.");

        var depthLimit = Math.Clamp(options.Depth, 0, 3);
        var files = new Dictionary<string, GrabbedFile>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal) { PageKey(start) };
        var queue = new Queue<(Uri Page, int Depth)>();
        queue.Enqueue((start, 0));
        var robots = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var pagesRead = 0;

        while (queue.Count > 0 && pagesRead < options.MaxPages)
        {
            ct.ThrowIfCancellationRequested();
            var (page, depth) = queue.Dequeue();

            // The page the user typed is read regardless; pages found by following links honour robots.txt.
            if (depth > 0 && !await IsAllowedAsync(page, robots, ct).ConfigureAwait(false)) continue;

            progress?.Report(new GrabberProgress(pagesRead, files.Count, page.AbsoluteUri));
            var html = await ReadPageAsync(page, ct).ConfigureAwait(false);
            pagesRead++;
            if (html is null)
            {
                if (depth == 0) throw new DownloadFailedException("That address could not be read as a web page.");
                continue;
            }

            foreach (Match match in LinkPattern().Matches(html))
            {
                var raw = WebUtility.HtmlDecode(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Trim();
                if (!Uri.TryCreate(page, raw, out var link) ||
                    (link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps))
                    continue;

                var extension = Path.GetExtension(link.AbsolutePath).TrimStart('.').ToLowerInvariant();
                if (wanted.Contains(extension))
                {
                    var url = new UriBuilder(link) { Fragment = "" }.Uri.AbsoluteUri;
                    files.TryAdd(url, new GrabbedFile(url, FileNaming.FromUrl(url), page.AbsoluteUri));
                }
                else if (depth < depthLimit && PageExtensions.Contains(extension) &&
                         (!options.SameSiteOnly || string.Equals(link.Host, start.Host, StringComparison.OrdinalIgnoreCase)) &&
                         visited.Add(PageKey(link)))
                {
                    queue.Enqueue((link, depth + 1));
                }
            }

            progress?.Report(new GrabberProgress(pagesRead, files.Count, page.AbsoluteUri));
            if (queue.Count > 0) await Task.Delay(PageDelay, ct).ConfigureAwait(false);
        }

        return files.Values.ToList();
    }

    private static string PageKey(Uri uri) => uri.GetLeftPart(UriPartial.Query);

    private async Task<string?> ReadPageAsync(Uri page, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            request.Headers.TryAddWithoutValidation("User-Agent", Http.DefaultUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var type = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!type.Contains("html", StringComparison.OrdinalIgnoreCase) && !type.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                return null;
            if (response.Content.Headers.ContentLength > MaxPageBytes) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[32 * 1024];
            int read;
            while (buffer.Length < MaxPageBytes && (read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                buffer.Write(chunk, 0, read);
            return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or IOException or OperationCanceledException))
        {
            return null;
        }
    }

    /// <summary>Checks the site's robots.txt rules for all crawlers. A missing or unreadable file allows everything.</summary>
    private async Task<bool> IsAllowedAsync(Uri page, Dictionary<string, List<string>> cache, CancellationToken ct)
    {
        var origin = page.GetLeftPart(UriPartial.Authority);
        if (!cache.TryGetValue(origin, out var disallowed))
        {
            disallowed = new List<string>();
            var text = await ReadPageAsync(new Uri(origin + "/robots.txt"), ct).ConfigureAwait(false);
            if (text is not null)
            {
                var applies = false;
                foreach (var raw in text.Split('\n'))
                {
                    var line = raw.Split('#')[0].Trim();
                    var colon = line.IndexOf(':');
                    if (colon < 0) continue;
                    var field = line[..colon].Trim().ToLowerInvariant();
                    var value = line[(colon + 1)..].Trim();
                    if (field == "user-agent") applies = value == "*";
                    else if (field == "disallow" && applies && value.Length > 0) disallowed.Add(value);
                }
            }
            cache[origin] = disallowed;
        }
        return !disallowed.Any(prefix => page.PathAndQuery.StartsWith(prefix, StringComparison.Ordinal));
    }
}
