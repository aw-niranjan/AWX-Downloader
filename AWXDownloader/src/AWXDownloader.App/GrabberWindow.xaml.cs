using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using AWXDownloader.Core;

namespace AWXDownloader.App;

public partial class GrabberWindow : Window
{
    public sealed class ResultRow : INotifyPropertyChanged
    {
        private bool _isChecked = true;
        public required string FileName { get; init; }
        public required string Url { get; init; }
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly HttpClient _http;
    private readonly ObservableCollection<ResultRow> _rows = new();
    private CancellationTokenSource? _scan;

    public IReadOnlyList<string> SelectedUrls { get; private set; } = Array.Empty<string>();
    public string PageUrl { get; private set; } = "";
    public bool StartNow { get; private set; }

    /// <param name="http">A client that follows the app's proxy settings. This window disposes it.</param>
    public GrabberWindow(HttpClient http)
    {
        InitializeComponent();
        _http = http;
        Results.ItemsSource = _rows;
        Loaded += (_, _) => UrlBox.Focus();
        Closed += (_, _) =>
        {
            _scan?.Cancel();
            _http.Dispose();
        };
    }

    private async void OnScan(object sender, RoutedEventArgs e)
    {
        if (_scan is not null)
        {
            _scan.Cancel(); // the button reads "Stop" while a scan is running
            return;
        }

        var extensions = TypesPanel.Children.OfType<CheckBox>().Where(b => b.IsChecked == true)
            .SelectMany(b => ((string)b.Tag).Split(','))
            .Concat(OtherBox.Text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        var options = new GrabberOptions(UrlBox.Text.Trim(), DepthBox.SelectedIndex, SameSiteBox.IsChecked == true, extensions);

        _rows.Clear();
        UpdateButtons();
        _scan = new CancellationTokenSource();
        ScanButton.Content = "Stop";
        SetStatus("Reading the page…", isError: false);
        var progress = new Progress<GrabberProgress>(p =>
            SetStatus($"Read {p.PagesRead} page{(p.PagesRead == 1 ? "" : "s")}, found {p.FilesFound} file{(p.FilesFound == 1 ? "" : "s")} so far…", isError: false));

        try
        {
            var files = await new SiteGrabber(_http).RunAsync(options, progress, _scan.Token);
            foreach (var file in files.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase))
                _rows.Add(new ResultRow { FileName = file.FileName, Url = file.Url });
            PageUrl = options.StartUrl;
            SetStatus(files.Count == 0
                ? "No files of those types were found. Try more file types, or search linked pages too."
                : $"Found {files.Count} file{(files.Count == 1 ? "" : "s")}. Untick any you do not want.", isError: false);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Scan stopped.", isError: false);
        }
        catch (Exception ex) when (ex is ArgumentException or DownloadFailedException or HttpRequestException)
        {
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            _scan.Dispose();
            _scan = null;
            ScanButton.Content = "Scan";
            UpdateButtons();
        }
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText.Text = text;
        StatusText.Foreground = (System.Windows.Media.Brush)FindResource(isError ? "Danger" : "Muted");
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        var check = SelectAllBox.IsChecked == true;
        foreach (var row in _rows) row.IsChecked = check;
        UpdateButtons();
    }

    private void OnRowToggled(object sender, RoutedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        var chosen = _rows.Count(r => r.IsChecked);
        NowButton.IsEnabled = QueueButton.IsEnabled = chosen > 0;
        SelectAllBox.IsEnabled = _rows.Count > 0;
        SelectAllBox.IsChecked = _rows.Count > 0 && chosen == _rows.Count ? true : chosen == 0 ? false : null;
        QueueButton.Content = chosen > 1 ? $"Add {chosen} to queue" : "Add to queue";
    }

    private void OnNow(object sender, RoutedEventArgs e) => Finish(startNow: true);

    private void OnQueue(object sender, RoutedEventArgs e) => Finish(startNow: false);

    private void Finish(bool startNow)
    {
        SelectedUrls = _rows.Where(r => r.IsChecked).Select(r => r.Url).ToList();
        StartNow = startNow;
        DialogResult = true;
    }
}
