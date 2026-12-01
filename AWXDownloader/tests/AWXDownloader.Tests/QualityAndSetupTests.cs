using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AWXDownloader.Core;
using Microsoft.Win32;

namespace AWXDownloader.Tests;

public class QualityTests
{
    private sealed record Version(int Height, long Bandwidth);

    private static readonly Version[] Ladder = { new(360, 600), new(720, 2400), new(720, 3000), new(1080, 5000), new(2160, 16000) };

    private static Version? Pick(IEnumerable<Version> versions, int? max) => StreamQualities.Choose(versions, v => v.Height, v => v.Bandwidth, max);

    [Fact]
    public void The_best_version_within_the_limit_is_chosen()
    {
        Assert.Equal(new Version(2160, 16000), Pick(Ladder, null));
        Assert.Equal(new Version(2160, 16000), Pick(Ladder, 0));
        Assert.Equal(new Version(1080, 5000), Pick(Ladder, 1080));
        Assert.Equal(new Version(720, 3000), Pick(Ladder, 720));   // the higher data rate of the two 720p versions
        Assert.Equal(new Version(720, 3000), Pick(Ladder, 900));   // nothing at exactly 900: the best below it
        Assert.Equal(new Version(360, 600), Pick(Ladder, 240));    // everything is larger: the smallest, not nothing
        Assert.Null(Pick(Array.Empty<Version>(), 720));
    }

    [Fact]
    public void Without_stated_sizes_the_highest_data_rate_wins()
    {
        var unsized = new[] { new Version(0, 800), new Version(0, 2500) };
        Assert.Equal(new Version(0, 2500), Pick(unsized, 720));
    }

    [Fact]
    public void Offered_sizes_are_listed_once_each_largest_first()
    {
        var summary = StreamQualities.Summarize(Ladder.Select(v => (v.Height, v.Bandwidth)));
        Assert.Equal(new[] { 2160, 1080, 720, 360 }, summary.Select(q => q.Height).ToArray());
        Assert.Equal(3000, summary.Single(q => q.Height == 720).Bandwidth);
        Assert.Equal("720p  ·  2.4 Mbps", new StreamQuality(720, 2_400_000).Label);
        Assert.Equal("Standard", new StreamQuality(0, 0).Label);
    }

    private static Route Text(string text) => new() { Body = Encoding.UTF8.GetBytes(text) };

    private static TestServer TwoQualityStream(out byte[] low, out byte[] high)
    {
        var server = new TestServer();
        low = TestData.Random(30_000, seed: 301);
        high = TestData.Random(90_000, seed: 302);
        server.Routes["/q/master.m3u8"] = Text(
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=600000,RESOLUTION=640x360\nlow.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080\nhigh.m3u8\n");
        server.Routes["/q/low.m3u8"] = Text("#EXTM3U\n#EXTINF:4,\nlow.ts\n#EXT-X-ENDLIST\n");
        server.Routes["/q/high.m3u8"] = Text("#EXTM3U\n#EXTINF:4,\nhigh.ts\n#EXT-X-ENDLIST\n");
        server.Routes["/q/low.ts"] = new Route { Body = low };
        server.Routes["/q/high.ts"] = new Route { Body = high };
        return server;
    }

    [Fact]
    public async Task A_stream_reports_its_sizes_without_being_downloaded()
    {
        using var server = TwoQualityStream(out _, out _);
        using var http = Http.CreateClient();
        var streams = new StreamDownloader(http);

        var hls = await streams.ListQualitiesAsync(server.Url("/q/master.m3u8"), null, new Settings(), CancellationToken.None);
        Assert.Equal(new[] { 1080, 360 }, hls.Select(q => q.Height).ToArray());
        Assert.DoesNotContain(server.Requests, r => r.Path.EndsWith(".ts"));

        server.Routes["/q/film.mpd"] = Text("""
            <MPD type="static"><Period><AdaptationSet mimeType="video/mp4">
              <Representation id="a" bandwidth="900000" height="480"><BaseURL>a.mp4</BaseURL></Representation>
              <Representation id="b" bandwidth="2500000" height="720"><BaseURL>b.mp4</BaseURL></Representation>
            </AdaptationSet></Period></MPD>
            """);
        var dash = await streams.ListQualitiesAsync(server.Url("/q/film.mpd"), null, new Settings(), CancellationToken.None);
        Assert.Equal(new[] { 720, 480 }, dash.Select(q => q.Height).ToArray());

        var single = await streams.ListQualitiesAsync(server.Url("/q/low.m3u8"), null, new Settings(), CancellationToken.None);
        Assert.Equal("Standard", single.Single().Label);

        server.Routes["/q/page.html"] = Text("hello");
        await Assert.ThrowsAsync<DownloadFailedException>(() => streams.ListQualitiesAsync(server.Url("/q/page.html"), null, new Settings(), CancellationToken.None));
    }

    [Theory]
    [InlineData(null, 0, "high")]   // nothing chosen anywhere: best
    [InlineData(360, 0, "low")]     // chosen for this download
    [InlineData(null, 480, "low")]  // the setting applies when the download does not say
    [InlineData(0, 480, "high")]    // "best" chosen for this download overrides the setting
    public async Task The_chosen_quality_decides_which_version_is_downloaded(int? forDownload, int setting, string expected)
    {
        using var server = TwoQualityStream(out var low, out var high);
        using var dir = new TempDirectory();
        using var manager = new DownloadManager(Path.Combine(dir.Path, "data"));
        var settings = manager.Settings;
        settings.DefaultDirectory = Path.Combine(dir.Path, "out");
        settings.PreferredStreamHeight = setting;
        settings.SaveStreamsAsMp4 = false; // random bytes, not real video
        manager.UpdateSettings(settings);

        var item = manager.Add(new AddRequest(server.Url("/q/master.m3u8"), FileName: "show", Kind: DownloadKind.Hls, MaxStreamHeight: forDownload), startNow: true);
        await TestData.WaitUntilAsync(() => item.State is DownloadState.Completed or DownloadState.Failed, what: $"the stream ({item.Error})");

        Assert.True(item.State == DownloadState.Completed, item.Error);
        Assert.Equal(expected == "low" ? low : high, await File.ReadAllBytesAsync(item.FinalPath));
        Assert.StartsWith(expected == "low" ? "360p" : "1080p", item.QualityLabel);
        Assert.DoesNotContain(server.Requests, r => r.Path == (expected == "low" ? "/q/high.ts" : "/q/low.ts"));
    }
}

public class ListAndSetupTests
{
    [Fact]
    public void A_download_already_in_the_list_can_be_found_by_its_address()
    {
        using var dir = new TempDirectory();
        using var manager = new DownloadManager(Path.Combine(dir.Path, "data"));
        Assert.Null(manager.FindByUrl("https://e.test/a.zip"));

        var first = manager.Add(new AddRequest("https://e.test/a.zip"), startNow: false);
        Assert.Same(first, manager.FindByUrl(" https://e.test/a.zip "));
        Assert.Null(manager.FindByUrl("https://e.test/A.zip")); // paths are case-sensitive on most servers
        Assert.Null(manager.FindByUrl("not an address"));

        var second = manager.Add(new AddRequest("https://e.test/a.zip"), startNow: false);
        Assert.Same(second, manager.FindByUrl("https://e.test/a.zip"));
        manager.Remove(second.Id, deleteFiles: false);
        Assert.Same(first, manager.FindByUrl("https://e.test/a.zip"));
    }

    [Fact]
    public void A_list_of_links_travels_in_one_message()
    {
        var request = new IpcRequest { Type = "addMany", Referrer = "https://e.test/page", Urls = new List<string> { "https://e.test/1.pdf", "https://e.test/2.pdf" } };
        var copy = JsonSerializer.Deserialize<IpcRequest>(JsonSerializer.Serialize(request, Ipc.Json), Ipc.Json)!;
        Assert.Equal("addMany", copy.Type);
        Assert.Equal(request.Urls, copy.Urls);

        // The browser sends lower-case names.
        var fromBrowser = JsonSerializer.Deserialize<IpcRequest>("""{"type":"addMany","urls":["https://e.test/a"],"referrer":"https://e.test/"}""", Ipc.Json)!;
        Assert.Equal(new[] { "https://e.test/a" }, fromBrowser.Urls);
    }

    [Fact]
    public void The_extension_id_in_the_app_matches_the_extension_itself()
    {
        var folder = AppContext.BaseDirectory;
        while (folder is not null && !File.Exists(Path.Combine(folder, "extension", "manifest.json"))) folder = Path.GetDirectoryName(folder);
        Assert.NotNull(folder);

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder!, "extension", "manifest.json")));
        var key = Convert.FromBase64String(manifest.RootElement.GetProperty("key").GetString()!);
        // Chrome's rule: the first 16 bytes of the key's SHA-256, written with the letters a to p.
        var id = string.Concat(SHA256.HashData(key).Take(16).SelectMany(b => new[] { (char)('a' + (b >> 4)), (char)('a' + (b & 15)) }));
        Assert.Equal(BrowserRegistration.ChromeExtensionId, id);
    }

    [Fact]
    public void Browser_registration_is_written_reported_and_removed_only_for_its_own_folder()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        var prefix = $@"Software\AWXDownloaderTests\{Guid.NewGuid():N}\"; // never the real browser keys
        var here = Directory.CreateDirectory(Path.Combine(dir.Path, "here")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(dir.Path, "elsewhere")).FullName;
        try
        {
            Assert.Throws<FileNotFoundException>(() => BrowserRegistration.Register(here, prefix)); // no helper yet
            File.WriteAllText(Path.Combine(here, BrowserRegistration.HelperFileName), "");
            File.WriteAllText(Path.Combine(elsewhere, BrowserRegistration.HelperFileName), "");
            Assert.All(BrowserRegistration.Status(here, prefix), s => Assert.False(s.Registered));

            BrowserRegistration.Register(here, prefix);
            var status = BrowserRegistration.Status(here, prefix);
            Assert.Equal(new[] { "Chrome", "Edge" }, status.Select(s => s.Browser).ToArray());
            Assert.All(status, s => Assert.True(s.Registered && s.PointsHere));

            var bytes = File.ReadAllBytes(BrowserRegistration.ManifestPath(here));
            Assert.Equal((byte)'{', bytes[0]); // no byte-order mark
            using var manifest = JsonDocument.Parse(bytes);
            Assert.Equal(BrowserRegistration.HostName, manifest.RootElement.GetProperty("name").GetString());
            Assert.Equal(Path.Combine(here, BrowserRegistration.HelperFileName), manifest.RootElement.GetProperty("path").GetString());
            Assert.Equal($"chrome-extension://{BrowserRegistration.ChromeExtensionId}/", manifest.RootElement.GetProperty("allowed_origins")[0].GetString());

            // Another copy takes over the registration; removing the first copy must leave that alone.
            BrowserRegistration.Register(elsewhere, prefix);
            Assert.All(BrowserRegistration.Status(here, prefix), s => Assert.True(s.Registered && !s.PointsHere));
            BrowserRegistration.Unregister(here, prefix);
            Assert.All(BrowserRegistration.Status(elsewhere, prefix), s => Assert.True(s.Registered && s.PointsHere));

            BrowserRegistration.Unregister(elsewhere, prefix);
            Assert.All(BrowserRegistration.Status(elsewhere, prefix), s => Assert.False(s.Registered));
            Assert.False(File.Exists(BrowserRegistration.ManifestPath(elsewhere)));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(prefix.TrimEnd('\\'), throwOnMissingSubKey: false);
            using var parent = Registry.CurrentUser.OpenSubKey(@"Software\AWXDownloaderTests", writable: true);
            if (parent is { SubKeyCount: 0 }) Registry.CurrentUser.DeleteSubKey(@"Software\AWXDownloaderTests", throwOnMissingSubKey: false);
        }
    }
}

public class ExitRequestTests
{
    [Fact]
    public void An_exit_request_only_applies_to_the_copy_it_came_from()
    {
        using var dir = new TempDirectory();
        var installed = Directory.CreateDirectory(Path.Combine(dir.Path, "Installed")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(dir.Path, "Other")).FullName;

        var fromInstalled = new IpcRequest { Type = "exit", From = installed + Path.DirectorySeparatorChar };
        Assert.True(fromInstalled.ExitAppliesTo(installed));                 // same folder, with or without a trailing slash
        Assert.True(fromInstalled.ExitAppliesTo(installed.ToUpperInvariant())); // Windows paths ignore case
        Assert.False(fromInstalled.ExitAppliesTo(other));                    // a different copy is left running

        // A request that does not say where it came from is never obeyed.
        Assert.False(new IpcRequest { Type = "exit" }.ExitAppliesTo(installed));

        // The sender's folder survives the trip through the pipe's JSON.
        var copy = System.Text.Json.JsonSerializer.Deserialize<IpcRequest>(System.Text.Json.JsonSerializer.Serialize(fromInstalled, Ipc.Json), Ipc.Json)!;
        Assert.True(copy.ExitAppliesTo(installed));
    }
}
