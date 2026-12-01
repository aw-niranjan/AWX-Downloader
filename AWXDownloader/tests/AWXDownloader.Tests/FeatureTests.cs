using System.Text;
using AWXDownloader.Core;

namespace AWXDownloader.Tests;

public class FeatureTests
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

    private static Task WaitForAsync(DownloadItem item, DownloadState state) =>
        TestData.WaitUntilAsync(() => item.State == state || (state != DownloadState.Failed && item.State == DownloadState.Failed),
            what: $"{item.FileName} to be {state} (now {item.State}, error: {item.Error})");

    private static Route Html(string html) => new() { Body = Encoding.UTF8.GetBytes(html), ContentType = "text/html; charset=utf-8", SupportsRanges = false };

    // ---- categories ----------------------------------------------------------------------

    [Fact]
    public async Task Downloads_are_sorted_into_a_folder_for_their_type()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        server.Routes["/clip.mp4"] = new Route { Body = TestData.Random(50_000) };
        server.Routes["/notes.xyz"] = new Route { Body = TestData.Random(10_000) };
        using var manager = NewManager(dir);

        var video = manager.Add(new AddRequest(server.Url("/clip.mp4")), startNow: true);
        var other = manager.Add(new AddRequest(server.Url("/notes.xyz")), startNow: true);
        await WaitForAsync(video, DownloadState.Completed);
        await WaitForAsync(other, DownloadState.Completed);

        Assert.Equal("Video", video.Category);
        Assert.True(File.Exists(Path.Combine(dir.Path, "out", "Video", "clip.mp4")));
        Assert.Equal(Category.General, other.Category);
        Assert.True(File.Exists(Path.Combine(dir.Path, "out", "notes.xyz")));
    }

    [Fact]
    public async Task The_folder_follows_the_name_the_server_gives()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        server.Routes["/get"] = new Route { Body = TestData.Random(40_000), ContentDisposition = "attachment; filename=\"track.mp3\"" };
        using var manager = NewManager(dir);

        var item = manager.Add(new AddRequest(server.Url("/get")), startNow: true);
        await WaitForAsync(item, DownloadState.Completed);

        Assert.Equal("Music", item.Category);
        Assert.True(File.Exists(Path.Combine(dir.Path, "out", "Music", "track.mp3")));
    }

    [Fact]
    public async Task A_folder_the_user_picked_is_never_changed()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        server.Routes["/setup.exe"] = new Route { Body = TestData.Random(30_000) };
        using var manager = NewManager(dir);
        var chosen = Path.Combine(dir.Path, "my folder");

        var item = manager.Add(new AddRequest(server.Url("/setup.exe"), chosen), startNow: true);
        await WaitForAsync(item, DownloadState.Completed);

        Assert.Equal("Programs", item.Category); // still labelled, just not moved
        Assert.True(File.Exists(Path.Combine(chosen, "setup.exe")));
    }

    [Fact]
    public void Sorting_can_be_switched_off()
    {
        using var dir = new TempDirectory();
        using var manager = NewManager(dir, s => s.SortIntoCategoryFolders = false);
        var item = manager.Add(new AddRequest("https://example.test/film.mkv"), startNow: false);
        Assert.Equal(Path.Combine(dir.Path, "out"), item.Directory);
        Assert.Equal("Video", item.Category);
    }

    // ---- batch ---------------------------------------------------------------------------

    [Fact]
    public void Ranges_expand_with_padding_letters_and_combinations()
    {
        Assert.Equal(new[] { "https://e.test/p8.zip", "https://e.test/p9.zip", "https://e.test/p10.zip" },
            BatchUrls.Parse("https://e.test/p[8-10].zip"));
        Assert.Equal(new[] { "https://e.test/p008.zip", "https://e.test/p009.zip", "https://e.test/p010.zip" },
            BatchUrls.Parse("https://e.test/p[008-010].zip"));
        Assert.Equal(new[] { "https://e.test/c.bin", "https://e.test/b.bin", "https://e.test/a.bin" },
            BatchUrls.Parse("https://e.test/[c-a].bin"));
        Assert.Equal(new[] { "https://e.test/a1", "https://e.test/a2", "https://e.test/b1", "https://e.test/b2" },
            BatchUrls.Parse("https://e.test/[a-b][1-2]"));
    }

    [Fact]
    public void Pasted_lists_skip_junk_and_duplicates()
    {
        var urls = BatchUrls.Parse("https://e.test/one.zip\r\n\r\nnot an address\r\nftp://e.test/x\r\n  https://e.test/two.zip  \r\nhttps://e.test/one.zip");
        Assert.Equal(new[] { "https://e.test/one.zip", "https://e.test/two.zip" }, urls);
    }

    [Fact]
    public void Oversized_ranges_are_refused() =>
        Assert.Throws<ArgumentException>(() => BatchUrls.Parse("https://e.test/[1-999999].zip"));

    // ---- site grabber --------------------------------------------------------------------

    private static TestServer GrabberSite()
    {
        var server = new TestServer();
        server.Routes["/"] = Html("""
            <a href="/files/a.pdf">A</a> <a href='gallery.html'>Gallery</a> <a href="/private/secret.html">Private</a>
            <img src="/img/logo.png"> <a href="https://elsewhere.test/away.html">Elsewhere</a>
            <a href="/files/a.pdf#page=2">A again</a> <a href="mailto:x@example.test">Mail</a>
            """);
        server.Routes["/gallery.html"] = Html("""<a href="/files/b.pdf">B</a> <a href="deep.html">Deep</a> <img src="img/photo%201.jpg">""");
        server.Routes["/deep.html"] = Html("""<a href="/files/c.pdf">C</a>""");
        server.Routes["/private/secret.html"] = Html("""<a href="/files/hidden.pdf">Hidden</a>""");
        server.Routes["/robots.txt"] = new Route { Body = Encoding.UTF8.GetBytes("User-agent: *\nDisallow: /private/\n"), ContentType = "text/plain", SupportsRanges = false };
        return server;
    }

    [Fact]
    public async Task Grabber_reads_one_page_by_default()
    {
        using var server = GrabberSite();
        using var http = Http.CreateClient();
        var grabber = new SiteGrabber(http) { PageDelay = TimeSpan.Zero };

        var files = await grabber.RunAsync(new GrabberOptions(server.Url("/"), 0, true, new[] { "pdf", "png" }), null, CancellationToken.None);

        Assert.Equal(new[] { "a.pdf", "logo.png" }, files.Select(f => f.FileName).OrderBy(n => n).ToArray());
        Assert.DoesNotContain(server.Requests, r => r.Path == "/gallery.html");
    }

    [Fact]
    public async Task Grabber_follows_links_to_the_chosen_depth_and_obeys_robots_txt()
    {
        using var server = GrabberSite();
        using var http = Http.CreateClient();
        var grabber = new SiteGrabber(http) { PageDelay = TimeSpan.Zero };

        var oneLevel = await grabber.RunAsync(new GrabberOptions(server.Url("/"), 1, true, new[] { "pdf", "jpg" }), null, CancellationToken.None);
        Assert.Equal(new[] { "a.pdf", "b.pdf", "photo 1.jpg" }, oneLevel.Select(f => f.FileName).OrderBy(n => n).ToArray());

        var twoLevels = await grabber.RunAsync(new GrabberOptions(server.Url("/"), 2, true, new[] { "pdf" }), null, CancellationToken.None);
        Assert.Equal(new[] { "a.pdf", "b.pdf", "c.pdf" }, twoLevels.Select(f => f.FileName).OrderBy(n => n).ToArray());

        // The page robots.txt disallows was never requested, so its file was never listed.
        Assert.DoesNotContain(server.Requests, r => r.Path == "/private/secret.html");
        Assert.Contains(twoLevels, f => f.FileName == "b.pdf" && f.FoundOn.EndsWith("/gallery.html"));
    }

    [Fact]
    public async Task Grabber_rejects_an_address_that_is_not_a_page()
    {
        using var server = new TestServer();
        using var http = Http.CreateClient();
        server.Routes["/file.bin"] = new Route { Body = TestData.Random(1000) };
        var grabber = new SiteGrabber(http);

        await Assert.ThrowsAsync<DownloadFailedException>(() =>
            grabber.RunAsync(new GrabberOptions(server.Url("/file.bin"), 0, true, new[] { "pdf" }), null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            grabber.RunAsync(new GrabberOptions(server.Url("/"), 0, true, Array.Empty<string>()), null, CancellationToken.None));
    }

    // ---- change address ------------------------------------------------------------------

    [Fact]
    public async Task An_expired_link_can_be_replaced_and_the_download_resumes()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var body = TestData.Random(6 * 1024 * 1024, seed: 90);
        server.Routes["/old-link.bin"] = new Route { Body = body, ETag = "\"same\"", ChunkDelay = TimeSpan.FromMilliseconds(8) };

        using var manager = NewManager(dir, s => s.ConnectionsPerDownload = 4);
        var item = manager.Add(new AddRequest(server.Url("/old-link.bin")), startNow: true);
        await TestData.WaitUntilAsync(() => item.DownloadedBytes > 2 * 1024 * 1024);

        Assert.Throws<InvalidOperationException>(() => manager.ChangeUrl(item.Id, server.Url("/new-link.bin"))); // still running
        manager.Pause(item.Id);
        await WaitForAsync(item, DownloadState.Paused);

        server.Routes.TryRemove("/old-link.bin", out _); // the link has expired
        server.Routes["/new-link.bin"] = new Route { Body = body, ETag = "\"same\"" };
        var sentBefore = Interlocked.Read(ref server.BodyBytesSent);

        manager.ChangeUrl(item.Id, server.Url("/new-link.bin"));
        manager.Start(item.Id);
        await WaitForAsync(item, DownloadState.Completed);

        Assert.Equal(body, await File.ReadAllBytesAsync(item.FinalPath));
        Assert.Equal("old-link.bin", item.FileName); // the name chosen at the start is kept
        var sentAfter = Interlocked.Read(ref server.BodyBytesSent) - sentBefore;
        Assert.True(sentAfter < body.Length - 1024 * 1024, $"re-downloaded {sentAfter} of {body.Length} bytes");
        Assert.Throws<InvalidOperationException>(() => manager.ChangeUrl(item.Id, server.Url("/new-link.bin"))); // finished
    }

    // ---- events --------------------------------------------------------------------------

    [Fact]
    public async Task Queue_finished_is_raised_once_when_a_running_queue_empties()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        for (var i = 0; i < 3; i++) server.Routes[$"/e{i}.bin"] = new Route { Body = TestData.Random(200_000, seed: i), ChunkDelay = TimeSpan.FromMilliseconds(5) };
        using var manager = NewManager(dir, s => s.MaxConcurrentDownloads = 2);

        var finished = 0;
        var completed = new List<string>();
        manager.QueueFinished += () => Interlocked.Increment(ref finished);
        manager.ItemCompleted += item => { lock (completed) completed.Add(item.FileName); };

        // A download started directly is not "the queue".
        var direct = manager.Add(new AddRequest(server.Url("/e0.bin")), startNow: true);
        await WaitForAsync(direct, DownloadState.Completed);
        await Task.Delay(200);
        Assert.Equal(0, finished);

        // Starting a queue with nothing in it must not count as finishing one.
        manager.StartQueue();
        await Task.Delay(200);
        Assert.Equal(0, finished);

        var queued = new[] { 1, 2 }.Select(i => manager.Add(new AddRequest(server.Url($"/e{i}.bin")), startNow: false)).ToList();
        manager.StartQueue();
        await TestData.WaitUntilAsync(() => queued.All(i => i.State == DownloadState.Completed), what: "queued downloads");
        await TestData.WaitUntilAsync(() => Volatile.Read(ref finished) == 1, what: "the queue-finished event");
        await Task.Delay(300);

        Assert.Equal(1, finished);
        lock (completed) Assert.Equal(new[] { "e0.bin", "e1.bin", "e2.bin" }, completed.OrderBy(n => n).ToArray());
    }

    [Fact]
    public async Task Stopping_the_queue_by_hand_does_not_count_as_finishing()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        server.Routes["/slow.bin"] = new Route { Body = TestData.Random(8 * 1024 * 1024), ChunkDelay = TimeSpan.FromMilliseconds(20) };
        using var manager = NewManager(dir, s => s.ConnectionsPerDownload = 1);
        var finished = 0;
        manager.QueueFinished += () => Interlocked.Increment(ref finished);

        var item = manager.Add(new AddRequest(server.Url("/slow.bin")), startNow: false);
        manager.StartQueue();
        await TestData.WaitUntilAsync(() => item.DownloadedBytes > 0);
        manager.StopQueue();
        await WaitForAsync(item, DownloadState.Queued);
        await Task.Delay(300);

        Assert.Equal(0, finished);
    }
}
