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

        public override string ToString() => _count == 0 ? Label : $"{Label}, {_count}"; // what screen readers announce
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
    private string? _sortKey;                 // null means newest first
    private bool _sortDescending;
    private Point? _dragStart;

    /// <summary>Set by the app when it is really quitting, so closing is not turned into hiding.</summary>
    public bool AllowClose { get; set; }

    /// <summary>Raised when closing the window sent it to the notification area instead.</summary>
    public event Action? HiddenToTray;

    public MainWindow(DownloadManager manager)
    {
        InitializeComponent();
        L.Apply(this);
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
        _filters.Add(new Filter { Label = L.T("All downloads"), Matches = _ => true });
        _filters.Add(new Filter { Label = L.T("Unfinished"), Matches = i => i.State != DownloadState.Completed });
        _filters.Add(new Filter { Label = L.T("Finished"), Matches = i => i.State == DownloadState.Completed });

        var first = true;
        foreach (var name in _manager.Settings.Categories.Select(c => c.Name).Append(Category.General))
        {
            // Extra space above the first category separates the two groups.
            _filters.Add(new Filter { Label = L.T(name), Matches = i => i.Category == name, Margin = new Thickness(0, first ? 12 : 0, 0, 0) });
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
        var search = SearchBox.Text.Trim();
        var wanted = Sorted(items.Where(filter.Matches).Where(i => search.Length == 0 ||
            i.FileName.Contains(search, StringComparison.OrdinalIgnoreCase) || i.Url.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();
        var wantedIds = wanted.Select(i => i.Id).ToHashSet();

        foreach (var row in _rows.Where(r => !wantedIds.Contains(r.Item.Id)).ToList()) _rows.Remove(row);

        // Put the rows in the wanted order by moving them, not recreating them, so the selection survives.
        var selected = List.SelectedItems.Cast<DownloadRow>().ToList();
        var byId = _rows.ToDictionary(r => r.Item.Id);
        var reordered = false;
        for (var i = 0; i < wanted.Count; i++)
        {
            if (!byId.TryGetValue(wanted[i].Id, out var row))
            {
                _rows.Insert(i, new DownloadRow(wanted[i]));
            }
            else if (!ReferenceEquals(_rows[i], row))
            {
                _rows.Move(_rows.IndexOf(row), i);
                reordered = true;
            }
        }
        if (reordered)
            foreach (var row in selected.Where(r => _rows.Contains(r) && !List.SelectedItems.Contains(r))) List.SelectedItems.Add(row);
        foreach (var row in _rows) row.Refresh();
        foreach (var entry in _filters) entry.SetCount(items.Count(entry.Matches));

        EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_rows.Count == 0)
        {
            var nothingAtAll = items.Count == 0;
            EmptyTitle.Text = nothingAtAll ? L.T("No downloads yet") : search.Length > 0 ? L.F("Nothing matches “{0}”", search) : L.F("Nothing in “{0}”", filter.Label);
            EmptyHint.Text = nothingAtAll
                ? L.T("Choose Add download and paste a web address, or drag a link onto this window. With the browser extension installed, downloads and videos you pick in the browser appear here too.")
                : search.Length > 0 ? L.T("Clear the search box to see everything.") : L.T("Choose All downloads on the left to see everything.");
        }

        var active = items.Count(i => i.State is DownloadState.Starting or DownloadState.Downloading);
        var queued = items.Count(i => i.State == DownloadState.Queued);
        var speed = items.Sum(i => i.State == DownloadState.Downloading ? i.SpeedBytesPerSecond : 0);
        var summary = active == 0 ? L.T("Nothing downloading") : L.F("{0} downloading · {1}/s", active, Format.Bytes((long)speed));
        if (queued > 0) summary += " · " + L.F("{0} queued", queued);
        if (_manager.QueueRunning) summary += " · " + L.T("queue running");
        SummaryText.Text = summary;

        var settings = _manager.Settings;
        var limit = settings.SpeedLimitKBps > 0 ? L.F("Speed limit {0} KB/s", settings.SpeedLimitKBps) : L.T("No speed limit");
        if (settings.Schedule.Enabled) limit += " · " + L.F("scheduled {0}", settings.Schedule.Start.ToString(@"hh\:mm"));
        LimitText.Text = limit;

        UpdateButtons();
    }

    // ---- search and sorting -------------------------------------------------------------

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHint is null) return; // raised once while the window is still being built
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshRows();
    }

    /// <summary>Header clicks cycle a column through ascending, descending and back to newest first.</summary>
    private void OnSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true; // the rows are ordered here, by real values, not by the text shown in the cells
        var key = e.Column.SortMemberPath;
        if (_sortKey != key) (_sortKey, _sortDescending) = (key, false);
        else if (!_sortDescending) _sortDescending = true;
        else _sortKey = null;

        foreach (var column in List.Columns) column.SortDirection = null;
        if (_sortKey is not null)
            e.Column.SortDirection = _sortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        RefreshRows();
    }

    private IEnumerable<DownloadItem> Sorted(IEnumerable<DownloadItem> items)
    {
        static double TimeLeft(DownloadItem i) =>
            i.State == DownloadState.Downloading && i.SpeedBytesPerSecond > 1 && i.TotalBytes is long total
                ? (total - i.DownloadedBytes) / i.SpeedBytesPerSecond
                : double.MaxValue;

        Func<DownloadItem, IComparable>? key = _sortKey switch
        {
            "Name" => i => i.FileName.ToUpperInvariant(),
            "Size" => i => i.TotalBytes ?? -1,
            "Progress" => i => i.Progress ?? -1,
            "Speed" => i => i.State == DownloadState.Downloading ? i.SpeedBytesPerSecond : 0,
            "TimeLeft" => i => TimeLeft(i),
            "Status" => i => (int)i.State,
            _ => null,
        };
        if (key is null) return items.OrderByDescending(i => i.AddedUtc);
        var ordered = _sortDescending ? items.OrderByDescending(key) : items.OrderBy(key);
        return ordered.ThenByDescending(i => i.AddedUtc);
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
        if (ConfirmNotDuplicate(add.Url)) TryAdd(() => _manager.Add(add, startNow: true));
    }

    /// <summary>Links collected from a web page by the browser extension: shown for review before anything is added.</summary>
    public void HandleLinkList(IpcRequest request)
    {
        BringToFront();
        var headers = string.IsNullOrWhiteSpace(request.Referrer) ? null : new Dictionary<string, string> { ["Referer"] = request.Referrer };
        ShowBatchDialog(string.Join(Environment.NewLine, request.Urls ?? new List<string>()), headers);
    }

    /// <summary>
    /// Checks whether this address is already in the list. Returns true when the download should
    /// go ahead; otherwise the existing entry has been selected for the user.
    /// </summary>
    private bool ConfirmNotDuplicate(string url)
    {
        var existing = _manager.FindByUrl(url);
        if (existing is null) return true;

        if (existing.State == DownloadState.Completed)
        {
            var message = File.Exists(existing.FinalPath)
                ? L.F("You have already downloaded this file ({0}). Download it again?", existing.FileName)
                : L.F("You downloaded this file before ({0}), but it has since been moved or deleted. Download it again?", existing.FileName);
            if (MessageBox.Show(this, message, L.T("Already downloaded"), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes) return true;
            SelectItem(existing);
            return false;
        }

        SelectItem(existing);
        MessageBox.Show(this, L.F("This address is already in your list as {0}, and it has not finished. It is selected now, so you can resume it.", existing.FileName),
            L.T("Already in the list"), MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    /// <summary>Adds several addresses, leaving out any already in the list, and says how many were left out.</summary>
    private void AddMany(IEnumerable<string> urls, string? folder, IReadOnlyDictionary<string, string>? headers, bool startNow)
    {
        var skipped = 0;
        var added = 0;
        TryAdd(() =>
        {
            foreach (var url in urls)
            {
                if (_manager.FindByUrl(url) is not null)
                {
                    skipped++;
                    continue;
                }
                _manager.Add(new AddRequest(url, folder, Headers: headers), startNow);
                added++;
            }
        });
        if (skipped > 0)
            MessageBox.Show(this, added == 0
                    ? L.T("All of those addresses are already in your list, so nothing was added.")
                    : L.F("Added: {0}. Already in your list and left out: {1}.", added, skipped),
                "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SelectItem(DownloadItem item)
    {
        // Make sure nothing is hiding it, then select it and bring it into view.
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        if (!ReferenceEquals(Sidebar.SelectedItem, _filters[0])) Sidebar.SelectedItem = _filters[0];
        RefreshRows();
        if (_rows.FirstOrDefault(r => r.Item.Id == item.Id) is not { } row) return;
        List.SelectedItem = row;
        List.ScrollIntoView(row);
    }

    public void ShowAddDialog(AddRequest initial)
    {
        var dialog = new AddDownloadWindow(_manager, initial) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is { } request && ConfirmNotDuplicate(request.Url))
            TryAdd(() => _manager.Add(request, dialog.StartNow));
    }

    private void OnAddList(object sender, RoutedEventArgs e) => ShowBatchDialog("", null);

    private void ShowBatchDialog(string initialText, IReadOnlyDictionary<string, string>? headers)
    {
        var dialog = new BatchWindow(_manager.Settings, initialText) { Owner = this };
        if (dialog.ShowDialog() == true) AddMany(dialog.Urls, dialog.Folder, headers, dialog.StartNow);
    }

    // ---- drag and drop -------------------------------------------------------------------

    private static string? DroppedText(IDataObject data) =>
        data.GetData(DataFormats.UnicodeText) as string ?? data.GetData(DataFormats.Text) as string;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        // Links and text can be dropped here; files cannot (they are what we hand out, not take in).
        e.Effects = DroppedText(e.Data) is { Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DroppedText(e.Data) is not { } text) return;
        IReadOnlyList<string> urls;
        try { urls = BatchUrls.Parse(text); }
        catch (ArgumentException) { return; }
        if (urls.Count == 0) return;

        // Open the dialog after the drop has finished, so the program the link was dragged from is not left waiting.
        Dispatcher.BeginInvoke(() =>
        {
            BringToFront();
            if (urls.Count == 1) ShowAddDialog(new AddRequest(urls[0]));
            else ShowBatchDialog(string.Join(Environment.NewLine, urls), null);
        });
    }

    private void OnListMouseDown(object sender, MouseButtonEventArgs e)
    {
        var onRow = e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(List, source) is DataGridRow;
        _dragStart = onRow ? e.GetPosition(List) : null;
    }

    /// <summary>Dragging finished downloads out of the list hands their files to wherever they are dropped.</summary>
    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(List);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _dragStart = null;
        var files = Selected.Where(i => i.State == DownloadState.Completed && File.Exists(i.FinalPath)).Select(i => i.FinalPath).ToArray();
        if (files.Length > 0) DragDrop.DoDragDrop(List, new DataObject(DataFormats.FileDrop, files), DragDropEffects.Copy);
    }

    private void OnScanPage(object sender, RoutedEventArgs e)
    {
        var dialog = new GrabberWindow(_manager) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        // Many sites only serve files to requests that name the page they were linked from.
        var headers = new Dictionary<string, string> { ["Referer"] = dialog.PageUrl };
        AddMany(dialog.SelectedUrls, null, headers, dialog.StartNow);
    }

    private void TryAdd(Action add)
    {
        try
        {
            add();
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, L.T(ex.Message), "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Warning);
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
                ? L.T("Remove this unfinished download? What has been downloaded so far will be deleted.")
                : L.F("Remove {0} unfinished downloads? What has been downloaded so far will be deleted.", unfinished);
            if (MessageBox.Show(this, message, L.T("Remove downloads"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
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
            MessageBox.Show(this, L.T("This download has already finished."), L.T("AWX Downloader"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (item.State is DownloadState.Starting or DownloadState.Downloading)
        {
            MessageBox.Show(this, L.T("Pause the download first, then change its address."), L.T("AWX Downloader"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new InputWindow(L.T("Change address"), L.F("New web address for {0}", item.FileName),
            L.T("Use this when a download link has expired. Get a fresh link from the website and paste it here; the download carries on from where it stopped."),
            item.Url, L.T("Save"),
            value =>
            {
                try
                {
                    _manager.ChangeUrl(item.Id, value);
                    return null;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return L.T(ex.Message);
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
            Theme.Apply(dialog.Result.Theme); // shows at once; a language change waits for the next start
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

    private void OnScan(object sender, RoutedEventArgs e)
    {
        var finished = Selected.Where(i => i.State == DownloadState.Completed).ToList();
        if (finished.Count == 0)
        {
            MessageBox.Show(this, L.T("A download can be checked for viruses once it has finished."), "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (VirusScanner.Locate(_manager.Settings) is null)
        {
            MessageBox.Show(this, L.T("No virus scanner was found. Choose one under Settings › Behaviour."), "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        foreach (var item in finished) _ = _manager.ScanAsync(item); // the result appears in the Status column
    }

    private void OnConvert(object sender, RoutedEventArgs e)
    {
        var item = Selected.FirstOrDefault();
        if (item is null) return;
        if (item.State != DownloadState.Completed || !File.Exists(item.FinalPath))
        {
            MessageBox.Show(this, item.State == DownloadState.Completed ? L.T("This file has been moved or deleted.") : L.T("A download can be converted once it has finished."),
                "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_manager.FfmpegPath is not { } ffmpeg)
        {
            MessageBox.Show(this, L.T(Ffmpeg.MissingMessage), "AWX Downloader", MessageBoxButton.OK, MessageBoxImage.Information);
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
            MessageBox.Show(this, L.T("This file has been moved or deleted."), L.T("AWX Downloader"), MessageBoxButton.OK, MessageBoxImage.Information);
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
