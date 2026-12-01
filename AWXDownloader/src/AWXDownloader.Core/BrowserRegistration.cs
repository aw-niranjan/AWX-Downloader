using System.Text.Json;
using Microsoft.Win32;

namespace AWXDownloader.Core;

public sealed record BrowserStatus(string Browser, bool Registered, bool PointsHere);

/// <summary>
/// Tells Chrome and Edge where the helper program is, so the browser extension can reach the app.
/// Everything is written for the current Windows user only: one small file beside the helper and
/// one registry value per browser.
/// </summary>
public static class BrowserRegistration
{
    public const string HostName = "com.analyticaworks.awxdownloader";
    public const string HelperFileName = "AWXDownloader.NativeHost.exe";

    /// <summary>The extension's fixed ID, derived from the public key in its manifest.</summary>
    public const string ChromeExtensionId = "bdmioebfhemimmbkccloihnpcainfmei";

    private static readonly (string Browser, string Key)[] Browsers =
    {
        ("Chrome", @"Software\Google\Chrome\NativeMessagingHosts\" + HostName),
        ("Edge", @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName),
    };

    public static string ManifestPath(string appDirectory) => Path.Combine(appDirectory, HostName + ".json");

    public static string ManifestJson(string helperPath) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["name"] = HostName,
        ["description"] = "AWX Downloader browser helper",
        ["path"] = helperPath,
        ["type"] = "stdio",
        ["allowed_origins"] = new[] { $"chrome-extension://{ChromeExtensionId}/" },
    }, new JsonSerializerOptions { WriteIndented = true });

    /// <param name="appDirectory">The folder holding the helper program.</param>
    /// <param name="registryPrefix">Only for tests: a key under which everything is written instead of the real locations.</param>
    public static void Register(string appDirectory, string registryPrefix = "")
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Browser integration needs Windows.");
        var helper = Path.Combine(appDirectory, HelperFileName);
        if (!File.Exists(helper)) throw new FileNotFoundException("The browser helper program is missing from the app's folder.", helper);

        var manifest = ManifestPath(appDirectory);
        File.WriteAllText(manifest, ManifestJson(helper)); // no byte-order mark: browsers reject a manifest that starts with one
        foreach (var (_, key) in Browsers)
        {
            using var entry = Registry.CurrentUser.CreateSubKey(registryPrefix + key);
            entry.SetValue("", manifest);
        }
    }

    /// <summary>Removes the registration, but only where it points at this folder: another installed copy keeps its own.</summary>
    public static void Unregister(string appDirectory, string registryPrefix = "")
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Browser integration needs Windows.");
        var manifest = ManifestPath(appDirectory);
        foreach (var (_, key) in Browsers)
        {
            if (!PointsAt(registryPrefix + key, manifest)) continue;
            Registry.CurrentUser.DeleteSubKey(registryPrefix + key, throwOnMissingSubKey: false);
        }
        try { File.Delete(manifest); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static IReadOnlyList<BrowserStatus> Status(string appDirectory, string registryPrefix = "")
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<BrowserStatus>();
        var manifest = ManifestPath(appDirectory);
        var result = new List<BrowserStatus>();
        foreach (var (browser, key) in Browsers)
        {
            using var entry = Registry.CurrentUser.OpenSubKey(registryPrefix + key);
            var value = entry?.GetValue("") as string;
            result.Add(new BrowserStatus(browser, value is not null && File.Exists(value), PathsEqual(value, manifest) && File.Exists(manifest)));
        }
        return result;
    }

    private static bool PointsAt(string key, string manifest)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var entry = Registry.CurrentUser.OpenSubKey(key);
        return PathsEqual(entry?.GetValue("") as string, manifest);
    }

    private static bool PathsEqual(string? a, string b) =>
        a is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
