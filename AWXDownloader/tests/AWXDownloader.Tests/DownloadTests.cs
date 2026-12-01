using System.Diagnostics;
using AWXDownloader.Core;

namespace AWXDownloader.Tests;

public class DownloadTests
{
    private static DownloadManager NewManager(TempDirectory dir, Action<Settings>? configure = null)
    {
        var manager = new DownloadManager(Path.Combine(dir.Path, "data"));
        var settings = manager.Settings;
        settings.DefaultDirectory = Path.Combine(dir.Path, "out");
        settings.MaxRetries = 5;
        configure?.Invoke(settings);
        manager.UpdateSettings(settings);
        return manager;
    }

    private static Task WaitForAsync(DownloadItem item, DownloadState state, int seconds = 30) =>
        TestData.WaitUntilAsync(() => item.State == state || (state != DownloadState.Failed && item.State == DownloadState.Failed),
            seconds, $"{item.FileName} to be {state} (now {item.State}, error: {item.Error})");

    [Fact]
    public async Task Segmented_download_matches_the_source_and_uses_several_connections()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var body = TestData.Random(6 * 1024 * 1024);
        server.Routes["/big.bin"] = new Route { Body = body, ETag = "\"v1\"", ChunkDelay = TimeSpan.FromMilliseconds(2) };

        using var manager = NewManager(dir, s => s.ConnectionsPerDownload = 6);
        var item = manager.Add(new AddRequest(server.Url("/big.bin")), startNow: true);
        await WaitForAsync(item, DownloadState.Completed);

        Assert.Equal(DownloadState.Completed, item.State);
        Assert.Equal(body, await File.ReadAllBytesAsync(item.FinalPath));
        Assert.Equal(body.Length, item.DownloadedBytes);
        Assert.True(server.MaxConcurrentConnections >= 4, $"only {server.MaxConcurrentConnections} connections at once");
        Assert.Empty(Directory.GetFiles(item.Directory, "*.awxpart"));
    }

    [Fact]
    public async Task Resume_after_restart_fetches_only_what_is_missing()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var body = TestData.Random(8 * 1024 * 1024, seed: 2);
        server.Routes["/resume.bin"] = new Route { Body = body, ETag = "\"v1\"", ChunkDelay = TimeSpan.FromMilliseconds(8) };

        Guid id;
        using (var first = NewManager(dir, s => s.ConnectionsPerDownload = 4))
        {
            var item = first.Add(new AddRequest(server.Url("/resume.bin")), startNow: true);
            id = item.Id;
            await TestData.WaitUntilAsync(() => item.DownloadedBytes > 2 * 1024 * 1024, what: "a quarter of the file");
        } // disposing the manager is what closing the app does

        var sentBeforeRestart = Interlocked.Read(ref server.BodyBytesSent);
        Assert.InRange(sentBeforeRestart, 2 * 1024 * 1024, body.Length - 1024 * 1024);

        using var second = NewManager(dir, s => s.ConnectionsPerDownload = 4);
        var resumed = second.Items.Single(i => i.Id == id);
        Assert.Equal(DownloadState.Paused, resumed.State);
        Assert.NotEmpty(resumed.Segments);

        second.Start(id);
        await WaitForAsync(resumed, DownloadState.Completed);

        Assert.Equal(DownloadState.Completed, resumed.State);
        Assert.Equal(body, await File.ReadAllBytesAsync(resumed.FinalPath));
        // Both runs together may overlap by a few in-flight buffers, never by a large share of the file.
        var total = Interlocked.Read(ref server.BodyBytesSent);
        Assert.InRange(total, body.Length, body.Length + 2 * 1024 * 1024);
    }

    [Fact]
    public async Task Pause_and_resume_in_the_same_session_completes_correctly()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var body = TestData.Random(5 * 1024 * 1024, seed: 3);
        server.Routes["/pause.bin"] = new Route { Body = body, ChunkDelay = TimeSpan.FromMilliseconds(6) };

        using var manager = NewManager(dir, s => s.ConnectionsPerDownload = 5);
        var item = manager.Add(new AddRequest(server.Url("/pause.bin")), startNow: true);
        await TestData.WaitUntilAsync(() => item.DownloadedBytes > 1024 * 1024);
        manager.Pause(item.Id);
        await WaitForAsync(item, DownloadState.Paused);
        var atPause = item.DownloadedBytes;

        manager.Start(item.Id);
        await WaitForAsync(item, DownloadState.Completed);

        Assert.True(atPause < body.Length);
        Assert.Equal(body, await File.ReadAllBytesAsync(item.FinalPath));
    }

    [Fact]
    public async Task Server_without_range_support_downloads_in_one_stream()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var body = TestData.Random(900_000, seed: 4);
        server.Routes["/plain"] = new Route { Body = body, SupportsRanges = false, ContentDisposition = "attachment; filename=\"report 2026.pdf\"" };

        using var manager = NewManager(dir);
        var item = manager.Add(new AddRequest(server.Url("/plain")), startNow: true);
        await WaitForAsync(item, DownloadState.Completed);

        Assert.Equal(DownloadState.Completed, item.State);
        Assert.False(item.Resumable);
        Assert.Equal("report 2026.pdf", item.FileName);
        Assert.Equal(body, await File.ReadAllBytesAsync(item.FinalPath));
    }

    [Fact]
    public async Task Dropped_connections_are_retried_until_the_file_is_whole()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var body = TestData.Random(3 * 1024 * 1024, seed: 5);
        // The probe plus the first several range requests are all cut off part-way.
        server.Routes["/flaky.bin"] = new Route { Body = body, DropFirstRequests = 7, DropAfterBytes = 150_000 };

        using var manager = NewManager(dir, s => s.ConnectionsPerDownload = 3);
        var item = manager.Add(new AddRequest(server.Url("/flaky.bin")), startNow: true);
        await WaitForAsync(item, DownloadState.Completed, seconds: 60);

        Assert.Equal(DownloadState.Completed, item.State);
        Assert.Equal(body, await File.ReadAllBytesAsync(item.FinalPath));
    }

    [Fact]
    public async Task A_file_that_changed_on_the_server_is_downloaded_again_from_the_start()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var oldBody = TestData.Random(4 * 1024 * 1024, seed: 6);
        var newBody = TestData.Random(4 * 1024 * 1024, seed: 7);
        server.Routes["/changing.bin"] = new Route { Body = oldBody, ETag = "\"old\"", ChunkDelay = TimeSpan.FromMilliseconds(8) };

        using var manager = NewManager(dir, s => s.ConnectionsPerDownload = 4);
        var item = manager.Add(new AddRequest(server.Url("/changing.bin")), startNow: true);
        await TestData.WaitUntilAsync(() => item.DownloadedBytes > 1024 * 1024);
        manager.Pause(item.Id);
        await WaitForAsync(item, DownloadState.Paused);

        server.Routes["/changing.bin"] = new Route { Body = newBody, ETag = "\"new\"" };
        manager.Start(item.Id);
        await WaitForAsync(item, DownloadState.Completed);

        Assert.Equal(newBody, await File.ReadAllBytesAsync(item.FinalPath));
        Assert.NotNull(item.Note);
    }

    [Fact]
    public async Task A_missing_file_fails_with_the_server_status_and_does_not_retry_forever()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var manager = NewManager(dir);

        var item = manager.Add(new AddRequest(server.Url("/nope.zip")), startNow: true);
        await WaitForAsync(item, DownloadState.Failed, seconds: 10);

        Assert.Equal(DownloadState.Failed, item.State);
        Assert.Contains("404", item.Error);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Speed_limit_caps_the_overall_rate()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var body = TestData.Random(1024 * 1024, seed: 8);
        server.Routes["/limited.bin"] = new Route { Body = body };

        using var manager = NewManager(dir, s => { s.ConnectionsPerDownload = 4; s.SpeedLimitKBps = 400; });
        var clock = Stopwatch.StartNew();
        var item = manager.Add(new AddRequest(server.Url("/limited.bin")), startNow: true);
        await WaitForAsync(item, DownloadState.Completed);
        clock.Stop();

        // 1 MB at 400 KB/s is about 2.5 s; unlimited on loopback takes a few milliseconds.
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.6, 6.0);
        Assert.Equal(body, await File.ReadAllBytesAsync(item.FinalPath));
    }

    [Fact]
    public async Task Queue_never_runs_more_than_the_allowed_number_at_once()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        for (var i = 0; i < 5; i++)
            server.Routes[$"/q{i}.bin"] = new Route { Body = TestData.Random(600_000, seed: 20 + i), ChunkDelay = TimeSpan.FromMilliseconds(10) };

        using var manager = NewManager(dir, s => { s.MaxConcurrentDownloads = 2; s.ConnectionsPerDownload = 1; });
        var items = Enumerable.Range(0, 5).Select(i => manager.Add(new AddRequest(server.Url($"/q{i}.bin")), startNow: false)).ToList();

        await Task.Delay(300);
        Assert.All(items, i => Assert.Equal(DownloadState.Queued, i.State)); // "download later" waits for the queue

        var mostActive = 0;
        manager.StartQueue();
        await TestData.WaitUntilAsync(() =>
        {
            mostActive = Math.Max(mostActive, manager.ActiveCount);
            return items.All(i => i.State is DownloadState.Completed or DownloadState.Failed);
        }, what: "the queue to drain");

        Assert.All(items, i => Assert.Equal(DownloadState.Completed, i.State));
        Assert.Equal(2, mostActive);
        Assert.False(manager.QueueRunning); // an emptied queue switches itself off
    }

    [Fact]
    public async Task Scheduler_starts_and_stops_the_queue_at_the_set_times()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        // One slow connection, so the download is still running when the stop time arrives.
        server.Routes["/night.bin"] = new Route { Body = TestData.Random(8 * 1024 * 1024, seed: 9), ChunkDelay = TimeSpan.FromMilliseconds(20) };

        var now = new DateTime(2026, 12, 2, 0, 59, 0);
        using var manager = NewManager(dir, s => s.ConnectionsPerDownload = 1);
        manager.Now = () => now;
        var settings = manager.Settings;
        settings.Schedule = new Schedule { Enabled = true, Start = new TimeSpan(1, 0, 0), UseStop = true, Stop = new TimeSpan(2, 0, 0) };
        manager.UpdateSettings(settings);

        var item = manager.Add(new AddRequest(server.Url("/night.bin")), startNow: false);
        await Task.Delay(1500);
        Assert.Equal(DownloadState.Queued, item.State);

        now = new DateTime(2026, 12, 2, 1, 0, 5);
        await TestData.WaitUntilAsync(() => item.State == DownloadState.Downloading && item.DownloadedBytes > 0, what: "the scheduled start");

        now = new DateTime(2026, 12, 2, 2, 0, 5);
        await TestData.WaitUntilAsync(() => item.State == DownloadState.Queued, what: "the scheduled stop");
        Assert.False(manager.QueueRunning);
        Assert.True(item.DownloadedBytes > 0);
    }

    [Fact]
    public void Only_web_addresses_are_accepted()
    {
        using var dir = new TempDirectory();
        using var manager = NewManager(dir);
        Assert.Throws<ArgumentException>(() => manager.Add(new AddRequest("file:///C:/Windows/win.ini"), startNow: false));
        Assert.Throws<ArgumentException>(() => manager.Add(new AddRequest("not a url"), startNow: false));
        Assert.Empty(manager.Items);
    }
}
