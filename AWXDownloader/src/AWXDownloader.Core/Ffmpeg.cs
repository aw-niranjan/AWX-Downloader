using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AWXDownloader.Core;

public enum ConversionPreset { Mp4Video, Mp4Repackage, Mp3Audio, M4aAudio }

/// <summary>Finds and runs ffmpeg, the external tool used to join, repackage and convert media.</summary>
public static partial class Ffmpeg
{
    public const string MissingMessage =
        "This needs ffmpeg, which was not found. Install it (for example: winget install Gyan.FFmpeg) or set its location in Settings.";

    [GeneratedRegex(@"Duration:\s*(\d+):(\d\d):(\d\d(?:\.\d+)?)")]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"time=(\d+):(\d\d):(\d\d(?:\.\d+)?)")]
    private static partial Regex TimePattern();

    /// <summary>The path set in Settings, else ffmpeg beside the app, else the first one on the PATH.</summary>
    public static string? Locate(Settings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.FfmpegPath))
            return File.Exists(settings.FfmpegPath) ? settings.FfmpegPath : null;

        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var beside = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(beside)) return beside;

        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(folder.Trim().Trim('"'), name);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { /* a malformed PATH entry */ }
        }
        return null;
    }

    public static string DescribePreset(ConversionPreset preset) => preset switch
    {
        ConversionPreset.Mp4Video => "MP4 video (H.264 and AAC, plays almost everywhere)",
        ConversionPreset.Mp4Repackage => "MP4 without re-encoding (fast, same quality)",
        ConversionPreset.Mp3Audio => "MP3 audio only",
        _ => "M4A audio only (AAC)",
    };

    private static (string Extension, string[] Arguments) PresetArguments(ConversionPreset preset) => preset switch
    {
        ConversionPreset.Mp4Video => (".mp4", new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "22", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart" }),
        ConversionPreset.Mp4Repackage => (".mp4", new[] { "-c", "copy", "-movflags", "+faststart" }),
        ConversionPreset.Mp3Audio => (".mp3", new[] { "-vn", "-c:a", "libmp3lame", "-q:a", "2" }),
        _ => (".m4a", new[] { "-vn", "-c:a", "aac", "-b:a", "192k" }),
    };

    /// <summary>Converts a finished file. The original is kept; the new file is written beside it and its path returned.</summary>
    public static async Task<string> ConvertAsync(string ffmpeg, string input, ConversionPreset preset, IProgress<double>? progress, CancellationToken ct)
    {
        if (!File.Exists(input)) throw new DownloadFailedException("The file to convert has been moved or deleted.");
        var (extension, arguments) = PresetArguments(preset);
        var output = FileNaming.UniquePath(Path.ChangeExtension(input, extension));
        var working = output + ".converting" + extension; // ffmpeg picks the format from the extension

        try
        {
            await RunAsync(ffmpeg, new[] { "-i", input }.Concat(arguments).Append(working), progress, ct).ConfigureAwait(false);
            File.Move(working, output);
            return output;
        }
        finally
        {
            try { File.Delete(working); } catch (IOException) { }
        }
    }

    /// <summary>Joins a video track and an audio track into one file without re-encoding.</summary>
    public static Task MuxAsync(string ffmpeg, string video, string audio, string output, CancellationToken ct) =>
        RunAsync(ffmpeg, new[] { "-i", video, "-i", audio, "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", "-movflags", "+faststart", output }, null, ct);

    /// <summary>Repackages a stream file (MPEG-TS and similar) into another container without re-encoding.</summary>
    public static Task RepackageAsync(string ffmpeg, string input, string output, CancellationToken ct) =>
        RunAsync(ffmpeg, new[] { "-i", input, "-c", "copy", "-movflags", "+faststart", output }, null, ct);

    /// <summary>Runs ffmpeg to completion. Progress is reported from 0 to 1 when the input's length is known.</summary>
    public static async Task RunAsync(string ffmpeg, IEnumerable<string> arguments, IProgress<double>? progress, CancellationToken ct)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        // Arguments are passed as a list, never as one string, so file names cannot be misread as options.
        foreach (var argument in new[] { "-hide_banner", "-nostdin", "-y" }.Concat(arguments)) start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new DownloadFailedException("ffmpeg could not be started.");
        process.StandardInput.Close();
        await using var kill = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already finished */ }
        });

        var tail = new Queue<string>();
        double? totalSeconds = null;
        while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0) continue;
            if (totalSeconds is null && DurationPattern().Match(line) is { Success: true } duration) totalSeconds = Seconds(duration);
            if (TimePattern().Match(line) is { Success: true } time)
            {
                if (totalSeconds is > 0) progress?.Report(Math.Clamp(Seconds(time) / totalSeconds.Value, 0, 1));
                continue; // progress lines are not error text
            }
            tail.Enqueue(line);
            if (tail.Count > 6) tail.Dequeue();
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new DownloadFailedException("ffmpeg could not finish: " + (tail.LastOrDefault() ?? $"exit code {process.ExitCode}"));
        progress?.Report(1);
    }

    private static double Seconds(Match match) =>
        int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 3600 +
        int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 60 +
        double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
}
