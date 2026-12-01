namespace AWXDownloader.Core;

/// <summary>Remembers each site's robots.txt rules for all crawlers. A missing or unreadable file allows everything.</summary>
internal sealed class RobotsRules
{
    private readonly Dictionary<string, List<string>> _disallowed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<Uri, CancellationToken, Task<string?>> _readText;

    public RobotsRules(Func<Uri, CancellationToken, Task<string?>> readText) => _readText = readText;

    public async Task<bool> IsAllowedAsync(Uri page, CancellationToken ct)
    {
        var origin = page.GetLeftPart(UriPartial.Authority);
        if (!_disallowed.TryGetValue(origin, out var rules))
        {
            rules = Parse(await _readText(new Uri(origin + "/robots.txt"), ct).ConfigureAwait(false));
            _disallowed[origin] = rules;
        }
        return !rules.Any(prefix => page.PathAndQuery.StartsWith(prefix, StringComparison.Ordinal));
    }

    internal static List<string> Parse(string? text)
    {
        var rules = new List<string>();
        if (text is null) return rules;
        var applies = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var field = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            if (field == "user-agent") applies = value == "*";
            else if (field == "disallow" && applies && value.Length > 0) rules.Add(value);
        }
        return rules;
    }
}
