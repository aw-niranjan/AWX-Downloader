using System.ComponentModel;
using AWXDownloader.Core;

namespace AWXDownloader.App;

/// <summary>What one line of the download list shows. Refreshed on a timer from the live item.</summary>
public sealed class DownloadRow : INotifyPropertyChanged
{
    public DownloadItem Item { get; }

    public DownloadRow(DownloadItem item)
    {
        Item = item;
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; private set; } = "";
    public string SizeText { get; private set; } = "";
    public double Percent { get; private set; }
    public string PercentText { get; private set; } = "";
    public bool IsIndeterminate { get; private set; }
    public string SpeedText { get; private set; } = "";
    public string TimeLeftText { get; private set; } = "";
    public string StatusText { get; private set; } = "";
    public string Details { get; private set; } = "";
    public bool IsFailed { get; private set; }

    public void Refresh()
    {
        var item = Item;
        var state = item.State;
        var active = state is DownloadState.Starting or DownloadState.Downloading;
        var progress = item.Progress;

        Name = item.FileName;
        SizeText = item.TotalBytes is long total
            ? state == DownloadState.Completed ? Format.Bytes(total) : $"{Format.Bytes(item.DownloadedBytes)} of {Format.Bytes(total)}"
            : item.DownloadedBytes > 0 ? Format.Bytes(item.DownloadedBytes) : "";
        Percent = (progress ?? 0) * 100;
        PercentText = progress is double p ? $"{Math.Floor(p * 100):0}%" : "";
        IsIndeterminate = active && progress is null;
        SpeedText = state == DownloadState.Downloading && item.SpeedBytesPerSecond > 0 ? Format.Bytes((long)item.SpeedBytesPerSecond) + "/s" : "";

        TimeLeftText = "";
        if (state == DownloadState.Downloading && item.SpeedBytesPerSecond > 1 && item.TotalBytes is long size && size > item.DownloadedBytes)
            TimeLeftText = Format.Duration(TimeSpan.FromSeconds((size - item.DownloadedBytes) / item.SpeedBytesPerSecond));

        IsFailed = state == DownloadState.Failed;
        StatusText = state switch
        {
            DownloadState.Queued => item.AutoStart ? "Waiting for a free slot" : "Queued",
            DownloadState.Starting => "Connecting…",
            // A note while a stream is running describes the current step, such as joining its tracks.
            DownloadState.Downloading when item.Kind != DownloadKind.File && !string.IsNullOrEmpty(item.Note) && item.PartsDone >= item.PartsTotal => item.Note,
            DownloadState.Downloading when item.Kind != DownloadKind.File => $"Downloading part {item.PartsDone} of {item.PartsTotal}",
            DownloadState.Downloading => item.ActiveConnections == 1 ? "Downloading · 1 connection" : $"Downloading · {item.ActiveConnections} connections",
            DownloadState.Paused => "Paused",
            DownloadState.Completed => "Done",
            DownloadState.Failed => "Failed: " + (item.Error ?? "unknown error"),
            _ => "",
        };
        Details = string.Join(Environment.NewLine, new[] { item.Url, item.FinalPath, item.Note }.Where(s => !string.IsNullOrEmpty(s)));

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} B" : $"{value:0.0} {units[unit]}";
    }

    public static string Duration(TimeSpan time)
    {
        if (time.TotalHours >= 1) return $"{(int)time.TotalHours}h {time.Minutes}m";
        if (time.TotalMinutes >= 1) return $"{time.Minutes}m {time.Seconds}s";
        return $"{Math.Max(1, time.Seconds)}s";
    }
}
