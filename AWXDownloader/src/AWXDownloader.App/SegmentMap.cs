using System.Windows;
using System.Windows.Media;
using AWXDownloader.Core;

namespace AWXDownloader.App;

/// <summary>
/// A bar showing the whole file from left to right: the parts already downloaded are filled in,
/// and a marker shows where each connection is working.
/// </summary>
public sealed class SegmentMap : FrameworkElement
{
    // Looked up each time it draws, so a theme change shows at once.
    private static Brush Track => Theme.Brush("Track");
    private static Brush Done => Theme.Brush("Accent");
    private static Brush Active => Theme.Brush("Marker");

    private IReadOnlyList<Segment> _segments = Array.Empty<Segment>();
    private long _total;
    private double? _fraction;

    /// <summary>Shows a file's segments. With no segments, <paramref name="fraction"/> fills the bar from the left instead.</summary>
    public void Update(IReadOnlyList<Segment> segments, long total, double? fraction)
    {
        _segments = segments;
        _total = total;
        _fraction = fraction;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        drawing.DrawRoundedRectangle(Track, null, new Rect(0, 0, width, height), 3, 3);

        if (_segments.Count == 0 || _total <= 0)
        {
            if (_fraction is > 0) drawing.DrawRoundedRectangle(Done, null, new Rect(0, 0, width * Math.Min(1, _fraction.Value), height), 3, 3);
            return;
        }

        foreach (var segment in _segments)
        {
            var left = width * segment.Start / _total;
            var filled = width * (segment.Position - segment.Start) / _total;
            if (filled > 0) drawing.DrawRectangle(Done, null, new Rect(left, 0, Math.Max(1, filled), height));
            // A thin marker at the point each live connection has reached.
            if (segment.Claimed && segment.Remaining > 0)
                drawing.DrawRectangle(Active, null, new Rect(Math.Min(width - 2, left + filled), 0, 2, height));
        }
    }
}
