using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AWXDownloader.Core;

namespace AWXDownloader.App;

public partial class MainWindow : Window
{
    /// <summary>One line of the sidebar: a way of narrowing the list, with a live count.</summary>
    public sealed class Filter : INotifyPropertyChanged
    {
        private int _count;
        public required string Label { get; init; }
        public required Func<DownloadItem, bool> Matches { get; init; }
        public Thickness Margin { get; init; }
        public string CountText => _count == 0 ? "" : _count.ToString();
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetCount(int count)
        {
            if (count == _count) return;
            _count = count;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountText)));
        }
    }

    private const int WmClipboardUpdate = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr window);

    private readonly DownloadManager _manager;
    private readonly ObservableCollection<DownloadRow> _rows = new();
    private readonly ObservableCollection<Filter> _filters = new();
    private readonly DispatcherTimer _timer;
    private string? _lastClipboardUrl;
    private IntPtr _handle;

    /// <summary>Set by the app when it is really quitting, so closing is not turned into hiding.</summary>
    public bool AllowClose { get; set; }

    /// <summary>Raised when closing the window sent it to the notification area instead.</summary>
    public event Action? HiddenToTray;

    public MainWindow(DownloadManager manager)
    {
        InitializeComponent();
        _manager = manager;
        List.ItemsSource = _rows;
        Sidebar.ItemsSource = _filters;
        BuildFilters();

        _manager.Changed += OnManagerChanged;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshRows();
        _timer.Start();

        InputBindings.Add(new KeyBinding(new RelayCommand(() => OnAdd(this, new RoutedEventArgs())), Key.N, ModifierKeys.Control));
        List.InputBindings.Add(new KeyBinding(new RelayCommand(() => OnRemove(this, new RoutedEventArgs())), Key.Delete, ModifierKeys.None));

        // A window handle is needed to hear about clipboard changes, even when started hidden.
        _handle = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(_handle)?.AddHook(WindowHook);
        AddClipboardFormatListener(_handle);

        RefreshRows();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose && _manager.Settings.KeepRunningInTray)
        {
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _manager.Changed -= OnManagerChanged;
        if (_handle != IntPtr.Zero) RemoveClipboardFormatListener(_handle);
        base.OnClosed(e);
    }

    private void OnManagerChanged() => Dispatcher.BeginInvoke(RefreshRows);

    private IEnumerable<DownloadItem> Selected => List.SelectedItems.Cast<DownloadRow>().Select(r => r.Item).ToList();

    // ---- sidebar -------------------------------------------------------------------------

    private void BuildFilters()
    {
        var selected = (Sidebar.SelectedItem as Filter)?.Label;
        _filters.Clear();
        _filters.Add(new Filter { Label = "All downloads", Matches = _ => true });
        _filters.Add(new Filter { Label = "Unfinished", Matches = i => i.State != DownloadState.Completed });
        _filters.Add(new Filter { Label = "Finished", Matches = i => i.State == DownloadState.Completed });

        var first = true;
        foreach (var name in _manager.Settings.Categories.Select(c => c.Name).Append(Category.General))
        {
            // Extra space above the first category separates the two groups.
            _filters.Add(new Filter { Label = name, Matches = i => i.Category == name, Margin = new Thickness(0, first ? 12 : 0, 0, 0) });
            first = false;
        }
        Sidebar.SelectedItem = _filters.FirstOrDefault(f => f.Label == selected) ?? _filters[0];
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sidebar.SelectedItem is null && _filters.Count > 0)
        {
            Sidebar.SelectedItem = _filters[0]; // something is always selected
            return;
        }
        RefreshRows();
    }

    // ---- list ----------------------------------------------------------------------------

    /// <summary>Brings the list in line with the manager and the chosen filter, then updates every row.</summary>
    private void RefreshRows()
    {
        var items = _manager.Items;
        var filter = Sidebar.SelectedItem as Filter ?? _filters[0];
        var wanted = items.Where(filter.Matches).ToList();
        var wantedIds = wanted.Select(i => i.Id).ToHashSet();
        var shownIds = _rows.Select(r => r.Item.Id).ToHashSet();

        foreach (var row in _rows.Where(r => !wantedIds.Contains(r.Item.Id)).ToList()) _rows.Remove(row);
        foreach (var item in wanted.Where(i => !shownIds.Contains(i.Id)))
        {
            // Newest first, whatever order rows come and go in as the filter changes.
            var index = 0;
            while (index < _rows.Count && _rows[index].Item.AddedUtc > item.AddedUtc) index++;
            _rows.Insert(index, new DownloadRow(item));
        }
        foreach (var row in _rows) row.Refresh();
        foreach (var entry in _filters) entry.SetCount(items.Count(entry.Matches));

        EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_rows.Count == 0)
        {
            var nothingAtAll = items.Count == 0;
            EmptyTitle.Text = nothingAtAll ? "No downloads yet" : $"Nothing in “{filter.Label}”";
            EmptyHint.Text = nothingAtAll
                ? "Choose Add download and paste a web address. With the browser extension installed, downloads and videos you pick in the browser appear here too."
                : "Choose All downloads on the left to see everything.";
        }

        var active = items.Count(i => i.State is DownloadState.Starting or DownloadState.Downloading);
        var queued = items.Count(i => i.State == DownloadState.Queued);
        var speed = items.Sum(i => i.State == DownloadState.Downloading ? i.SpeedBytesPerSecond : 0);
        var summary = active == 0 ? "Nothing downloading" : $"{active} downloading · {Format.Bytes((long)speed)}/s";
        if (queued > 0) summary += $" · {queued} queued";
        if (_manager.QueueRunning) summary += " · queue running";
        SummaryText.Text = summary;

        var settings = _manager.Settings;
        var limit = settings.SpeedLimitKBps > 0 ? $"Speed limit {settings.SpeedLimitKBps} KB/s" : "No speed limit";
        if (settings.Schedule.Enabled) limit += $" · scheduled {settings.Schedule.Start:hh\\:mm}";
        LimitText.Text = limit;

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var selected = Selected.ToList();
        ResumeButton.IsEnabled = selected.Any(i => i.State is DownloadState.Paused or DownloadState.Failed or DownloadState.Queued);
        PauseButton.IsEnabled = selected.Any(i => i.State is DownloadState.Starting or DownloadState.Downloading or DownloadState.Queued);
        RemoveButton.IsEnabled = selected.Count > 0;

        var items = _manager.Items;
        StartQueueButton.IsEnabled = !_manager.QueueRunning && items.Any(i => i.State == DownloadState.Queued);
        StopQueueButton.IsEnabled = _manager.QueueRunning;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    // ---- adding --------------------------------------------------------------------------

    private void OnAdd(object sender, RoutedEventArgs e) => ShowAddDialog(new AddRequest(ClipboardUrl() ?? ""));

    private static string? ClipboardUrl()
    {
        try
        {
            var text = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            return text.Length < 2000 && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? text : null;
        }
        catch (ExternalException)
        {
            return null; // another program has the clipboard open
        }
    }

    /// <summary>A download or video handed over by the browser extension or the command line.</summary>
    public void HandleBrowserRequest(IpcRequest request)
    {
        var add = request.ToAddRequest();
        if (_manager.Settings.ConfirmBrowserDownloads)
        {
            BringToFront();
            ShowAddDialog(add);
            return;
        }
        TryAdd(() => _manager.Add(add, startNow: true));
    }

    public void ShowAddDialog(AddRequest initial)
    {
        var dialog = new AddDownloadWindow(_manager.Settings, initial) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is { } request)
            TryAdd(() => _manager.Add(request, dialog.StartNow));
    }

    private void OnAddList(object sender, RoutedEventArgs e)
    {
        var dialog = new BatchWindow(_manager.Settings) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        TryAdd(() =>
        {
            foreach (var url in dialog.Urls) _manager.Add(new AddRequest(url, dialog.Folder), dialog.StartNow);
        });
    }

    private void OnScanPage(object sender, RoutedEventArgs e)
    {
        var dialog = new GrabberWindow(_manager.CreatePageClient()) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        // Many sites only serve files to requests that name the page they were linked from.
        var headers = new Dictionary<string, string> { ["Referer"] = dialog.PageUrl };
        TryAdd(() =>
        {
            foreach (var url in dialog.SelectedUrls) _manager.Add(new AddRequest(url, Headers: headers), dialog.StartNow);
        });
    }

    private void TryAdd(Action add)
    {
        try
        {
            add();
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void BringToFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;  // nudges Windows into raising the window when another app has focus
        Topmost = false;
    }

    // ---- clipboard -----------------------------------------------------------------------

    private IntPtr WindowHook(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmClipboardUpdate && _manager.Settings.MonitorClipboard)
            Dispatcher.BeginInvoke(OfferClipboardDownload); // after Windows has finished updating the clipboard
        return IntPtr.Zero;
    }

    private void OfferClipboardDownload()
    {
        var url = ClipboardUrl();
        if (url is null || url == _lastClipboardUrl) return;
        _lastClipboardUrl = url; // each address is offered once, including ones the user turns down

        // Only addresses that look like a file are worth interrupting for; ordinary page links are not.
        var path = new Uri(url).AbsolutePath;
        var looksLikeFile = _manager.Settings.CategoryFor(path) is not null ||
                            path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeFile || OwnedWindows.Count > 0) return;
        if (_manager.Items.Any(i => i.Url == url)) return;

        BringToFront();
        ShowAddDialog(new AddRequest(url));
    }

    // ---- actions on the selection --------------------------------------------------------

    private void OnResume(object sender, RoutedEventArgs e)
    {
        foreach (var item in Selected) _manager.Start(item.Id);
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        foreach (var item in Selected) _manager.Pause(item.Id);
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        var selected = Selected.ToList();
        if (selected.Count == 0) return;

        var unfinished = selected.Count(i => i.State != DownloadState.Completed);
        if (unfinished > 0)
        {
            var message = unfinished == 1
                ? "Remove this unfinished download? What has been downloaded so far will be deleted."
                : $"Remove {unfinished} unfinished downloads? What has been downloaded so far will be deleted.";
            if (MessageBox.Show(this, message, "Remove downloads", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
        }

        // Finished files stay on disk; only the list entry goes.
        foreach (var item in selected) _manager.Remove(item.Id, deleteFiles: false);
    }

    private void OnChangeAddress(object sender, RoutedEventArgs e)
    {
        var item = Selected.FirstOrDefault();
        if (item is null) return;
        if (item.State == DownloadState.Completed)
        {
            MessageBox.Show(this, "This download has already finished.", "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (item.State is DownloadState.Starting or DownloadState.Downloading)
        {
            MessageBox.Show(this, "Pause the download first, then change its address.", "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new InputWindow("Change address", $"New web address for {item.FileName}",
            "Use this when a download link has expired. Get a fresh link from the website and paste it here; the download carries on from where it stopped.",
            item.Url, "Save",
            value =>
            {
                try
                {
                    _manager.ChangeUrl(item.Id, value);
                    return null;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return ex.Message;
                }
            }) { Owner = this };
        dialog.ShowDialog();
    }

    private void OnStartQueue(object sender, RoutedEventArgs e) => _manager.StartQueue();

    private void OnStopQueue(object sender, RoutedEventArgs e) => _manager.StopQueue();

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_manager.Settings) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is not null)
        {
            _manager.UpdateSettings(dialog.Result);
            RefreshRows();
        }
    }

    /// <summary>Double-click opens a finished file, and shows the details of one that is not finished.</summary>
    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a double-click on a row counts, not one on a column header or the empty area.
        if (e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(List, source) is not DataGridRow) return;
        var item = Selected.FirstOrDefault();
        if (item is null) return;
        if (item.State == DownloadState.Completed) OnOpen(sender, e);
        else OnDetails(sender, e);
    }

    private void OnDetails(object sender, RoutedEventArgs e)
    {
        var item = Selected.FirstOrDefault();
        if (item is not null) new DetailsWindow(_manager, item) { Owner = this }.Show();
    }

    private void OnConvert(object sender, RoutedEventArgs e)
    {
        var item = Selected.FirstOrDefault();
        if (item is null) return;
        if (item.State != DownloadState.Completed || !File.Exists(item.FinalPath))
        {
            MessageBox.Show(this, item.State == DownloadState.Completed ? "This file has been moved or deleted." : "A download can be converted once it has finished.",
                "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_manager.FfmpegPath is not { } ffmpeg)
        {
            MessageBox.Show(this, Ffmpeg.MissingMessage, "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new ConvertWindow(ffmpeg, item.FinalPath) { Owner = this }.Show();
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        var item = Selected.FirstOrDefault();
        if (item is null || item.State != DownloadState.Completed) return;
        if (!File.Exists(item.FinalPath))
        {
            MessageBox.Show(this, "This file has been moved or deleted.", "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Process.Start(new ProcessStartInfo(item.FinalPath) { UseShellExecute = true });
    }

    private void OnShowInFolder(object sender, RoutedEventArgs e)
    {
        var item = Selected.FirstOrDefault();
        if (item is null) return;
        if (item.State == DownloadState.Completed && File.Exists(item.FinalPath))
            Process.Start("explorer.exe", $"/select,\"{item.FinalPath}\"");
        else if (Directory.Exists(item.Directory))
            Process.Start(new ProcessStartInfo(item.Directory) { UseShellExecute = true });
    }

    private void OnCopyAddress(object sender, RoutedEventArgs e)
    {
        var item = Selected.FirstOrDefault();
        if (item is null) return;
        _lastClipboardUrl = item.Url; // copying from our own list must not trigger the clipboard offer
        try { Clipboard.SetText(item.Url); }
        catch (ExternalException) { }
    }

    private sealed class RelayCommand : ICommand
    {
        private readonly Action _action;
        public RelayCommand(Action action) => _action = action;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _action();
    }
}
