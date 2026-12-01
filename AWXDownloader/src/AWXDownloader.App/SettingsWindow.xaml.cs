using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AWXDownloader.Core;
using Microsoft.Win32;

namespace AWXDownloader.App;

public partial class SettingsWindow : Window
{
    private readonly Settings _current;
    private readonly List<SiteLogin> _logins;

    public Settings? Result { get; private set; }

    public SettingsWindow(Settings current)
    {
        InitializeComponent();
        _current = current;

        FolderBox.Text = current.DefaultDirectory;
        ConnectionsBox.Text = current.ConnectionsPerDownload.ToString(CultureInfo.CurrentCulture);
        ConcurrentBox.Text = current.MaxConcurrentDownloads.ToString(CultureInfo.CurrentCulture);
        LimitBox.Text = current.SpeedLimitKBps.ToString(CultureInfo.CurrentCulture);
        ConfirmBox.IsChecked = current.ConfirmBrowserDownloads;
        SortBox.IsChecked = current.SortIntoCategoryFolders;
        ClipboardBox.IsChecked = current.MonitorClipboard;
        NotifyBox.IsChecked = current.NotifyWhenDownloadFinishes;
        TrayBox.IsChecked = current.KeepRunningInTray;
        StartupBox.IsChecked = StartWithWindows.IsEnabled;
        FinishBox.SelectedIndex = (int)current.WhenQueueFinishes;

        FfmpegBox.Text = current.FfmpegPath;
        Mp4Box.IsChecked = current.SaveStreamsAsMp4;
        UpdateFfmpegStatus();

        var proxy = current.Proxy;
        (proxy.Mode switch { ProxyMode.None => ProxyNone, ProxyMode.Custom => ProxyCustom, _ => ProxySystem }).IsChecked = true;
        ProxyKindBox.SelectedIndex = (int)proxy.Kind;
        ProxyHostBox.Text = proxy.Host;
        ProxyPortBox.Text = proxy.Port.ToString(CultureInfo.InvariantCulture);
        ProxyUserBox.Text = proxy.UserName;
        if (proxy.PasswordProtected.Length > 0) ProxyHint.Text = "A proxy password is saved. Leave the password box empty to keep it.";
        ProxyPanel.IsEnabled = proxy.Mode == ProxyMode.Custom;

        _logins = current.Logins.Select(l => new SiteLogin { Host = l.Host, UserName = l.UserName, PasswordProtected = l.PasswordProtected }).ToList();
        RefreshLogins();

        var schedule = current.Schedule;
        ScheduleBox.IsChecked = schedule.Enabled;
        StartBox.Text = schedule.Start.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        StopCheck.IsChecked = schedule.UseStop;
        StopBox.Text = schedule.Stop.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        foreach (var box in DaysPanel.Children.OfType<CheckBox>())
            box.IsChecked = schedule.Days.Contains(Enum.Parse<DayOfWeek>((string)box.Tag));

        SchedulePanel.IsEnabled = schedule.Enabled;
    }

    // ---- ffmpeg ----

    private void OnBrowseFfmpeg(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Find ffmpeg.exe", Filter = "ffmpeg|ffmpeg.exe|Programs|*.exe" };
        if (dialog.ShowDialog(this) == true) FfmpegBox.Text = dialog.FileName;
    }

    private void OnFfmpegChanged(object sender, TextChangedEventArgs e)
    {
        if (FfmpegStatus is not null) UpdateFfmpegStatus();
    }

    private void UpdateFfmpegStatus()
    {
        var found = Ffmpeg.Locate(new Settings { FfmpegPath = FfmpegBox.Text.Trim() });
        FfmpegStatus.Text = found is not null
            ? $"Found: {found}"
            : FfmpegBox.Text.Trim().Length > 0
                ? "There is no file at that location."
                : "Not found. Without it, DASH streams cannot be downloaded and files cannot be converted. Install it with: winget install Gyan.FFmpeg";
    }

    // ---- proxy and logins ----

    private void OnProxyModeChanged(object sender, RoutedEventArgs e)
    {
        if (ProxyPanel is not null) ProxyPanel.IsEnabled = ProxyCustom.IsChecked == true;
    }

    private void RefreshLogins()
    {
        LoginList.ItemsSource = _logins.OrderBy(l => l.Host).Select(l => $"{l.Host}  —  {l.UserName}").ToList();
        OnLoginSelected(this, null!);
    }

    private SiteLogin? SelectedLogin =>
        LoginList.SelectedIndex >= 0 ? _logins.OrderBy(l => l.Host).ElementAt(LoginList.SelectedIndex) : null;

    private void OnLoginSelected(object sender, SelectionChangedEventArgs e) =>
        EditLoginButton.IsEnabled = RemoveLoginButton.IsEnabled = LoginList.SelectedIndex >= 0;

    private void OnAddLogin(object sender, RoutedEventArgs e) => EditLogin(null);

    private void OnEditLogin(object sender, RoutedEventArgs e)
    {
        if (SelectedLogin is { } login) EditLogin(login);
    }

    private void EditLogin(SiteLogin? existing)
    {
        var dialog = new LoginWindow(existing) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Result is null) return;
        if (existing is not null) _logins.Remove(existing);
        _logins.RemoveAll(l => l.Host == dialog.Result.Host); // one login per site
        _logins.Add(dialog.Result);
        RefreshLogins();
    }

    private void OnRemoveLogin(object sender, RoutedEventArgs e)
    {
        if (SelectedLogin is not { } login) return;
        _logins.Remove(login);
        RefreshLogins();
    }

    private void OnScheduleToggled(object sender, RoutedEventArgs e)
    {
        if (SchedulePanel is not null) SchedulePanel.IsEnabled = ScheduleBox.IsChecked == true;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the default download folder" };
        if (Directory.Exists(FolderBox.Text)) dialog.InitialDirectory = FolderBox.Text;
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var folder = FolderBox.Text.Trim();
        if (folder.Length == 0 || !Path.IsPathFullyQualified(folder))
        {
            ShowError("Choose a default download folder.");
            return;
        }
        if (!TryNumber(ConnectionsBox, 1, 32, out var connections))
        {
            ShowError("Connections per file must be a whole number from 1 to 32.");
            return;
        }
        if (!TryNumber(ConcurrentBox, 1, 16, out var concurrent))
        {
            ShowError("Downloads at once must be a whole number from 1 to 16.");
            return;
        }
        if (!TryNumber(LimitBox, 0, 10_000_000, out var limit))
        {
            ShowError("Speed limit must be a whole number of KB/s, or 0 for no limit.");
            return;
        }

        var ffmpegPath = FfmpegBox.Text.Trim();
        if (ffmpegPath.Length > 0 && !File.Exists(ffmpegPath))
        {
            ShowError("There is no file at the ffmpeg location. Clear the box to find ffmpeg automatically.");
            return;
        }

        var proxy = new ProxySettings
        {
            Mode = ProxyCustom.IsChecked == true ? ProxyMode.Custom : ProxyNone.IsChecked == true ? ProxyMode.None : ProxyMode.System,
            Kind = (ProxyKind)Math.Max(0, ProxyKindBox.SelectedIndex),
            Host = ProxyHostBox.Text.Trim(),
            UserName = ProxyUserBox.Text.Trim(),
            // An empty box keeps the saved password; typing a new one replaces it.
            PasswordProtected = ProxyPasswordBox.Password.Length > 0 ? Secret.Protect(ProxyPasswordBox.Password) : _current.Proxy.PasswordProtected,
            Port = _current.Proxy.Port,
        };
        if (proxy.Mode == ProxyMode.Custom)
        {
            if (!TryNumber(ProxyPortBox, 1, 65535, out var port))
            {
                ShowError("The proxy port must be a number from 1 to 65535.", tab: 1);
                return;
            }
            proxy.Port = port;
            if (proxy.Address is null)
            {
                ShowError("Enter the proxy's address, for example proxy.example.com.", tab: 1);
                return;
            }
        }
        if (proxy.UserName.Length == 0) proxy.PasswordProtected = "";

        var scheduleOn = ScheduleBox.IsChecked == true;
        var start = _current.Schedule.Start;
        var stop = _current.Schedule.Stop;
        var useStop = StopCheck.IsChecked == true;
        var days = DaysPanel.Children.OfType<CheckBox>()
            .Where(b => b.IsChecked == true).Select(b => Enum.Parse<DayOfWeek>((string)b.Tag)).ToList();

        if (scheduleOn)
        {
            if (!TryTime(StartBox.Text, out start))
            {
                ShowError("Enter the start time as hours and minutes on the 24-hour clock, for example 01:30.", tab: 3);
                return;
            }
            if (useStop && !TryTime(StopBox.Text, out stop))
            {
                ShowError("Enter the stop time as hours and minutes on the 24-hour clock, for example 07:00.", tab: 3);
                return;
            }
            if (useStop && stop == start)
            {
                ShowError("The stop time must be different from the start time.", tab: 3);
                return;
            }
            if (days.Count == 0)
            {
                ShowError("Choose at least one day for the schedule.", tab: 3);
                return;
            }
        }

        Result = new Settings
        {
            DefaultDirectory = folder,
            ConnectionsPerDownload = connections,
            MaxConcurrentDownloads = concurrent,
            SpeedLimitKBps = limit,
            MaxRetries = _current.MaxRetries,
            ConfirmBrowserDownloads = ConfirmBox.IsChecked == true,
            SortIntoCategoryFolders = SortBox.IsChecked == true,
            Categories = _current.Categories,
            MonitorClipboard = ClipboardBox.IsChecked == true,
            NotifyWhenDownloadFinishes = NotifyBox.IsChecked == true,
            KeepRunningInTray = TrayBox.IsChecked == true,
            WhenQueueFinishes = (QueueFinishedAction)Math.Max(0, FinishBox.SelectedIndex),
            FfmpegPath = ffmpegPath,
            SaveStreamsAsMp4 = Mp4Box.IsChecked == true,
            Proxy = proxy,
            Logins = _logins,
            Schedule = new Schedule { Enabled = scheduleOn, Start = start, UseStop = useStop, Stop = stop, Days = days },
        };
        try
        {
            StartWithWindows.Set(StartupBox.IsChecked == true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            ShowError("Windows did not allow the start-up setting to be changed: " + ex.Message, tab: 2);
            return;
        }
        DialogResult = true;
    }

    private static bool TryNumber(TextBox box, int min, int max, out int value) =>
        int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out value) && value >= min && value <= max;

    private static bool TryTime(string text, out TimeSpan time) =>
        TimeSpan.TryParseExact(text.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out time) &&
        time < TimeSpan.FromDays(1);

    private void ShowError(string message, int tab = 0)
    {
        Tabs.SelectedIndex = tab;
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
