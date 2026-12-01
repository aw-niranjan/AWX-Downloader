using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using AWXDownloader.Core;
using Microsoft.Win32;

namespace AWXDownloader.App;

public partial class MirrorWindow : Window
{
    private readonly DownloadManager _manager;
    private CancellationTokenSource? _running;
    private MirrorResult? _result;

    public MirrorWindow(DownloadManager manager, string url)
    {
        InitializeComponent();
        L.Apply(this);
        _manager = manager;
        UrlBox.Text = url;
        FolderBox.Text = Path.Combine(manager.Settings.DefaultDirectory, "Sites");
        Loaded += (_, _) => UrlBox.Focus();
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = L.T("Choose where to save the copy") };
        if (Directory.Exists(FolderBox.Text)) dialog.InitialDirectory = FolderBox.Text;
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (_running is not null)
        {
            _running.Cancel(); // the button reads "Stop" while copying
            return;
        }
        if (!int.TryParse(PagesBox.Text.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out var maxPages) || maxPages < 1 || maxPages > 5000)
        {
            SetStatus(L.T("The number of pages must be from 1 to 5000."), isError: true);
            return;
        }

        var options = new MirrorOptions(UrlBox.Text.Trim(), FolderBox.Text.Trim(), DepthBox.SelectedIndex, maxPages, AssetsBox.IsChecked == true);
        _running = new CancellationTokenSource();
        _result = null;
        StartButton.Content = L.T("Stop");
        OpenCopyButton.Visibility = OpenFolderButton.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        SetStatus(L.T("Reading the first page…"), isError: false);
        var progress = new Progress<MirrorProgress>(p =>
        {
            if (_running is not null) SetStatus(L.F("{0} pages and {1} files saved so far ({2})", p.Pages, p.Files, Format.Bytes(p.Bytes)), isError: false);
        });

        try
        {
            using var mirror = _manager.CreateSiteMirror();
            _result = await Task.Run(() => mirror.RunAsync(options, progress, _running.Token));
            var summary = L.F("Saved {0} pages and {1} files ({2}).", _result.Pages, _result.Files, Format.Bytes(_result.Bytes));
            if (_result.Failed > 0) summary += " " + L.F("{0} could not be fetched or were not allowed.", _result.Failed);
            SetStatus(summary, isError: false);
            OpenCopyButton.Visibility = OpenFolderButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            SetStatus(L.T("Stopped. What was saved so far has been kept."), isError: false);
            OpenFolderButton.Visibility = Directory.Exists(options.Folder) ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is ArgumentException or DownloadFailedException or IOException or UnauthorizedAccessException)
        {
            SetStatus(L.T(ex.Message), isError: true);
        }
        finally
        {
            _running.Dispose();
            _running = null;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Hidden;
            StartButton.Content = L.T("Start copying");
        }
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(ForegroundProperty, isError ? "Danger" : "Ink");
    }

    private void OnOpenCopy(object sender, RoutedEventArgs e)
    {
        if (_result is not null && File.Exists(_result.StartFile)) Process.Start(new ProcessStartInfo(_result.StartFile) { UseShellExecute = true });
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var folder = _result is not null ? Path.GetDirectoryName(_result.StartFile)! : FolderBox.Text.Trim();
        if (Directory.Exists(folder)) Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        _running?.Cancel();
        base.OnClosing(e);
    }
}
