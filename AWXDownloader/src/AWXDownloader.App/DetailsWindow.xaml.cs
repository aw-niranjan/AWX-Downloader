using System.Windows;
using System.Windows.Threading;
using AWXDownloader.Core;

namespace AWXDownloader.App;

/// <summary>A live view of one download: where its connections are and how far each has got.</summary>
public partial class DetailsWindow : Window
{
    public sealed record ConnectionRow(int Number, string Range, string Downloaded, string State);

    private readonly DownloadManager _manager;
    private readonly DownloadItem _item;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public DetailsWindow(DownloadManager manager, DownloadItem item)
    {
        InitializeComponent();
        _manager = manager;
        _item = item;
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        Refresh();
    }

    private void Refresh()
    {
        var item = _item;
        var row = new DownloadRow(item);
        var state = item.State;
        var active = state is DownloadState.Starting or DownloadState.Downloading;

        NameText.Text = item.FileName;
        StatusText.Text = string.IsNullOrEmpty(item.Note) || state == DownloadState.Failed ? row.StatusText : $"{row.StatusText}. {item.Note}";
        ProgressText.Text = string.Join("  ·  ", new[] { row.PercentText, row.SizeText }.Where(s => s.Length > 0));
        SpeedText.Text = string.Join("  ·  ", new[] { row.SpeedText, row.TimeLeftText.Length > 0 ? row.TimeLeftText + " left" : "" }.Where(s => s.Length > 0));
        UrlText.Text = item.Url;
        PathText.Text = item.FinalPath;
        CategoryText.Text = item.Category;

        var isStream = item.Kind != DownloadKind.File;
        ResumeText.Text = state == DownloadState.Completed ? "Finished"
            : isStream ? "Yes: parts already downloaded are kept"
            : item.TotalBytes is null ? "Not known until the download has started"
            : item.Resumable ? "Yes: this server allows a download to continue where it stopped"
            : "No: this server restarts the file from the beginning if interrupted";

        var segments = item.Snapshot().Segments.OrderBy(s => s.Start).ToList();
        Map.Update(state == DownloadState.Completed ? Array.Empty<Segment>() : segments, item.TotalBytes ?? 0, item.Progress);

        var rows = segments.Select((segment, index) =>
        {
            var size = segment.End - segment.Start + 1;
            var done = segment.Position - segment.Start;
            return new ConnectionRow(index + 1,
                $"{Format.Bytes(segment.Start)} to {Format.Bytes(segment.End + 1)}",
                $"{Format.Bytes(done)} of {Format.Bytes(size)}",
                segment.Remaining <= 0 ? "Done" : segment.Claimed && active ? "Downloading" : "Waiting");
        }).ToList();

        // Replace the rows only when something changed, so the selection and scroll position survive.
        if (Connections.ItemsSource is not List<ConnectionRow> shown || !shown.SequenceEqual(rows)) Connections.ItemsSource = rows;
        ConnectionsHeading.Text = rows.Count == 0 ? "Connections" : $"Parts of the file ({rows.Count}), {item.ActiveConnections} downloading now";
        Connections.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoConnectionsText.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        NoConnectionsText.Text = state == DownloadState.Completed ? "This download has finished."
            : isStream ? item.PartsTotal > 0 ? $"A video stream: {item.PartsDone} of {item.PartsTotal} parts downloaded, {item.ActiveConnections} connections in use." : "A video stream. Its parts are listed once it starts."
            : active && !item.Resumable && item.TotalBytes is not null ? "This server does not allow parallel connections, so the file is coming down in one piece."
            : "The file is divided into parts when the download starts.";

        PauseResumeButton.Visibility = state == DownloadState.Completed ? Visibility.Collapsed : Visibility.Visible;
        PauseResumeButton.Content = active || state == DownloadState.Queued ? "Pause" : "Resume";
    }

    private void OnPauseResume(object sender, RoutedEventArgs e)
    {
        if (_item.State is DownloadState.Starting or DownloadState.Downloading or DownloadState.Queued) _manager.Pause(_item.Id);
        else _manager.Start(_item.Id);
        Refresh();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
