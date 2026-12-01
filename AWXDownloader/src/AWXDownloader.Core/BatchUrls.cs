using System.Globalization;
using System.Text.RegularExpressions;

namespace AWXDownloader.Core;

/// <summary>Turns pasted text into a list of addresses, expanding numbered or lettered ranges.</summary>
public static partial class BatchUrls
{
    public const int MaxUrls = 2000;

    // [1-20], [001-120] (zero-padded to the width of the first number) or [a-f]
    [GeneratedRegex(@"\[(\d+)-(\d+)\]|\[([A-Za-z])-([A-Za-z])\]")]
    private static partial Regex RangePattern();

    /// <summary>
    /// Reads one address per line. A line may hold a range such as
    /// <c>https://example.com/part[01-12].zip</c>, which becomes one address per value.
    /// Lines that are not web addresses are skipped; duplicates are dropped.
    /// </summary>
    public static IReadOnlyList<string> Parse(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            foreach (var candidate in Expand(line))
            {
                if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    continue;
                if (!seen.Add(uri.AbsoluteUri)) continue;
                result.Add(uri.AbsoluteUri);
                if (result.Count > MaxUrls)
                    throw new ArgumentException($"That is more than {MaxUrls} addresses. Split the list into smaller batches.");
            }
        }
        return result;
    }

    /// <summary>Expands every range in the template; several ranges multiply out.</summary>
    public static IEnumerable<string> Expand(string template)
    {
        var match = RangePattern().Match(template);
        if (!match.Success) return new[] { template };

        var values = new List<string>();
        if (match.Groups[1].Success)
        {
            var first = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var last = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (Math.Abs(last - first) >= MaxUrls)
                throw new ArgumentException($"The range {match.Value} has more than {MaxUrls} values.");
            var width = match.Groups[1].Value.StartsWith('0') ? match.Groups[1].Value.Length : 0;
            var step = first <= last ? 1 : -1;
            for (var n = first; n != last + step; n += step)
                values.Add(n.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0'));
        }
        else
        {
            var first = match.Groups[3].Value[0];
            var last = match.Groups[4].Value[0];
            var step = first <= last ? 1 : -1;
            for (var c = first; c != last + step; c = (char)(c + step)) values.Add(c.ToString());
        }

        var head = template[..match.Index];
        var tail = template[(match.Index + match.Length)..];
        return values.SelectMany(value => Expand(tail).Select(rest => head + value + rest));
    }
}
