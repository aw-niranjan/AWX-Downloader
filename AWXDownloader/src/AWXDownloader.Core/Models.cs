using System.Text.Json.Serialization;

namespace AWXDownloader.Core;

public enum DownloadState { Queued, Starting, Downloading, Paused, Completed, Failed }

/// <summary>Hls and Dash are both video streams; the downloader reads the manifest to tell which it really is.</summary>
public enum DownloadKind { File, Hls, Dash }

/// <summary>A contiguous byte range of the target file, fetched by one connection.</summary>
public sealed class Segment
{
    public long Start { get; set; }

    /// <summary>Last byte of the range, inclusive. Shrinks when another worker takes over the tail.</summary>
    public long End { get; set; }

    /// <summary>Next byte to fetch. Everything in [Start, Position) is already written to disk.</summary>
    public long Position { get; set; }

    /// <summary>True while a worker owns this segment in the current run. Never persisted.</summary>
    [JsonIgnore] public bool Claimed { get; set; }

    [JsonIgnore] public long Remaining => End - Position + 1;

    public Segment Clone() => new() { Start = Start, End = End, Position = Position, Claimed = Claimed };
}

public sealed class DownloadItem
{
    private long _downloaded;

    /// <summary>Guards <see cref="Segments"/>. Lock order: Sync first, then an individual segment.</summary>
    [JsonIgnore] public object Sync { get; } = new();

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Url { get; set; } = "";
    public DownloadKind Kind { get; set; }
    public string Directory { get; set; } = "";
    public string FileName { get; set; } = "";

    /// <summary>True when the user chose the name, so the server's suggestion must not replace it.</summary>
    public bool FileNameFixed { get; set; }

    /// <summary>True when the user chose the folder, so sorting by file type must not move it.</summary>
    public bool DirectoryFixed { get; set; }

    public string Category { get; set; } = Core.Category.General;

    /// <summary>For streams: the tallest picture wanted. Null uses the setting; 0 means the best available.</summary>
    public int? MaxStreamHeight { get; set; }

    /// <summary>For streams: the version actually chosen, for example "720p".</summary>
    public string? QualityLabel { get; set; }

    public ScanStatus ScanStatus { get; set; }
    public string? ScanNote { get; set; }

    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DownloadState State { get; set; } = DownloadState.Queued;

    /// <summary>Started on request, so it runs as soon as a slot frees even when the queue is stopped.</summary>
    public bool AutoStart { get; set; }

    public long? TotalBytes { get; set; }

    public long DownloadedBytes
    {
        get => Interlocked.Read(ref _downloaded);
        set => Interlocked.Exchange(ref _downloaded, value);
    }

    public bool Resumable { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public List<Segment> Segments { get; set; } = new();

    public int PartsDone { get; set; }
    public int PartsTotal { get; set; }

    public string? Error { get; set; }
    public string? Note { get; set; }
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }

    [JsonIgnore] public double SpeedBytesPerSecond { get; set; }
    [JsonIgnore] public int ActiveConnections;

    [JsonIgnore]
    public double? Progress
    {
        get
        {
            if (State == DownloadState.Completed) return 1;
            if (Kind != DownloadKind.File) return PartsTotal > 0 ? (double)PartsDone / PartsTotal : null;
            return TotalBytes is > 0 ? Math.Min(1, (double)DownloadedBytes / TotalBytes.Value) : null;
        }
    }

    [JsonIgnore] public string FinalPath => Path.Combine(Directory, FileName);

    /// <summary>Working file. The id suffix keeps two downloads of the same name apart.</summary>
    [JsonIgnore] public string PartPath => Path.Combine(Directory, $"{FileName}.{Id.ToString("N")[..8]}.awxpart");

    [JsonIgnore] public string PartsDirectory => Path.Combine(Directory, $"{FileName}.{Id.ToString("N")[..8]}.awxparts");

    public void AddDownloaded(long bytes) => Interlocked.Add(ref _downloaded, bytes);

    /// <summary>A consistent copy for persistence: every segment position is one that was really written.</summary>
    public DownloadItem Snapshot()
    {
        var copy = (DownloadItem)MemberwiseClone();
        copy.Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase);
        lock (Sync)
        {
            copy.Segments = new List<Segment>(Segments.Count);
            foreach (var s in Segments)
                lock (s) copy.Segments.Add(s.Clone());
        }
        return copy;
    }
}

public sealed class Schedule
{
    public bool Enabled { get; set; }
    public TimeSpan Start { get; set; } = new(1, 0, 0);
    public bool UseStop { get; set; }
    public TimeSpan Stop { get; set; } = new(7, 0, 0);
    public List<DayOfWeek> Days { get; set; } = Enum.GetValues<DayOfWeek>().ToList();

    /// <summary>
    /// Whether <paramref name="now"/> falls inside the scheduled window. Without a stop time the
    /// window is the single minute after Start, which is enough to trigger the queue once.
    /// A window that crosses midnight belongs to the day it started on.
    /// </summary>
    public bool IsInWindow(DateTime now)
    {
        if (!Enabled) return false;
        var t = now.TimeOfDay;
        var stop = UseStop ? Stop : Start + TimeSpan.FromMinutes(1);
        if (Start <= stop) return Days.Contains(now.DayOfWeek) && t >= Start && t < stop;
        if (t >= Start) return Days.Contains(now.DayOfWeek);
        return t < stop && Days.Contains(now.AddDays(-1).DayOfWeek);
    }
}

public enum QueueFinishedAction { Nothing, CloseApp, Sleep, ShutDown }

public enum AppTheme { System, Light, Dark }

/// <summary>A saved set of page-scan choices, so a scan the user repeats is one click.</summary>
public sealed class ScanTemplate
{
    public string Name { get; set; } = "";
    public int Depth { get; set; }
    public bool SameSiteOnly { get; set; } = true;
    public List<string> FileTypes { get; set; } = new();
    public string OtherExtensions { get; set; } = "";
}

/// <summary>A named group of file types, used to sort downloads into folders and to filter the list.</summary>
public sealed class Category
{
    public const string General = "General";

    public string Name { get; set; } = "";
    public List<string> Extensions { get; set; } = new();

    public static List<Category> Defaults() => new()
    {
        new() { Name = "Compressed", Extensions = { "zip", "rar", "7z", "gz", "bz2", "xz", "tar", "iso", "img" } },
        new() { Name = "Documents", Extensions = { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv", "epub" } },
        new() { Name = "Music", Extensions = { "mp3", "m4a", "flac", "wav", "ogg", "aac", "wma" } },
        new() { Name = "Programs", Extensions = { "exe", "msi", "msix", "apk", "dmg", "pkg", "deb", "rpm" } },
        new() { Name = "Video", Extensions = { "mp4", "mkv", "webm", "mov", "avi", "wmv", "flv", "m4v", "ts", "mpg", "mpeg" } },
    };
}

public sealed class Settings
{
    public string DefaultDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AWX Downloader");

    public int ConnectionsPerDownload { get; set; } = 8;
    public int MaxConcurrentDownloads { get; set; } = 3;

    /// <summary>Total speed cap across all downloads in KB/s. 0 means unlimited.</summary>
    public int SpeedLimitKBps { get; set; }

    public int MaxRetries { get; set; } = 10;
    public bool ConfirmBrowserDownloads { get; set; } = true;
    public Schedule Schedule { get; set; } = new();

    /// <summary>Save each download into a subfolder named after its category (Video, Music and so on).</summary>
    public bool SortIntoCategoryFolders { get; set; } = true;
    public List<Category> Categories { get; set; } = Category.Defaults();

    public bool KeepRunningInTray { get; set; } = true;
    public bool NotifyWhenDownloadFinishes { get; set; } = true;
    public bool MonitorClipboard { get; set; }
    public QueueFinishedAction WhenQueueFinishes { get; set; } = QueueFinishedAction.Nothing;

    public ProxySettings Proxy { get; set; } = new();
    public List<SiteLogin> Logins { get; set; } = new();

    /// <summary>Full path to ffmpeg.exe. Empty means: look beside the app, then on the PATH.</summary>
    public string FfmpegPath { get; set; } = "";

    /// <summary>Tallest picture to download for streams when a download does not say. 0 means the best available.</summary>
    public int PreferredStreamHeight { get; set; }

    /// <summary>Repackage MPEG-TS streams as MP4 after download, when ffmpeg is available.</summary>
    public bool SaveStreamsAsMp4 { get; set; } = true;

    /// <summary>Check each finished download with a virus scanner.</summary>
    public bool ScanAfterDownload { get; set; }

    /// <summary>Full path of the scanner to use. Empty means Windows Defender.</summary>
    public string ScannerPath { get; set; } = "";

    /// <summary>Arguments for a custom scanner; {file} stands for the downloaded file.</summary>
    public string ScannerArguments { get; set; } = VirusScanner.DefaultCustomArguments;

    public List<ScanTemplate> ScanTemplates { get; set; } = new();

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Language code such as "es". Empty means English.</summary>
    public string Language { get; set; } = "";

    public SiteLogin? LoginFor(Uri address) => Logins.FirstOrDefault(l => l.UserName.Length > 0 && l.Matches(address.Host));

    public Category? CategoryFor(string fileName)
    {
        var extension = Path.GetExtension(fileName).TrimStart('.');
        if (extension.Length == 0) return null;
        return Categories.FirstOrDefault(c => c.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Where a download with this name goes when the user has not picked a folder.</summary>
    public string DirectoryFor(string fileName) =>
        SortIntoCategoryFolders && CategoryFor(fileName) is { } category
            ? Path.Combine(DefaultDirectory, category.Name)
            : DefaultDirectory;

    public void Normalize()
    {
        ConnectionsPerDownload = Math.Clamp(ConnectionsPerDownload, 1, 32);
        MaxConcurrentDownloads = Math.Clamp(MaxConcurrentDownloads, 1, 16);
        SpeedLimitKBps = Math.Max(0, SpeedLimitKBps);
        MaxRetries = Math.Clamp(MaxRetries, 0, 100);
        if (string.IsNullOrWhiteSpace(DefaultDirectory)) DefaultDirectory = new Settings().DefaultDirectory;
        Schedule ??= new Schedule();
        Schedule.Days ??= new List<DayOfWeek>();
        if (Categories is null || Categories.Count == 0) Categories = Category.Defaults();
        Proxy ??= new ProxySettings();
        Proxy.Port = Math.Clamp(Proxy.Port, 1, 65535);
        Logins ??= new List<SiteLogin>();
        FfmpegPath ??= "";
        ScannerPath ??= "";
        if (string.IsNullOrWhiteSpace(ScannerArguments)) ScannerArguments = VirusScanner.DefaultCustomArguments;
        ScanTemplates ??= new List<ScanTemplate>();
        Language ??= "";
        PreferredStreamHeight = Math.Max(0, PreferredStreamHeight);
    }
}
