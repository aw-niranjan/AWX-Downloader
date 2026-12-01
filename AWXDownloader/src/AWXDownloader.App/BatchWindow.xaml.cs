using System.Windows;
using System.Windows.Controls;
using AWXDownloader.Core;
using Microsoft.Win32;

namespace AWXDownloader.App;

public partial class BatchWindow : Window
{
    private readonly string _defaultDirectory;

    public IReadOnlyList<string> Urls { get; private set; } = Array.Empty<string>();

    /// <summary>Null when the default folder was left alone, so files are sorted by type.</summary>
    public string? Folder { get; private set; }

    public bool StartNow { get; private set; }

    public BatchWindow(Settings settings, string initialText = "")
    {
        InitializeComponent();
        L.Apply(this);
        UrlsBox.Text = initialText;
        _defaultDirectory = settings.DefaultDirectory;
        FolderBox.Text = _defaultDirectory;
        FolderHint.Text = settings.SortIntoCategoryFolders
            ? L.T("Left as it is, each file goes into a subfolder for its type, such as Video or Music.")
            : "";
        UpdateCount();
        Loaded += (_, _) => UrlsBox.Focus();
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (CountText is null) return; // raised once while the window is still being built
        UpdateCount();
    }

    private void UpdateCount()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            Urls = BatchUrls.Parse(UrlsBox.Text);
            CountText.Text = Urls.Count switch
            {
                0 => L.T("No web addresses yet"),
                1 => L.T("1 download will be added"),
                _ => L.F("{0} downloads will be added", Urls.Count),
            };
        }
        catch (ArgumentException ex)
        {
            Urls = Array.Empty<string>();
            CountText.Text = "";
            ShowError(L.T(ex.Message));
        }
        NowButton.IsEnabled = QueueButton.IsEnabled = Urls.Count > 0;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = L.T("Choose where to save") };
        if (Directory.Exists(FolderBox.Text)) dialog.InitialDirectory = FolderBox.Text;
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    private void OnNow(object sender, RoutedEventArgs e) => Finish(startNow: true);

    private void OnQueue(object sender, RoutedEventArgs e) => Finish(startNow: false);

    private void Finish(bool startNow)
    {
        var folder = FolderBox.Text.Trim();
        if (folder.Length == 0 || !Path.IsPathFullyQualified(folder))
        {
            ShowError(L.T("Choose the folder to save into."));
            return;
        }
        Folder = FolderChoice.OrAutomatic(folder, _defaultDirectory);
        StartNow = startNow;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}

public static class FolderChoice
{
    /// <summary>Null when the folder is just the default, which lets the app sort the file by type.</summary>
    public static string? OrAutomatic(string folder, string defaultDirectory)
    {
        static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return string.Equals(Normal(folder), Normal(defaultDirectory), StringComparison.OrdinalIgnoreCase) ? null : folder;
    }
}
