using System.Diagnostics;
using System.Windows;
using AWXDownloader.Core;

namespace AWXDownloader.App;

public partial class BrowserSetupWindow : Window
{
    private static string AppDirectory => AppContext.BaseDirectory;

    public BrowserSetupWindow()
    {
        InitializeComponent();
        L.Apply(this);
        var folder = FindExtensionFolder();
        FolderBox.Text = folder ?? "";
        FolderHint.Text = folder is null ? L.T("The extension folder was not found beside the app. Reinstall AWX Downloader to restore it.") : "";
        Refresh();
    }

    /// <summary>The extension ships in an "extension" folder beside the app; in a source checkout it is a few levels up.</summary>
    public static string? FindExtensionFolder()
    {
        for (var folder = AppDirectory.TrimEnd(Path.DirectorySeparatorChar); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            var candidate = Path.Combine(folder, "extension");
            if (File.Exists(Path.Combine(candidate, "manifest.json"))) return candidate;
        }
        return null;
    }

    private void Refresh()
    {
        var status = BrowserRegistration.Status(AppDirectory);
        var here = status.Where(s => s.PointsHere).Select(s => s.Browser).ToList();
        var elsewhere = status.Where(s => s.Registered && !s.PointsHere).Select(s => s.Browser).ToList();

        var and = " " + L.T("and") + " ";
        StatusText.Text = here.Count == status.Count ? L.F("Connected: {0} can reach this app.", string.Join(and, here))
            : elsewhere.Count > 0 ? L.F("Connected to a different copy of AWX Downloader: {0}. Choose Connect to use this copy instead.", string.Join(and, elsewhere))
            : here.Count > 0 ? L.F("Connected for {0} only. Choose Connect to cover both browsers.", string.Join(and, here))
            : L.T("Not connected yet.");
        ConnectButton.Content = here.Count == status.Count ? L.T("Connect again") : L.T("Connect");
        DisconnectButton.IsEnabled = here.Count > 0;
    }

    private void OnConnect(object sender, RoutedEventArgs e) => Run(() => BrowserRegistration.Register(AppDirectory));

    private void OnDisconnect(object sender, RoutedEventArgs e) => Run(() => BrowserRegistration.Unregister(AppDirectory));

    private void Run(Action action)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ErrorText.Text = L.F("That could not be done: {0}", ex.Message);
            ErrorText.Visibility = Visibility.Visible;
        }
        Refresh();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(FolderBox.Text)) Process.Start(new ProcessStartInfo(FolderBox.Text) { UseShellExecute = true });
    }

    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(FolderBox.Text); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }
}
