using System.Text.Json;
using System.Text.Json.Serialization;

namespace AWXDownloader.Core;

public sealed record AddRequest(
    string Url,
    string? Directory = null,
    string? FileName = null,
    DownloadKind Kind = DownloadKind.File,
    IReadOnlyDictionary<string, string>? Headers = null,
    int? MaxStreamHeight = null);

/// <summary>Owns the download list: queueing, concurrency, pause and resume, scheduling and persistence.</summary>
public sealed class DownloadManager : IDisposable
{
    private sealed class Run
    {
        public required CancellationTokenSource Cancellation { get; init; }
        public DownloadState StateWhenStopped { get; set; } = DownloadState.Paused;
        public long LastBytes { get; set; }
        public DateTime LastSample { get; set; } = DateTime.UtcNow;
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();
    private readonly object _saveLock = new();
    private readonly List<DownloadItem> _items = new();
    private readonly Dictionary<Guid, Run> _runs = new();
    private readonly HttpClient _http;
    private readonly FileDownloader _files;
    private readonly StreamDownloader _streams;
    private readonly SwitchableProxy _proxy = new();
    private readonly Timer _timer;
    private readonly string _itemsPath;
    private readonly string _settingsPath;
    private bool _wasInScheduleWindow;
    private bool _queueDidWork;
    private bool _disposed;

    public Settings Settings { get; private set; }
    public RateLimiter Limiter { get; } = new();

    /// <summary>While true, queued downloads start automatically as slots free up.</summary>
    public bool QueueRunning { get; private set; }

    /// <summary>Raised when items are added or removed, or an item changes state. May fire on any thread.</summary>
    public event Action? Changed;

    /// <summary>Raised when a download finishes successfully. May fire on any thread.</summary>
    public event Action<DownloadItem>? ItemCompleted;

    /// <summary>
    /// Raised when a running queue has finished everything it had. Not raised when the queue is
    /// stopped by hand or when it was started with nothing to do.
    /// </summary>
    public event Action? QueueFinished;

    /// <summary>Raised when a virus scan of a finished download ends. May fire on any thread.</summary>
    public event Action<DownloadItem>? ItemScanned;

    /// <summary>Clock used by the scheduler; replaceable in tests.</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.Now;

    public DownloadManager(string dataDirectory, HttpClient? http = null)
    {
        Directory.CreateDirectory(dataDirectory);
        _itemsPath = Path.Combine(dataDirectory, "downloads.json");
        _settingsPath = Path.Combine(dataDirectory, "settings.json");
        _http = http ?? Http.CreateClient(_proxy);
        _files = new FileDownloader(_http);
        _streams = new StreamDownloader(_http);

        Settings = Load<Settings>(_settingsPath) ?? new Settings();
        Settings.Normalize();
        _proxy.Update(Settings.Proxy);
        Limiter.BytesPerSecond = Settings.SpeedLimitKBps * 1024L;

        foreach (var item in Load<List<DownloadItem>>(_itemsPath) ?? new List<DownloadItem>())
        {
            // Nothing is running after a restart; whatever was in flight waits for the user.
            if (item.State is DownloadState.Starting or DownloadState.Downloading) item.State = DownloadState.Paused;
            if (item.ScanStatus == ScanStatus.Scanning) item.ScanStatus = ScanStatus.NotScanned; // the app closed mid-scan
            item.Headers = new Dictionary<string, string>(item.Headers ?? new(), StringComparer.OrdinalIgnoreCase);
            item.Segments ??= new List<Segment>();
            _items.Add(item);
        }

        _wasInScheduleWindow = Settings.Schedule.IsInWindow(Now());
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>A client for reading web pages that goes through the same proxy as downloads. The caller disposes it.</summary>
    public HttpClient CreatePageClient() => Http.CreateClient(_proxy);

    /// <summary>The shared speed limit and proxy, for work done outside the download list (such as copying a site).</summary>
    public SiteMirror CreateSiteMirror() => new(Http.CreateClient(_proxy), Limiter);

    /// <summary>Where ffmpeg was found, or null when it is not available.</summary>
    public string? FfmpegPath => Ffmpeg.Locate(Settings);

    public static string DefaultDataDirectory => AppIdentity.DataDirectory;

    /// <summary>The download already in the list for this address, if any (the most recent when there are several).</summary>
    public DownloadItem? FindByUrl(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) return null;
        lock (_gate) return _items.LastOrDefault(i => string.Equals(i.Url, uri.AbsoluteUri, StringComparison.Ordinal));
    }

    /// <summary>Reads the picture sizes a stream offers, using the app's proxy and saved logins.</summary>
    public Task<IReadOnlyList<StreamQuality>> ListStreamQualitiesAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct) =>
        _streams.ListQualitiesAsync(url, headers, Settings, ct);

    public IReadOnlyList<DownloadItem> Items
    {
        get { lock (_gate) return _items.ToArray(); }
    }

    public int ActiveCount
    {
        get { lock (_gate) return _runs.Count; }
    }

    public DownloadItem Add(AddRequest request, bool startNow)
    {
        if (!Uri.TryCreate(request.Url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Enter a web address that starts with http:// or https://.");

        var item = new DownloadItem
        {
            Url = uri.AbsoluteUri,
            Kind = request.Kind,
            DirectoryFixed = !string.IsNullOrWhiteSpace(request.Directory),
            FileNameFixed = !string.IsNullOrWhiteSpace(request.FileName),
            AutoStart = startNow,
            State = DownloadState.Queued,
            MaxStreamHeight = request.MaxStreamHeight,
        };
        item.FileName = item.FileNameFixed ? FileNaming.Sanitize(request.FileName) : FileNaming.FromUrl(item.Url);
        if (item.DirectoryFixed) item.Directory = Path.GetFullPath(request.Directory!);
        ApplyName(item);
        if (request.Headers is not null)
            foreach (var name in Http.AllowedHeaders)
                if (request.Headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
                    item.Headers[name] = value;

        lock (_gate) _items.Add(item);
        Pump();
        Save();
        Changed?.Invoke();
        return item;
    }

    /// <summary>Sets the category from the file name, and the folder too unless the user picked one.</summary>
    private void ApplyName(DownloadItem item)
    {
        item.Category = Settings.CategoryFor(item.FileName)?.Name ?? Category.General;
        if (!item.DirectoryFixed) item.Directory = Settings.DirectoryFor(item.FileName);
    }

    /// <summary>
    /// Points an unfinished download at a new address, for links that expire. Progress is kept;
    /// the next run checks that the new address serves the same file and starts over if not.
    /// </summary>
    public void ChangeUrl(Guid id, string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Enter a web address that starts with http:// or https://.");

        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => i.Id == id)
                       ?? throw new ArgumentException("That download is no longer in the list.");
            if (_runs.ContainsKey(id)) throw new InvalidOperationException("Pause the download before changing its address.");
            if (item.State == DownloadState.Completed) throw new InvalidOperationException("This download has already finished.");
            item.Url = uri.AbsoluteUri;
            item.Error = null;
            if (item.State == DownloadState.Failed) item.State = DownloadState.Paused;
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>Starts or resumes one download now, or as soon as a slot is free.</summary>
    public void Start(Guid id)
    {
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null || _runs.ContainsKey(id) || item.State == DownloadState.Completed) return;
            item.AutoStart = true;
            item.State = DownloadState.Queued;
            item.Error = null;
        }
        Pump();
        Changed?.Invoke();
    }

    public void Pause(Guid id)
    {
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null) return;
            if (_runs.TryGetValue(id, out var run))
            {
                run.StateWhenStopped = DownloadState.Paused;
                run.Cancellation.Cancel();
            }
            else if (item.State == DownloadState.Queued)
            {
                item.State = DownloadState.Paused;
            }
            item.AutoStart = false;
        }
        Save();
        Changed?.Invoke();
    }

    public void Remove(Guid id, bool deleteFiles)
    {
        DownloadItem? item;
        lock (_gate)
        {
            item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null) return;
            _items.Remove(item);
            if (_runs.TryGetValue(id, out var run)) run.Cancellation.Cancel();
        }

        // Give a running download a moment to let go of its working file before cleaning up.
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 50 && IsRunning(id); i++) await Task.Delay(100).ConfigureAwait(false);
            TryDelete(() => File.Delete(item.PartPath));
            TryDelete(() => { if (Directory.Exists(item.PartsDirectory)) Directory.Delete(item.PartsDirectory, true); });
            if (deleteFiles && item.State == DownloadState.Completed) TryDelete(() => File.Delete(item.FinalPath));
        });

        Save();
        Changed?.Invoke();
    }

    /// <summary>Lets queued downloads run, up to the concurrency limit, until the queue is empty.</summary>
    public void StartQueue()
    {
        lock (_gate)
        {
            if (!QueueRunning) _queueDidWork = false;
            QueueRunning = true;
        }
        Pump();
        Changed?.Invoke();
    }

    /// <summary>Stops the queue and puts running downloads back in it, to continue next time it starts.</summary>
    public void StopQueue()
    {
        lock (_gate)
        {
            QueueRunning = false;
            _queueDidWork = false;
            foreach (var item in _items.Where(i => i.State == DownloadState.Queued)) item.AutoStart = false;
            foreach (var (id, run) in _runs)
            {
                run.StateWhenStopped = DownloadState.Queued;
                run.Cancellation.Cancel();
                var item = _items.FirstOrDefault(i => i.Id == id);
                if (item is not null) item.AutoStart = false;
            }
        }
        Changed?.Invoke();
    }

    public void UpdateSettings(Settings settings)
    {
        settings.Normalize();
        Settings = settings;
        Limiter.BytesPerSecond = settings.SpeedLimitKBps * 1024L;
        _proxy.Update(settings.Proxy);
        _wasInScheduleWindow = settings.Schedule.IsInWindow(Now());
        Write(_settingsPath, settings);
        Pump();
    }

    public void Save() => Checkpoint(() => { });

    private bool IsRunning(Guid id)
    {
        lock (_gate) return _runs.ContainsKey(id);
    }

    /// <summary>Starts queued downloads while there is room for them.</summary>
    private void Pump()
    {
        lock (_gate)
        {
            if (_disposed) return;
            while (_runs.Count < Settings.MaxConcurrentDownloads)
            {
                var next = _items.FirstOrDefault(i =>
                    i.State == DownloadState.Queued && !_runs.ContainsKey(i.Id) && (i.AutoStart || QueueRunning));
                if (next is null) break;

                if (QueueRunning) _queueDidWork = true;
                var run = new Run { Cancellation = new CancellationTokenSource(), LastBytes = next.DownloadedBytes };
                _runs[next.Id] = run;
                next.State = DownloadState.Starting;
                next.Error = null;
                next.Note = null;
                _ = Task.Run(() => RunAsync(next, run));
            }

            if (QueueRunning && _runs.Count == 0 && !_items.Any(i => i.State == DownloadState.Queued))
            {
                QueueRunning = false;
                if (_queueDidWork) _ = Task.Run(() => QueueFinished?.Invoke());
                _queueDidWork = false;
            }
        }
    }

    private async Task RunAsync(DownloadItem item, Run run)
    {
        var ct = run.Cancellation.Token;
        var context = new DownloadContext { Item = item, Settings = Settings, Limiter = Limiter, Checkpoint = Checkpoint, Named = ApplyName };
        var completed = false;
        try
        {
            if (item.Kind != DownloadKind.File) await _streams.RunAsync(context, ct).ConfigureAwait(false);
            else await _files.RunAsync(context, ct).ConfigureAwait(false);

            item.State = DownloadState.Completed;
            item.CompletedUtc = DateTime.UtcNow;
            completed = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.State = run.StateWhenStopped;
        }
        catch (Exception ex)
        {
            item.State = DownloadState.Failed;
            item.Error = ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message;
        }
        finally
        {
            item.SpeedBytesPerSecond = 0;
            item.AutoStart = false;
            lock (_gate) _runs.Remove(item.Id);
            run.Cancellation.Dispose();
            Pump();
            Save();
            Changed?.Invoke();
            if (completed)
            {
                ItemCompleted?.Invoke(item);
                if (Settings.ScanAfterDownload) _ = Task.Run(() => ScanAsync(item));
            }
        }
    }

    /// <summary>Checks a finished download for viruses. It runs after the download's slot is freed, so it never holds up the queue.</summary>
    public async Task ScanAsync(DownloadItem item)
    {
        if (item.State != DownloadState.Completed) return;
        item.ScanStatus = ScanStatus.Scanning;
        item.ScanNote = null;
        Changed?.Invoke();
        try
        {
            (item.ScanStatus, item.ScanNote) = await VirusScanner.ScanAsync(item.FinalPath, Settings, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            (item.ScanStatus, item.ScanNote) = (ScanStatus.Failed, ex.Message);
        }
        if (_disposed) return;
        Save();
        Changed?.Invoke();
        ItemScanned?.Invoke(item);
    }

    private void Tick()
    {
        try
        {
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                foreach (var (id, run) in _runs)
                {
                    var item = _items.FirstOrDefault(i => i.Id == id);
                    if (item is null) continue;
                    var seconds = (now - run.LastSample).TotalSeconds;
                    if (seconds < 0.5) continue;
                    var bytes = item.DownloadedBytes;
                    var instant = Math.Max(0, bytes - run.LastBytes) / seconds;
                    item.SpeedBytesPerSecond = item.SpeedBytesPerSecond <= 0 ? instant : item.SpeedBytesPerSecond * 0.6 + instant * 0.4;
                    run.LastBytes = bytes;
                    run.LastSample = now;
                }
            }

            var schedule = Settings.Schedule;
            var inWindow = schedule.IsInWindow(Now());
            if (inWindow && !_wasInScheduleWindow) StartQueue();
            else if (!inWindow && _wasInScheduleWindow && schedule.Enabled && schedule.UseStop) StopQueue();
            _wasInScheduleWindow = inWindow;
        }
        catch (ObjectDisposedException) { }
    }

    private void Checkpoint(Action flush)
    {
        lock (_saveLock)
        {
            List<DownloadItem> snapshot;
            lock (_gate) snapshot = _items.Select(i => i.Snapshot()).ToList();
            flush();
            Write(_itemsPath, snapshot);
        }
    }

    private static T? Load<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // A damaged file must not stop the app from starting; keep it aside for inspection.
            TryDelete(() => File.Copy(path, path + ".damaged", overwrite: true));
            return null;
        }
    }

    private static void Write<T>(string path, T value)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        File.Move(temp, path, overwrite: true);
    }

    private static void TryDelete(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Stops every download, leaving each one resumable.</summary>
    public void Dispose()
    {
        Task[] waits;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var run in _runs.Values) run.Cancellation.Cancel();
            waits = _runs.Keys.Select(id => Task.Run(async () =>
            {
                for (var i = 0; i < 50 && IsRunning(id); i++) await Task.Delay(100).ConfigureAwait(false);
            })).ToArray();
        }
        _timer.Dispose();
        Task.WaitAll(waits);
        Save();
        _http.Dispose();
    }
}
