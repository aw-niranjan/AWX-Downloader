using System.Text;
using AWXDownloader.Core;

namespace AWXDownloader.Tests;

public class VirusScanTests
{
    // cmd.exe stands in for a virus scanner: its exit code is whatever the test tells it to return.
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static Settings FakeScanner(string arguments) => new() { ScanAfterDownload = true, ScannerPath = Cmd, ScannerArguments = arguments };

    [Fact]
    public async Task A_scanner_that_reports_nothing_means_clean_and_one_that_objects_means_a_threat()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        var file = Path.Combine(dir.Path, "my file.zip");
        await File.WriteAllTextAsync(file, "x");

        // The scanner really receives the file's path: it exits 0 only if that file exists.
        var exists = "/c if exist {file} (exit 0) else (exit 9)".Replace("{file}", "\"{file}\"");
        Assert.Equal(ScanStatus.Clean, (await VirusScanner.ScanAsync(file, FakeScanner(exists), CancellationToken.None)).Status);

        var (status, note) = await VirusScanner.ScanAsync(file, FakeScanner("/c exit 3"), CancellationToken.None);
        Assert.Equal(ScanStatus.ThreatReported, status);
        Assert.Contains("Do not open it", note);
    }

    [Fact]
    public async Task Problems_running_the_scan_are_reported_as_such_not_as_clean()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        var file = Path.Combine(dir.Path, "a.zip");
        await File.WriteAllTextAsync(file, "x");

        var missingScanner = new Settings { ScannerPath = Path.Combine(dir.Path, "no-such-scanner.exe") };
        Assert.Equal(ScanStatus.Failed, (await VirusScanner.ScanAsync(file, missingScanner, CancellationToken.None)).Status);

        var gone = await VirusScanner.ScanAsync(Path.Combine(dir.Path, "removed.zip"), FakeScanner("/c exit 0"), CancellationToken.None);
        Assert.Equal(ScanStatus.Failed, gone.Status);
        Assert.Contains("antivirus", gone.Note);

        var previous = VirusScanner.Timeout;
        VirusScanner.Timeout = TimeSpan.FromMilliseconds(400);
        try
        {
            var slow = await VirusScanner.ScanAsync(file, FakeScanner("/c ping -n 30 127.0.0.1 >nul"), CancellationToken.None);
            Assert.Equal(ScanStatus.Failed, slow.Status);
            Assert.Contains("too long", slow.Note);
        }
        finally
        {
            VirusScanner.Timeout = previous;
        }
    }

    [Theory]
    [InlineData("/c exit 0", ScanStatus.Clean)]
    [InlineData("/c exit 5", ScanStatus.ThreatReported)]
    public async Task Finished_downloads_are_scanned_when_the_setting_is_on(string scannerArguments, ScanStatus expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var server = new TestServer();
        using var dir = new TempDirectory();
        server.Routes["/tool.exe"] = new Route { Body = TestData.Random(50_000) };

        using var manager = new DownloadManager(Path.Combine(dir.Path, "data"));
        var settings = manager.Settings;
        settings.DefaultDirectory = Path.Combine(dir.Path, "out");
        settings.ScanAfterDownload = true;
        settings.ScannerPath = Cmd;
        settings.ScannerArguments = scannerArguments;
        manager.UpdateSettings(settings);
        DownloadItem? scanned = null;
        manager.ItemScanned += item => scanned = item;

        var item = manager.Add(new AddRequest(server.Url("/tool.exe")), startNow: true);
        await TestData.WaitUntilAsync(() => scanned is not null, what: $"the scan (state {item.State}, {item.Error})");

        Assert.Same(item, scanned);
        Assert.Equal(DownloadState.Completed, item.State); // the download itself is still a success
        Assert.Equal(expected, item.ScanStatus);
        Assert.True(File.Exists(item.FinalPath));           // reported, never deleted by us
    }

    [Fact]
    public async Task Nothing_is_scanned_when_the_setting_is_off()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        server.Routes["/a.zip"] = new Route { Body = TestData.Random(20_000) };
        using var manager = new DownloadManager(Path.Combine(dir.Path, "data"));
        var settings = manager.Settings;
        settings.DefaultDirectory = Path.Combine(dir.Path, "out");
        manager.UpdateSettings(settings);

        var item = manager.Add(new AddRequest(server.Url("/a.zip")), startNow: true);
        await TestData.WaitUntilAsync(() => item.State == DownloadState.Completed);
        await Task.Delay(300);
        Assert.Equal(ScanStatus.NotScanned, item.ScanStatus);
    }
}

public class SiteMirrorTests
{
    private static Route Html(string html, string type = "text/html; charset=utf-8") => new() { Body = Encoding.UTF8.GetBytes(html), ContentType = type, SupportsRanges = false };

    private static TestServer Site(out byte[] logo, out byte[] font)
    {
        var server = new TestServer();
        logo = TestData.Random(3000, seed: 401);
        font = TestData.Random(2000, seed: 402);
        server.Routes["/"] = Html("""
            <html><head><link rel="stylesheet" href="/css/site.css"><script src="js/app.js"></script></head><body>
            <img src="/img/logo.png" alt="logo"> <a href="/about/">About</a> <a href="news.php?id=7#top">News</a>
            <a href="/private/plans.html">Private</a> <a href="https://elsewhere.test/page.html">Elsewhere</a>
            <a href="/files/report.pdf">A document</a> <a href="mailto:hi@site.test">Mail</a> <a href="#top">Top</a>
            </body></html>
            """);
        server.Routes["/about/"] = Html("""<html><body><h1>Über uns</h1><a href="../">Home</a> <a href="team.html">Team</a> <img src="../img/logo.png"></body></html>""");
        server.Routes["/about/team.html"] = Html("""<html><body>Team <a href="/">Home</a></body></html>""");
        server.Routes["/news.php"] = Html("""<html><body>News <a href="/">Home</a></body></html>""");
        server.Routes["/private/plans.html"] = Html("<html><body>secret</body></html>");
        server.Routes["/css/site.css"] = new Route { Body = Encoding.UTF8.GetBytes("@font-face { src: url('../fonts/a.woff2'); } body { background: url(data:image/png;base64,AAAA); }"), ContentType = "text/css", SupportsRanges = false };
        server.Routes["/js/app.js"] = new Route { Body = Encoding.UTF8.GetBytes("console.log('hi')"), ContentType = "text/javascript", SupportsRanges = false };
        server.Routes["/img/logo.png"] = new Route { Body = logo, ContentType = "image/png" };
        server.Routes["/fonts/a.woff2"] = new Route { Body = font, ContentType = "font/woff2" };
        server.Routes["/robots.txt"] = new Route { Body = Encoding.UTF8.GetBytes("User-agent: *\nDisallow: /private/\n"), ContentType = "text/plain", SupportsRanges = false };
        return server;
    }

    [Fact]
    public async Task A_site_is_saved_with_its_files_and_links_that_work_offline()
    {
        using var server = Site(out var logo, out var font);
        using var dir = new TempDirectory();
        using var mirror = new SiteMirror(Http.CreateClient()) { PageDelay = TimeSpan.Zero };

        var result = await mirror.RunAsync(new MirrorOptions(server.Url("/"), dir.Path, Depth: 2), null, CancellationToken.None);

        var site = Path.Combine(dir.Path, $"127.0.0.1_{server.Port}");
        Assert.Equal(Path.Combine(site, "index.html"), result.StartFile);
        Assert.Equal(4, result.Pages); // home, about, team, news
        Assert.Equal(4, result.Files); // stylesheet, script, logo, font
        Assert.Equal(logo, await File.ReadAllBytesAsync(Path.Combine(site, "img", "logo.png")));
        Assert.Equal(font, await File.ReadAllBytesAsync(Path.Combine(site, "fonts", "a.woff2")));

        var home = await File.ReadAllTextAsync(result.StartFile);
        Assert.Contains("href=\"css/site.css\"", home);
        Assert.Contains("src=\"js/app.js\"", home);
        Assert.Contains("src=\"img/logo.png\"", home);
        Assert.Contains("href=\"about/index.html\"", home);
        Assert.Matches("href=\"news\\.php\\.[0-9a-f]{8}\\.html#top\"", home);    // a page with a query keeps its own file, and its #anchor
        Assert.Contains("href=\"https://elsewhere.test/page.html\"", home);      // other sites are linked, not copied
        Assert.Contains($"href=\"{server.Url("/files/report.pdf")}\"", home);     // documents are linked, not copied
        Assert.Contains("href=\"mailto:hi@site.test\"", home);
        Assert.Contains("href=\"#top\"", home);

        var about = await File.ReadAllTextAsync(Path.Combine(site, "about", "index.html"));
        Assert.Contains("Über uns", about);                                       // text survives in its original encoding
        Assert.Contains("href=\"../index.html\"", about);
        Assert.Contains("href=\"team.html\"", about);
        Assert.Contains("src=\"../img/logo.png\"", about);

        var css = await File.ReadAllTextAsync(Path.Combine(site, "css", "site.css"));
        Assert.Contains("url(\"../fonts/a.woff2\")", css);
        Assert.Contains("url(data:image/png;base64,AAAA)", css);                  // embedded data is left alone

        // robots.txt asked crawlers to keep out of /private/, so it was never requested.
        Assert.DoesNotContain(server.Requests, r => r.Path.StartsWith("/private/"));
        Assert.DoesNotContain(server.Requests, r => r.Path == "/files/report.pdf");
        Assert.Equal(1, server.Requests.Count(r => r.Path == "/img/logo.png")); // used by two pages, fetched once
    }

    [Fact]
    public async Task Depth_and_page_limits_are_respected()
    {
        using var server = Site(out _, out _);
        using var dir = new TempDirectory();
        using var mirror = new SiteMirror(Http.CreateClient()) { PageDelay = TimeSpan.Zero };

        var onePage = await mirror.RunAsync(new MirrorOptions(server.Url("/"), Path.Combine(dir.Path, "a"), Depth: 0), null, CancellationToken.None);
        Assert.Equal(1, onePage.Pages);
        Assert.Contains($"href=\"{server.Url("/about/")}\"", await File.ReadAllTextAsync(onePage.StartFile)); // not copied, so still a web link

        var noAssets = await mirror.RunAsync(new MirrorOptions(server.Url("/"), Path.Combine(dir.Path, "b"), Depth: 0, IncludeAssets: false), null, CancellationToken.None);
        Assert.Equal(0, noAssets.Files);

        var capped = await mirror.RunAsync(new MirrorOptions(server.Url("/"), Path.Combine(dir.Path, "c"), Depth: 5, MaxPages: 2), null, CancellationToken.None);
        Assert.Equal(2, capped.Pages);
    }

    [Theory]
    [InlineData("https://site.test/", "site.test/index.html")]
    [InlineData("https://site.test/docs", "site.test/docs.html")]
    [InlineData("https://site.test/docs/", "site.test/docs/index.html")]
    [InlineData("https://site.test:8443/a/b.htm", "site.test_8443/a/b.htm")]
    [InlineData("https://site.test/a/../../../Windows/x.html", "site.test/Windows/x.html")]
    [InlineData("https://site.test/%2e%2e/%2e%2e/escape.html", "site.test/escape.html")]
    [InlineData("https://site.test/a%5C..%5C..%5Cb.html", "site.test/b.html")]
    public void Saved_files_always_stay_inside_the_chosen_folder(string url, string expected)
    {
        using var dir = new TempDirectory();
        var path = SiteMirror.LocalPath(dir.Path, new Uri(url), isPage: true);
        Assert.Equal(Path.Combine(dir.Path, expected.Replace('/', Path.DirectorySeparatorChar)), path);
        Assert.StartsWith(dir.Path + Path.DirectorySeparatorChar, path);
    }

    [Fact]
    public void Queries_and_very_long_addresses_get_their_own_files()
    {
        using var dir = new TempDirectory();
        var a = SiteMirror.LocalPath(dir.Path, new Uri("https://site.test/list.php?page=1"), isPage: true);
        var b = SiteMirror.LocalPath(dir.Path, new Uri("https://site.test/list.php?page=2"), isPage: true);
        Assert.NotEqual(a, b);
        Assert.EndsWith(".html", a);

        var lengthy = SiteMirror.LocalPath(dir.Path, new Uri("https://site.test/" + string.Join('/', Enumerable.Repeat(new string('x', 60), 8)) + "/pic.png"), isPage: false);
        Assert.True(lengthy.Length <= 240);
        Assert.EndsWith(".png", lengthy);
    }

    [Fact]
    public async Task Bad_input_is_refused_before_anything_is_written()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var mirror = new SiteMirror(Http.CreateClient());
        server.Routes["/file.bin"] = new Route { Body = TestData.Random(100) };

        await Assert.ThrowsAsync<ArgumentException>(() => mirror.RunAsync(new MirrorOptions("ftp://site.test/", dir.Path, 1), null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => mirror.RunAsync(new MirrorOptions(server.Url("/"), "relative\\folder", 1), null, CancellationToken.None));
        await Assert.ThrowsAsync<DownloadFailedException>(() => mirror.RunAsync(new MirrorOptions(server.Url("/file.bin"), dir.Path, 1), null, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(dir.Path, "*", SearchOption.AllDirectories));
    }
}
