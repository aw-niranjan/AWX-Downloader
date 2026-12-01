using System.Diagnostics;

namespace AWXDownloader.Core;

public enum ScanStatus { NotScanned, Scanning, Clean, ThreatReported, Failed }

/// <summary>
/// Checks a finished download with a virus scanner: Windows Defender by default, or a program the
/// user names. The file is only checked and reported on; removing a threat is left to the scanner
/// itself and to the user.
/// </summary>
public static class VirusScanner
{
    /// <summary>Stands for the downloaded file's full path in a custom scanner's arguments.</summary>
    public const string FilePlaceholder = "{file}";
    public const string DefaultCustomArguments = "\"{file}\"";

    public static TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Windows Defender's command-line scanner, preferring the newest installed platform version.</summary>
    public static string? LocateDefender()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var candidates = new List<string>();
        var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows Defender", "Platform");
        try
        {
            if (Directory.Exists(platform))
                candidates.AddRange(Directory.GetDirectories(platform).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase).Select(d => Path.Combine(d, "MpCmdRun.exe")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>The scanner that would be used with these settings, or null when there is none.</summary>
    public static string? Locate(Settings settings) =>
        string.IsNullOrWhiteSpace(settings.ScannerPath) ? LocateDefender() : File.Exists(settings.ScannerPath) ? settings.ScannerPath : null;

    public static async Task<(ScanStatus Status, string? Note)> ScanAsync(string file, Settings settings, CancellationToken ct)
    {
        var custom = !string.IsNullOrWhiteSpace(settings.ScannerPath);
        var scanner = Locate(settings);
        if (scanner is null)
            return (ScanStatus.Failed, custom ? "The virus scanner set in Settings was not found." : "Windows Defender's scanner was not found on this PC.");
        if (!File.Exists(file))
            return (ScanStatus.Failed, "The file was no longer there to be checked. Your antivirus may already have removed it.");

        var start = new ProcessStartInfo(scanner) { UseShellExecute = false, CreateNoWindow = true };
        if (custom)
        {
            var template = string.IsNullOrWhiteSpace(settings.ScannerArguments) ? DefaultCustomArguments : settings.ScannerArguments;
            start.Arguments = template.Replace(FilePlaceholder, file, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            // Type 3 is "this one file"; DisableRemediation means report only, do not quarantine.
            foreach (var argument in new[] { "-Scan", "-ScanType", "3", "-File", file, "-DisableRemediation" }) start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is null) return (ScanStatus.Failed, "The virus scanner could not be started.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                ct.ThrowIfCancellationRequested();
                return (ScanStatus.Failed, "The virus scan took too long and was stopped.");
            }

            // Defender: 0 means nothing found, 2 means a threat was found. For other scanners the
            // usual convention is the same: 0 for clean, anything else for "look at this".
            if (process.ExitCode == 0) return (ScanStatus.Clean, null);
            if (custom || process.ExitCode == 2)
                return (ScanStatus.ThreatReported, custom
                    ? $"The virus scanner flagged this file (code {process.ExitCode}). Do not open it until you have checked."
                    : "Windows Defender reported a threat in this file. Do not open it.");
            return (ScanStatus.Failed, $"The virus scan did not finish (code {process.ExitCode}).");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (ScanStatus.Failed, "The virus scanner could not be started: " + ex.Message);
        }
    }
}
