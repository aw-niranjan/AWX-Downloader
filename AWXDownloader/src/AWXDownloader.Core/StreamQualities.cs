namespace AWXDownloader.Core;

/// <summary>One picture size a stream is offered in.</summary>
public sealed record StreamQuality(int Height, long Bandwidth)
{
    public string Label => Height > 0
        ? $"{Height}p" + (Bandwidth > 0 ? $"  ·  {Bandwidth / 1_000_000.0:0.0} Mbps" : "")
        : Bandwidth > 0 ? $"{Bandwidth / 1_000_000.0:0.0} Mbps" : "Standard";
}

public static class StreamQualities
{
    /// <summary>Common picture heights offered when a stream's own list has not been looked up.</summary>
    public static readonly int[] CommonHeights = { 2160, 1440, 1080, 720, 480, 360 };

    /// <summary>
    /// Picks the version to download. With no limit that is the best one. With a limit it is the
    /// best that does not exceed it, or, when every version is larger, the smallest available,
    /// because a download that is a little too big is better than none.
    /// </summary>
    public static T? Choose<T>(IEnumerable<T> options, Func<T, int> height, Func<T, long> bandwidth, int? maxHeight) where T : class
    {
        var all = options.ToList();
        if (all.Count == 0) return null;

        var best = all.OrderByDescending(height).ThenByDescending(bandwidth).First();
        if (maxHeight is not > 0) return best;

        var sized = all.Where(o => height(o) > 0).ToList();
        if (sized.Count == 0) return best; // sizes are not stated, so there is nothing to compare the limit with

        return sized.Where(o => height(o) <= maxHeight).OrderByDescending(height).ThenByDescending(bandwidth).FirstOrDefault()
               ?? sized.OrderBy(height).ThenByDescending(bandwidth).First();
    }

    /// <summary>The distinct sizes on offer, largest first, each with its highest data rate.</summary>
    public static IReadOnlyList<StreamQuality> Summarize(IEnumerable<(int Height, long Bandwidth)> versions) =>
        versions.GroupBy(v => v.Height)
            .Select(g => new StreamQuality(g.Key, g.Max(v => v.Bandwidth)))
            .OrderByDescending(q => q.Height).ThenByDescending(q => q.Bandwidth)
            .ToList();
}
