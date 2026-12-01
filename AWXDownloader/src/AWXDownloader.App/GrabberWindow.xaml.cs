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

        public override string ToString() => FileName; // what screen readers announce for the row
    }

    private readonly HttpClient _http;
    private readonly DownloadManager _manager;
    private readonly ObservableCollection<ResultRow> _rows = new();
    private CancellationTokenSource? _scan;

    public IReadOnlyList<string> SelectedUrls { get; private set; } = Array.Empty<string>();
    public string PageUrl { get; private set; } = "";
    public bool StartNow { get; private set; }

    public GrabberWindow(DownloadManager manager)
    {
        InitializeComponent();
        L.Apply(this);
        _manager = manager;
        _http = manager.CreatePageClient(); // follows the app's proxy settings; disposed when this window closes
        RefreshTemplates(null);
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
        ScanButton.Content = L.T("Stop");
        SetStatus(L.T("Reading the page…"), isError: false);
        var progress = new Progress<GrabberProgress>(p =>
            SetStatus(L.F("Pages read: {0}. Files found so far: {1}…", p.PagesRead, p.FilesFound), isError: false));

        try
        {
            var files = await new SiteGrabber(_http).RunAsync(options, progress, _scan.Token);
            foreach (var file in files.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase))
                _rows.Add(new ResultRow { FileName = file.FileName, Url = file.Url });
            PageUrl = options.StartUrl;
            SetStatus(files.Count == 0
                ? L.T("No files of those types were found. Try more file types, or search linked pages too.")
                : files.Count == 1 ? L.T("Found 1 file. Untick it if you do not want it.") : L.F("Found {0} files. Untick any you do not want.", files.Count), isError: false);
        }
        catch (OperationCanceledException)
        {
            SetStatus(L.T("Scan stopped."), isError: false);
        }
        catch (Exception ex) when (ex is ArgumentException or DownloadFailedException or HttpRequestException)
        {
            SetStatus(L.T(ex.Message), isError: true);
        }
        finally
        {
            _scan.Dispose();
            _scan = null;
            ScanButton.Content = L.T("Scan");
            UpdateButtons();
        }
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText.Text = text;
        StatusText.Foreground = (System.Windows.Media.Brush)FindResource(isError ? "Danger" : "Muted");
    }

    // ---- saved settings ----

    private IEnumerable<CheckBox> TypeBoxes => TypesPanel.Children.OfType<CheckBox>();

    private void RefreshTemplates(string? select)
    {
        var names = _manager.Settings.ScanTemplates.Select(t => t.Name).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        TemplateBox.ItemsSource = names;
        TemplateBox.SelectedItem = select is not null && names.Contains(select) ? select : null;
        DeleteTemplateButton.IsEnabled = TemplateBox.SelectedItem is not null;
    }

    private void OnTemplateChosen(object sender, SelectionChangedEventArgs e)
    {
        if (DeleteTemplateButton is null) return; // raised while the window is still being built
        DeleteTemplateButton.IsEnabled = TemplateBox.SelectedItem is not null;
        if (_manager.Settings.ScanTemplates.FirstOrDefault(t => t.Name == TemplateBox.SelectedItem as string) is not { } template) return;
        DepthBox.SelectedIndex = Math.Clamp(template.Depth, 0, DepthBox.Items.Count - 1);
        SameSiteBox.IsChecked = template.SameSiteOnly;
        foreach (var box in TypeBoxes) box.IsChecked = template.FileTypes.Contains(box.Uid); // Uid stays the same in every language
        OtherBox.Text = template.OtherExtensions;
    }

    private void OnSaveTemplate(object sender, RoutedEventArgs e)
    {
        var dialog = new InputWindow(L.T("Save these settings"), L.T("Name for these settings"),
            L.T("The file types, search depth and same-site choice are saved. The page address is not."),
            TemplateBox.SelectedItem as string ?? "", L.T("Save"),
            name => name.Length == 0 ? L.T("Enter a name.") : name.Length > 60 ? L.T("Use a shorter name.") : null) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var settings = _manager.Settings;
        settings.ScanTemplates.RemoveAll(t => string.Equals(t.Name, dialog.Value, StringComparison.CurrentCultureIgnoreCase)); // same name replaces
        settings.ScanTemplates.Add(new ScanTemplate
        {
            Name = dialog.Value,
            Depth = DepthBox.SelectedIndex,
            SameSiteOnly = SameSiteBox.IsChecked == true,
            FileTypes = TypeBoxes.Where(b => b.IsChecked == true).Select(b => b.Uid).ToList(),
            OtherExtensions = OtherBox.Text.Trim(),
        });
        _manager.UpdateSettings(settings);
        RefreshTemplates(dialog.Value);
    }

    private void OnDeleteTemplate(object sender, RoutedEventArgs e)
    {
        if (TemplateBox.SelectedItem is not string name) return;
        var settings = _manager.Settings;
        settings.ScanTemplates.RemoveAll(t => t.Name == name);
        _manager.UpdateSettings(settings);
        RefreshTemplates(null);
    }

    private void OnMirror(object sender, RoutedEventArgs e) => new MirrorWindow(_manager, UrlBox.Text.Trim()) { Owner = Owner ?? this }.Show();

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
        QueueButton.Content = chosen > 1 ? L.F("Add {0} to queue", chosen) : L.T("Add to queue");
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
