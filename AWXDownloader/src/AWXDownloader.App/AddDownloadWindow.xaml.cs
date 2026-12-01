using System.Windows;
using System.Windows.Controls;
using AWXDownloader.Core;
using Microsoft.Win32;

namespace AWXDownloader.App;

public partial class AddDownloadWindow : Window
{
    private readonly AddRequest _initial;
    private readonly string _defaultDirectory;

    public AddRequest? Result { get; private set; }
    public bool StartNow { get; private set; }

    public AddDownloadWindow(Settings settings, AddRequest initial)
    {
        InitializeComponent();
        _initial = initial;
        _defaultDirectory = settings.DefaultDirectory;
        UrlBox.Text = initial.Url;
        FolderBox.Text = initial.Directory ?? _defaultDirectory;
        FolderHint.Text = settings.SortIntoCategoryFolders
            ? "Left as it is, the file goes into a subfolder for its type, such as Video or Music."
            : "";
        NameBox.Text = initial.FileName ?? "";
        StreamBox.IsChecked = initial.Kind != DownloadKind.File || LooksLikeStream(initial.Url);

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

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose where to save" };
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
            ShowError("Enter a web address that starts with http:// or https://.");
            return;
        }

        var folder = FolderBox.Text.Trim();
        if (folder.Length == 0 || !Path.IsPathFullyQualified(folder))
        {
            ShowError("Choose the folder to save into.");
            return;
        }

        var name = NameBox.Text.Trim();
        Result = new AddRequest(url, FolderChoice.OrAutomatic(folder, _defaultDirectory), name.Length == 0 ? null : name,
            // HLS or DASH: the downloader reads the playlist to tell which, so either label works.
            StreamBox.IsChecked == true ? DownloadKind.Hls : DownloadKind.File,
            // Keep the cookies and referrer the browser sent, as long as the address is unchanged.
            url == _initial.Url ? _initial.Headers : null);
        StartNow = startNow;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
