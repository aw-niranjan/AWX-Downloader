using System.Windows;
using System.Windows.Media;
using AWXDownloader.Core;
using Microsoft.Win32;

namespace AWXDownloader.App;

/// <summary>
/// Light and dark appearance. The standard controls follow WPF's own theme switch (and take their
/// highlight colour from the Windows accent colour); the app's own colours are named brushes in the
/// application resources, replaced here when the theme changes.
/// </summary>
public static class Theme
{
    private static readonly Dictionary<string, (string Light, string Dark)> Palette = new()
    {
        ["Accent"] = ("#0F766E", "#2DD4BF"),      // progress bars, markers, selected tab
        ["AccentFill"] = ("#0F766E", "#0F766E"),  // filled buttons: white text sits on this in both themes
        ["AccentDark"] = ("#115E59", "#0D9488"),
        ["AccentSoft"] = ("#D9EEEB", "#173F3B"),  // selected row or sidebar entry
        ["Surface"] = ("#FFFFFF", "#1F242B"),
        ["Canvas"] = ("#F4F5F7", "#171B21"),
        ["Line"] = ("#E2E5EA", "#323943"),
        ["Ink"] = ("#1B1F24", "#ECEFF3"),
        ["Muted"] = ("#5B6472", "#A3ACBA"),
        ["Danger"] = ("#B42318", "#FF8A7A"),
        ["Hover"] = ("#E7EAEE", "#2B323B"),
        ["Pressed"] = ("#D8DCE2", "#36404B"),
        ["Border"] = ("#C9CED6", "#46505C"),
        ["Track"] = ("#E3E6EB", "#36404B"),
        ["RowHover"] = ("#F7F9FA", "#252B33"),
        ["Marker"] = ("#F59E0B", "#FBBF24"),
    };

    private static AppTheme _choice = AppTheme.System;
    private static bool _watching;

    public static bool IsDark { get; private set; }

    /// <summary>Whether Windows itself is set to dark apps.</summary>
    public static bool WindowsPrefersDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
    }

    public static void Apply(AppTheme choice)
    {
        _choice = choice;
        IsDark = choice == AppTheme.Dark || (choice == AppTheme.System && WindowsPrefersDark());

        var resources = Application.Current.Resources;
        foreach (var (name, colours) in Palette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(IsDark ? colours.Dark : colours.Light));
            brush.Freeze();
            resources[name] = brush;
        }

#pragma warning disable WPF0001 // WPF's theme switch is marked as still evolving; it is what gives the standard controls a dark look
        Application.Current.ThemeMode = IsDark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001

        if (!_watching)
        {
            // Follow Windows when the user changes its light/dark setting while the app is open.
            _watching = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General && _choice == AppTheme.System && WindowsPrefersDark() != IsDark)
                    Application.Current.Dispatcher.BeginInvoke(() => Apply(AppTheme.System));
            };
        }
    }

    public static Brush Brush(string name) => (Brush)Application.Current.Resources[name];
}
