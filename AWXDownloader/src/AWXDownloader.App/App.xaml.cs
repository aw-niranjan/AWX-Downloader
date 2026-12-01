using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using AWXDownloader.Core;
using Forms = System.Windows.Forms;

namespace AWXDownloader.App;

public partial class App : Application
{
    private const string Name = "AWX Downloader";

    private Mutex? _singleInstance;
    private DownloadManager? _manager;
    private IpcServer? _ipc;
    private MainWindow? _window;
    private Forms.NotifyIcon? _tray;
    private DispatcherTimer? _trayTimer;
    private bool _trayHintShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        // "AWXDownloader.exe <address>" adds a download; "--tray" starts without a window;
        // "--exit" asks a running copy to quit (used before replacing the program files).
        var url = e.Args.FirstOrDefault(IsWebAddress);
        var exitRequested = e.Args.Contains("--exit", StringComparer.OrdinalIgnoreCase);
        var startInTray = e.Args.Contains(StartWithWindows.TrayArgument, StringComparer.OrdinalIgnoreCase);

        _singleInstance = new Mutex(initiallyOwned: true, "AWXDownloader.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            // Another copy is already running: pass the request on and leave.
            _singleInstance.Dispose();
            _singleInstance = null;
            var request = exitRequested ? new IpcRequest { Type = "exit" }
                : url is null ? new IpcRequest { Type = "show" }
                : new IpcRequest { Type = "add", Url = url };
            try { Ipc.SendAsync(request, TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is TimeoutException or IOException) { }
            Shutdown();
            return;
        }

        if (exitRequested)
        {
            Shutdown(); // nothing was running, so there is nothing to stop
            return;
        }

        _manager = new DownloadManager(DownloadManager.DefaultDataDirectory);
        _manager.ItemCompleted += OnItemCompleted;
        _manager.QueueFinished += OnQueueFinished;

        _window = new MainWindow(_manager);
        MainWindow = _window;
        _window.HiddenToTray += OnHiddenToTray;
        _window.Closed += (_, _) => Shutdown();
        CreateTrayIcon();
        if (!startInTray) _window.Show();

        _ipc = new IpcServer(HandleRequest);
        _ipc.Start();

        if (url is not null) _window.HandleBrowserRequest(new IpcRequest { Type = "add", Url = url });
    }

    private static bool IsWebAddress(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    // Runs on a pipe thread. Answer quickly; anything that touches the UI is posted to it.
    private IpcResponse HandleRequest(IpcRequest request)
    {
        switch (request.Type)
        {
            case "ping":
                return new IpcResponse(true);

            case "show":
                Dispatcher.BeginInvoke(() => _window?.BringToFront());
                return new IpcResponse(true);

            case "add":
                if (request.Url is null || !IsWebAddress(request.Url))
                    return new IpcResponse(false, "Only http and https addresses can be downloaded.");
                Dispatcher.BeginInvoke(() => _window?.HandleBrowserRequest(request));
                return new IpcResponse(true);

            case "exit":
                Dispatcher.BeginInvoke(ExitApp);
                return new IpcResponse(true);

            default:
                return new IpcResponse(false, $"Unknown request '{request.Type}'.");
        }
    }

    // ---- notification area ---------------------------------------------------------------

    private void CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        var open = menu.Items.Add($"Open {Name}", null, (_, _) => _window?.BringToFront());
        open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
        menu.Items.Add("Add download…", null, (_, _) =>
        {
            _window?.BringToFront();
            _window?.ShowAddDialog(new AddRequest(""));
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        var startQueue = menu.Items.Add("Start queue", null, (_, _) => _manager?.StartQueue());
        var stopQueue = menu.Items.Add("Stop queue", null, (_, _) => _manager?.StopQueue());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        menu.Opening += (_, _) =>
        {
            startQueue.Enabled = _manager is { QueueRunning: false } && _manager.Items.Any(i => i.State == DownloadState.Queued);
            stopQueue.Enabled = _manager is { QueueRunning: true };
        };

        _tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = Name,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => _window?.BringToFront();
        _tray.BalloonTipClicked += (_, _) => _window?.BringToFront();

        _trayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _trayTimer.Tick += (_, _) => UpdateTrayText();
        _trayTimer.Start();
    }

    private void UpdateTrayText()
    {
        if (_tray is null || _manager is null) return;
        var items = _manager.Items;
        var active = items.Where(i => i.State == DownloadState.Downloading).ToList();
        var text = active.Count == 0
            ? Name
            : $"{Name}\n{active.Count} downloading · {Format.Bytes((long)active.Sum(i => i.SpeedBytesPerSecond))}/s";
        _tray.Text = text.Length > 63 ? text[..63] : text; // Windows limits tray tooltips to 63 characters
    }

    private void OnHiddenToTray()
    {
        if (_trayHintShown || _tray is null) return;
        _trayHintShown = true;
        _tray.ShowBalloonTip(5000, $"{Name} is still running",
            "Downloads carry on in the background. Right-click this icon and choose Exit to quit.", Forms.ToolTipIcon.None);
    }

    private void OnItemCompleted(DownloadItem item) => Dispatcher.BeginInvoke(() =>
    {
        if (_manager is { Settings.NotifyWhenDownloadFinishes: true } && _tray is not null)
            _tray.ShowBalloonTip(4000, "Download finished", item.FileName, Forms.ToolTipIcon.None);
    });

    // ---- when the queue finishes ---------------------------------------------------------

    private void OnQueueFinished() => Dispatcher.BeginInvoke(() =>
    {
        if (_manager is null) return;
        var action = _manager.Settings.WhenQueueFinishes;
        if (action == QueueFinishedAction.Nothing)
        {
            if (_manager.Settings.NotifyWhenDownloadFinishes)
                _tray?.ShowBalloonTip(4000, "Queue finished", "All queued downloads are done.", Forms.ToolTipIcon.None);
            return;
        }

        var (description, nowLabel) = action switch
        {
            QueueFinishedAction.CloseApp => ("close", "Close now"),
            QueueFinishedAction.Sleep => ("put this PC to sleep", "Sleep now"),
            _ => ("shut down this PC", "Shut down now"),
        };
        // Always give the user a chance to stop it: they may be at the PC doing something else.
        if (new CountdownWindow(description, nowLabel).ShowDialog() != true) return;

        _manager.Save();
        switch (action)
        {
            case QueueFinishedAction.CloseApp:
                ExitApp();
                break;
            case QueueFinishedAction.Sleep:
                Forms.Application.SetSuspendState(Forms.PowerState.Suspend, force: false, disableWakeEvent: false);
                break;
            case QueueFinishedAction.ShutDown:
                // No /f: programs with unsaved work can still hold the shutdown and ask their user.
                Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });
                ExitApp();
                break;
        }
    });

    // ---- leaving -------------------------------------------------------------------------

    public void ExitApp()
    {
        if (_window is null)
        {
            Shutdown();
            return;
        }
        _window.AllowClose = true;
        _window.Close(); // its Closed handler shuts the app down
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, Name, MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayTimer?.Stop();
        if (_tray is not null)
        {
            _tray.Visible = false; // otherwise a dead icon lingers until the mouse passes over it
            _tray.Dispose();
        }
        _ipc?.Dispose();
        _manager?.Dispose(); // pauses running downloads and saves where each one got to
        if (_singleInstance is not null)
        {
            _singleInstance.ReleaseMutex();
            _singleInstance.Dispose();
        }
        base.OnExit(e);
    }
}
