using System.Windows;
using System.Windows.Controls;
using AWXDownloader.Core;
using Microsoft.Win32;

namespace AWXDownloader.App;

public partial class AddDownloadWindow : Window
{
    /// <summary>One entry of the quality list. Height null means "use my default"; 0 means the best available.</summary>
    public sealed record QualityChoice(string Label, int? Height)
    {
        public override string ToString() => Label; // what screen readers announce for the list item
    }

    private readonly AddRequest _initial;
    private readonly string _defaultDirectory;
    private readonly DownloadManager _manager;
    private CancellationTokenSource? _checking;

    public AddRequest? Result { get; private set; }
    public bool StartNow { get; private set; }

    public AddDownloadWindow(DownloadManager manager, AddRequest initial)
    {
        InitializeComponent();
        L.Apply(this);
        _manager = manager;
        var settings = manager.Settings;
        _initial = initial;
        _defaultDirectory = settings.DefaultDirectory;
        UrlBox.Text = initial.Url;
        FolderBox.Text = initial.Directory ?? _defaultDirectory;
        FolderHint.Text = settings.SortIntoCategoryFolders
            ? L.T("Left as it is, the file goes into a subfolder for its type, such as Video or Music.")
            : "";
        NameBox.Text = initial.FileName ?? "";
        StreamBox.IsChecked = initial.Kind != DownloadKind.File || LooksLikeStream(initial.Url);

        ShowStandardQualities();
        QualityPanel.IsEnabled = StreamBox.IsChecked == true;
        Closed += (_, _) => _checking?.Cancel();

        Loaded += (_, _) =>
        {
            UrlBox.Focus();
            UrlBox.SelectAll();
        };
    }

    private static bool LooksLikeStream(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
        (uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase));

    private void OnUrlChanged(object sender, TextChangedEventArgs e)
    {
        if (StreamBox is null) return; // raised once while the window is still being built
        ErrorText.Visibility = Visibility.Collapsed;
        if (LooksLikeStream(UrlBox.Text)) StreamBox.IsChecked = true;
    }

    // ---- stream quality ----

    private static string Describe(int height) => height > 0 ? L.F("up to {0}p", height) : L.T("best available");

    /// <summary>The list before the stream has been looked at: the usual picture sizes, as upper limits.</summary>
    private void ShowStandardQualities()
    {
        var choices = new List<QualityChoice>
        {
            new(L.F("My usual choice ({0})", Describe(_manager.Settings.PreferredStreamHeight)), null),
            new(L.T("Best available"), 0),
        };
        choices.AddRange(StreamQualities.CommonHeights.Select(h => new QualityChoice(L.F("Up to {0}p", h), h)));
        QualityBox.ItemsSource = choices;
        QualityBox.SelectedIndex = _initial.MaxStreamHeight is int wanted ? Math.Max(0, choices.FindIndex(c => c.Height == wanted)) : 0;
        QualityHint.Text = L.T("If the stream has nothing that small, the smallest it offers is downloaded.");
    }

    private void OnStreamToggled(object sender, RoutedEventArgs e)
    {
        if (QualityPanel is not null) QualityPanel.IsEnabled = StreamBox.IsChecked == true;
    }

    /// <summary>Reads the stream's playlist and replaces the list with the sizes it really offers.</summary>
    private async void OnCheckQuality(object sender, RoutedEventArgs e)
    {
        _checking?.Cancel();
        var checking = _checking = new CancellationTokenSource();
        CheckQualityButton.IsEnabled = false;
        QualityHint.Text = L.T("Reading the stream…");
        QualityHint.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        try
        {
            var url = UrlBox.Text.Trim();
            var offered = await _manager.ListStreamQualitiesAsync(url, url == _initial.Url ? _initial.Headers : null, checking.Token);
            var sized = offered.Where(q => q.Height > 0).ToList();
            if (sized.Count == 0)
            {
                QualityHint.Text = L.T("This stream comes in one quality only.");
                return;
            }
            var choices = new List<QualityChoice> { new(L.F("Best available ({0}p)", sized[0].Height), 0) };
            choices.AddRange(sized.Select(q => new QualityChoice(q.Label, q.Height)));
            QualityBox.ItemsSource = choices;
            QualityBox.SelectedIndex = 0;
            QualityHint.Text = sized.Count == 1 ? L.T("This stream offers 1 size.") : L.F("This stream offers {0} sizes.", sized.Count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ArgumentException or DownloadFailedException or NotSupportedException or HttpStatusException or HttpRequestException)
        {
            QualityHint.Text = L.F("Could not read the stream: {0}", ex.Message);
            QualityHint.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
        }
        finally
        {
            if (ReferenceEquals(_checking, checking))
            {
                CheckQualityButton.IsEnabled = true;
                _checking = null;
            }
            checking.Dispose();
        }
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = L.T("Choose where to save") };
        if (Directory.Exists(FolderBox.Text)) dialog.InitialDirectory = FolderBox.Text;
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    private void OnNow(object sender, RoutedEventArgs e) => Finish(startNow: true);

    private void OnLater(object sender, RoutedEventArgs e) => Finish(startNow: false);

    private void Finish(bool startNow)
    {
        var url = UrlBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            ShowError(L.T("Enter a web address that starts with http:// or https://."));
            return;
        }

        var folder = FolderBox.Text.Trim();
        if (folder.Length == 0 || !Path.IsPathFullyQualified(folder))
        {
            ShowError(L.T("Choose the folder to save into."));
            return;
        }

        var name = NameBox.Text.Trim();
        Result = new AddRequest(url, FolderChoice.OrAutomatic(folder, _defaultDirectory), name.Length == 0 ? null : name,
            // HLS or DASH: the downloader reads the playlist to tell which, so either label works.
            StreamBox.IsChecked == true ? DownloadKind.Hls : DownloadKind.File,
            // Keep the cookies and referrer the browser sent, as long as the address is unchanged.
            url == _initial.Url ? _initial.Headers : null,
            StreamBox.IsChecked == true ? (QualityBox.SelectedItem as QualityChoice)?.Height : null);
        StartNow = startNow;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
