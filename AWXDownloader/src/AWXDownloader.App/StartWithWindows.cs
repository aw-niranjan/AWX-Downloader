using Microsoft.Win32;

namespace AWXDownloader.App;

/// <summary>The per-user "run at sign-in" entry. Nothing is written unless the user ticks the box.</summary>
public static class StartWithWindows
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AWX Downloader";

    /// <summary>Argument that makes the app start in the notification area with no window.</summary>
    public const string TrayArgument = "--tray";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        if (enabled == IsEnabled && !enabled) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" {TrayArgument}");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
