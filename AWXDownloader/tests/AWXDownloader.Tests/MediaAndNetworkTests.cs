using System.Diagnostics;
using System.Text;
using AWXDownloader.Core;

namespace AWXDownloader.Tests;

/// <summary>ffmpeg for the tests: the AWX_TEST_FFMPEG variable, else whatever the app itself would find.</summary>
public static class TestFfmpeg
{
    public static readonly string? Path = Find();

    private static string? Find()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("AWX_TEST_FFMPEG");
        return !string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment) ? fromEnvironment : Ffmpeg.Locate(new Settings());
    }

    public static Task RunAsync(params string[] arguments) => Ffmpeg.RunAsync(Path!, arguments, null, CancellationToken.None);

    /// <summary>What ffmpeg reports about a file's streams, for example "Video: h264" and "Audio: aac".</summary>
    public static string Describe(string file)
    {
        var start = new ProcessStartInfo(Path!) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-hide_banner", "-i", file }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var text = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return text;
    }
}

/// <summary>A test that needs ffmpeg. It is reported as skipped, not passed, when ffmpeg is unavailable.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (TestFfmpeg.Path is null) Skip = "ffmpeg was not found. Put it on the PATH or set AWX_TEST_FFMPEG to its full path.";
    }
}

public class DashParserTests
{
    private static readonly Uri Manifest = new("https://cdn.example.test/show/manifest.mpd");

    [Fact]
    public void Numbered_template_is_expanded_from_the_stream_length()
    {
        const string xml = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT9.5S">
              <Period>
                <AdaptationSet mimeType="video/mp4">
                  <SegmentTemplate timescale="1000" duration="4000" startNumber="5" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/seg-$Number%04d$.m4s"/>
                  <Representation id="v720" bandwidth="2000000" height="720"/>
                  <Representation id="v360" bandwidth="600000" height="360"/>
                </AdaptationSet>
                <AdaptationSet contentType="text" mimeType="application/ttml+xml"><Representation id="subs" bandwidth="1"/></AdaptationSet>
              </Period>
            </MPD>
            """;
        var manifest = DashParser.Parse(xml, Manifest);

        Assert.False(manifest.Live);
        Assert.Equal(2, manifest.Video.Count);
        Assert.Empty(manifest.Audio); // subtitles are not a track we download
        var best = manifest.Video.Single(v => v.Height == 720);
        Assert.Equal(new[]
        {
            "https://cdn.example.test/show/v720/init.mp4",
            "https://cdn.example.test/show/v720/seg-0005.m4s",
            "https://cdn.example.test/show/v720/seg-0006.m4s",
            "https://cdn.example.test/show/v720/seg-0007.m4s", // 9.5 s in 4 s pieces is three segments
        }, best.Parts.Select(p => p.Uri.ToString()).ToArray());
        Assert.Equal(".mp4", best.Extension);
    }

    [Fact]
    public void Timeline_template_uses_times_and_repeats()
    {
        const string xml = """
            <MPD type="static" mediaPresentationDuration="PT20S">
              <BaseURL>https://media.example.test/a/</BaseURL>
              <Period>
                <AdaptationSet contentType="audio" mimeType="audio/mp4">
                  <Representation id="a1" bandwidth="128000">
                    <SegmentTemplate timescale="10" media="t$Time$-b$Bandwidth$.m4s">
                      <SegmentTimeline><S t="100" d="40" r="2"/><S d="15"/><S d="40" r="-1"/></SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        var audio = DashParser.Parse(xml, Manifest).Audio.Single();

        // Three of 40 from t=100, one of 15, then 40s repeated to the 20-second end (t reaches 200).
        Assert.Equal(new[] { "t100", "t140", "t180", "t220", "t235" },
            audio.Parts.Select(p => p.Uri.Segments.Last().Split('-')[0]).ToArray());
        Assert.All(audio.Parts, p => Assert.StartsWith("https://media.example.test/a/", p.Uri.ToString()));
        Assert.EndsWith("-b128000.m4s", audio.Parts[0].Uri.ToString());
        Assert.Equal(".m4a", audio.Extension);
    }

    [Fact]
    public void Segment_lists_single_files_protection_and_live_are_recognised()
    {
        const string xml = """
            <MPD type="dynamic">
              <Period>
                <AdaptationSet mimeType="video/webm">
                  <ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011"/>
                  <Representation id="v" bandwidth="1" height="1080"><BaseURL>video.webm</BaseURL></Representation>
                </AdaptationSet>
                <AdaptationSet mimeType="audio/mp4">
                  <Representation id="a" bandwidth="1">
                    <BaseURL>audio.m4a</BaseURL>
                    <SegmentList><Initialization range="0-99"/><SegmentURL mediaRange="100-599"/><SegmentURL mediaRange="600-999"/></SegmentList>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        var manifest = DashParser.Parse(xml, Manifest);

        Assert.True(manifest.Live);
        var video = manifest.Video.Single();
        Assert.True(video.Protected);
        Assert.Equal("https://cdn.example.test/show/video.webm", video.Parts.Single().Uri.ToString());
        Assert.Equal(".webm", video.Extension);

        var audio = manifest.Audio.Single();
        Assert.False(audio.Protected);
        Assert.Equal(new (long?, long?)[] { (0, 100), (100, 500), (600, 400) }, audio.Parts.Select(p => (p.Offset, p.Length)).ToArray());
    }

    [Fact]
    public void Things_that_are_not_manifests_are_rejected()
    {
        Assert.Throws<DownloadFailedException>(() => DashParser.Parse("<html><body>Not found</body></html>", Manifest));
        Assert.Throws<DownloadFailedException>(() => DashParser.Parse("<MPD><Period>", Manifest));
        Assert.Throws<DownloadFailedException>(() => DashParser.Parse("<!DOCTYPE x [<!ENTITY a 'b'>]><MPD/>", Manifest));
    }
}

public class StreamAndConversionTests
{
    private static DownloadContext Context(DownloadItem item, Action<Settings>? configure = null)
    {
        var settings = new Settings { ConnectionsPerDownload = 4, MaxRetries = 3, FfmpegPath = TestFfmpeg.Path ?? "" };
        configure?.Invoke(settings);
        return new DownloadContext { Item = item, Settings = settings, Limiter = new RateLimiter(), Checkpoint = flush => flush() };
    }

    private static void Serve(TestServer server, string prefix, string directory)
    {
        foreach (var file in Directory.GetFiles(directory))
            server.Routes[prefix + Path.GetFileName(file)] = new Route { Body = File.ReadAllBytes(file) };
    }

    private static Route Text(string text) => new() { Body = Encoding.UTF8.GetBytes(text) };

    private const string TwoTrackManifest = """
        <MPD type="static" mediaPresentationDuration="PT2S"><Period>
          <AdaptationSet mimeType="video/mp4"><Representation id="v" bandwidth="1" height="120"><BaseURL>v.mp4</BaseURL></Representation></AdaptationSet>
          <AdaptationSet mimeType="audio/mp4"><Representation id="a" bandwidth="1"><BaseURL>a.m4a</BaseURL></Representation></AdaptationSet>
        </Period></MPD>
        """;

    [Fact]
    public async Task Dash_with_separate_picture_and_sound_says_it_needs_ffmpeg_when_there_is_none()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var http = Http.CreateClient();
        server.Routes["/d/manifest.mpd"] = Text(TwoTrackManifest);

        var item = new DownloadItem { Url = server.Url("/d/manifest.mpd"), Kind = DownloadKind.Dash, Directory = dir.Path, FileName = "film" };
        // A path that does not exist means "no ffmpeg", whatever is installed on this machine.
        var context = Context(item, s => s.FfmpegPath = Path.Combine(dir.Path, "missing-ffmpeg.exe"));

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => new StreamDownloader(http).RunAsync(context, CancellationToken.None));
        Assert.Contains("ffmpeg", error.Message);
        Assert.DoesNotContain(server.Requests, r => r.Path.EndsWith(".mp4")); // refused before downloading anything
    }

    [Fact]
    public async Task Copy_protected_dash_is_refused()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var http = Http.CreateClient();
        server.Routes["/p.mpd"] = Text("""
            <MPD type="static"><Period><AdaptationSet mimeType="video/mp4">
              <ContentProtection schemeIdUri="urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed"/>
              <Representation id="v" bandwidth="1"><BaseURL>v.mp4</BaseURL></Representation>
            </AdaptationSet></Period></MPD>
            """);

        var item = new DownloadItem { Url = server.Url("/p.mpd"), Kind = DownloadKind.Dash, Directory = dir.Path, FileName = "film" };
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => new StreamDownloader(http).RunAsync(Context(item), CancellationToken.None));
        Assert.Contains("DRM", error.Message);
    }

    [FfmpegFact]
    public async Task Dash_tracks_are_downloaded_and_joined_into_one_playable_file()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var http = Http.CreateClient();
        var source = Directory.CreateDirectory(Path.Combine(dir.Path, "source")).FullName;
        await TestFfmpeg.RunAsync("-f", "lavfi", "-i", "testsrc=duration=2:size=160x120:rate=10", "-c:v", "libx264", "-pix_fmt", "yuv420p", Path.Combine(source, "v.mp4"));
        await TestFfmpeg.RunAsync("-f", "lavfi", "-i", "sine=frequency=440:duration=2", "-c:a", "aac", Path.Combine(source, "a.m4a"));
        Serve(server, "/d/", source);
        server.Routes["/d/manifest.mpd"] = Text(TwoTrackManifest);

        var item = new DownloadItem { Url = server.Url("/d/manifest.mpd"), Kind = DownloadKind.Dash, Directory = Path.Combine(dir.Path, "out"), FileName = "My Film" };
        await new StreamDownloader(http).RunAsync(Context(item), CancellationToken.None);

        Assert.Equal("My Film.mp4", item.FileName);
        var streams = TestFfmpeg.Describe(item.FinalPath);
        Assert.Contains("Video: h264", streams);
        Assert.Contains("Audio: aac", streams);
        Assert.False(Directory.Exists(item.PartsDirectory)); // working files are cleaned up
        Assert.Equal(new FileInfo(item.FinalPath).Length, item.TotalBytes);
    }

    [FfmpegFact]
    public async Task A_real_segmented_dash_stream_made_by_ffmpeg_downloads_whole()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var source = Directory.CreateDirectory(Path.Combine(dir.Path, "source")).FullName;
        // ffmpeg's own DASH packager: an init file plus numbered segments per track, described by a timeline.
        await TestFfmpeg.RunAsync("-f", "lavfi", "-i", "testsrc=duration=4:size=160x120:rate=10", "-f", "lavfi", "-i", "sine=frequency=330:duration=4",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "10", "-c:a", "aac", "-f", "dash", "-seg_duration", "1",
            "-use_template", "1", "-use_timeline", "1",
            // Forward slashes: with backslashes ffmpeg's DASH packager writes its segments to the current folder instead.
            Path.Combine(source, "manifest.mpd").Replace('\\', '/'));
        Serve(server, "/s/", source);
        Assert.True(Directory.GetFiles(source, "*.m4s").Length >= 6, "expected several segments per track");

        using var manager = new DownloadManager(Path.Combine(dir.Path, "data"));
        var settings = manager.Settings;
        settings.DefaultDirectory = Path.Combine(dir.Path, "out");
        settings.FfmpegPath = TestFfmpeg.Path!;
        manager.UpdateSettings(settings);

        var item = manager.Add(new AddRequest(server.Url("/s/manifest.mpd"), FileName: "Clip", Kind: DownloadKind.Dash), startNow: true);
        await TestData.WaitUntilAsync(() => item.State is DownloadState.Completed or DownloadState.Failed, what: $"the stream ({item.Error})");

        Assert.True(item.State == DownloadState.Completed, item.Error);
        Assert.Equal("Clip.mp4", item.FileName);
        Assert.Equal("Video", item.Category);
        Assert.Equal(Path.Combine(dir.Path, "out", "Video"), item.Directory);
        var streams = TestFfmpeg.Describe(item.FinalPath);
        Assert.Contains("Video: h264", streams);
        Assert.Contains("Audio: aac", streams);
        Assert.Matches(@"Duration: 00:00:0[34]", streams); // the whole four seconds, not a fragment
        Assert.Equal(item.PartsTotal, item.PartsDone);
    }

    [FfmpegFact]
    public async Task Hls_with_a_separate_audio_playlist_is_joined_and_plain_hls_is_repackaged_as_mp4()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var http = Http.CreateClient();
        var source = Directory.CreateDirectory(Path.Combine(dir.Path, "source")).FullName;
        await TestFfmpeg.RunAsync("-f", "lavfi", "-i", "testsrc=duration=3:size=160x120:rate=10", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "10",
            "-f", "hls", "-hls_time", "1", "-hls_playlist_type", "vod", Path.Combine(source, "video.m3u8"));
        await TestFfmpeg.RunAsync("-f", "lavfi", "-i", "sine=frequency=550:duration=3", "-c:a", "aac",
            "-f", "hls", "-hls_time", "1", "-hls_playlist_type", "vod", Path.Combine(source, "audio.m3u8"));
        Serve(server, "/h/", source);
        server.Routes["/h/master.m3u8"] = Text(
            "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"snd\",NAME=\"English\",DEFAULT=YES,URI=\"audio.m3u8\"\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=500000,AUDIO=\"snd\"\nvideo.m3u8\n");

        // Picture and sound in separate playlists: both are fetched and merged.
        var joined = new DownloadItem { Url = server.Url("/h/master.m3u8"), Kind = DownloadKind.Hls, Directory = Path.Combine(dir.Path, "a"), FileName = "Talk" };
        await new StreamDownloader(http).RunAsync(Context(joined), CancellationToken.None);
        Assert.Equal("Talk.mp4", joined.FileName);
        var streams = TestFfmpeg.Describe(joined.FinalPath);
        Assert.Contains("Video: h264", streams);
        Assert.Contains("Audio: aac", streams);
        Assert.Null(joined.Note);

        // The same stream without ffmpeg: the picture alone, with a note saying why there is no sound.
        var silent = new DownloadItem { Url = server.Url("/h/master.m3u8"), Kind = DownloadKind.Hls, Directory = Path.Combine(dir.Path, "b"), FileName = "Talk" };
        await new StreamDownloader(http).RunAsync(Context(silent, s => s.FfmpegPath = Path.Combine(dir.Path, "missing.exe")), CancellationToken.None);
        Assert.Equal("Talk.ts", silent.FileName);
        Assert.Contains("ffmpeg", silent.Note);

        // A single-playlist stream is repackaged from .ts to .mp4, unless that is switched off.
        var repackaged = new DownloadItem { Url = server.Url("/h/video.m3u8"), Kind = DownloadKind.Hls, Directory = Path.Combine(dir.Path, "c"), FileName = "Picture" };
        await new StreamDownloader(http).RunAsync(Context(repackaged), CancellationToken.None);
        Assert.Equal("Picture.mp4", repackaged.FileName);
        Assert.Contains("Video: h264", TestFfmpeg.Describe(repackaged.FinalPath));

        var asReceived = new DownloadItem { Url = server.Url("/h/video.m3u8"), Kind = DownloadKind.Hls, Directory = Path.Combine(dir.Path, "d"), FileName = "Picture" };
        await new StreamDownloader(http).RunAsync(Context(asReceived, s => s.SaveStreamsAsMp4 = false), CancellationToken.None);
        Assert.Equal("Picture.ts", asReceived.FileName);
    }

    [FfmpegFact]
    public async Task Converting_keeps_the_original_and_reports_progress()
    {
        using var dir = new TempDirectory();
        var input = Path.Combine(dir.Path, "clip.mkv");
        await TestFfmpeg.RunAsync("-f", "lavfi", "-i", "testsrc=duration=3:size=160x120:rate=10", "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", input);

        var reported = new List<double>();
        var progress = new Progress<double>(value => { lock (reported) reported.Add(value); });
        var mp3 = await Ffmpeg.ConvertAsync(TestFfmpeg.Path!, input, ConversionPreset.Mp3Audio, progress, CancellationToken.None);
        var mp4 = await Ffmpeg.ConvertAsync(TestFfmpeg.Path!, input, ConversionPreset.Mp4Video, null, CancellationToken.None);
        var again = await Ffmpeg.ConvertAsync(TestFfmpeg.Path!, input, ConversionPreset.Mp4Repackage, null, CancellationToken.None);

        Assert.True(File.Exists(input));
        Assert.Equal(Path.Combine(dir.Path, "clip.mp3"), mp3);
        Assert.Contains("Audio: mp3", TestFfmpeg.Describe(mp3));
        Assert.DoesNotContain("Video:", TestFfmpeg.Describe(mp3));
        Assert.Equal(Path.Combine(dir.Path, "clip.mp4"), mp4);
        Assert.Equal(Path.Combine(dir.Path, "clip (1).mp4"), again); // never overwrites an existing file
        Assert.Empty(Directory.GetFiles(dir.Path, "*.converting*"));

        await Task.Delay(200); // Progress<T> delivers on the thread pool
        lock (reported) Assert.Contains(1.0, reported);
    }

    [FfmpegFact]
    public async Task A_failed_or_cancelled_conversion_leaves_no_partial_file()
    {
        using var dir = new TempDirectory();
        var notMedia = Path.Combine(dir.Path, "notes.txt");
        await File.WriteAllTextAsync(notMedia, "this is not a video");

        var error = await Assert.ThrowsAsync<DownloadFailedException>(() =>
            Ffmpeg.ConvertAsync(TestFfmpeg.Path!, notMedia, ConversionPreset.Mp3Audio, null, CancellationToken.None));
        Assert.Contains("ffmpeg could not finish", error.Message);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Ffmpeg.ConvertAsync(TestFfmpeg.Path!, notMedia, ConversionPreset.Mp3Audio, null, cancelled.Token));

        Assert.Equal(new[] { notMedia }, Directory.GetFiles(dir.Path));
    }
}

public class NetworkTests
{
    private static string Basic(string user, string password) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));

    private static DownloadManager NewManager(TempDirectory dir, Action<Settings> configure)
    {
        var manager = new DownloadManager(Path.Combine(dir.Path, "data"));
        var settings = manager.Settings;
        settings.DefaultDirectory = Path.Combine(dir.Path, "out");
        settings.MaxRetries = 2;
        configure(settings);
        manager.UpdateSettings(settings);
        return manager;
    }

    [Fact]
    public void Saved_passwords_are_encrypted_and_readable_only_through_the_app()
    {
        var stored = Secret.Protect("pä$$word 1");
        Assert.DoesNotContain("word", stored);
        Assert.Equal("pä$$word 1", Secret.Unprotect(stored));
        Assert.Equal("", Secret.Protect(""));
        Assert.Equal("", Secret.Unprotect("not-a-protected-value"));
        Assert.Equal("", Secret.Unprotect(null));
    }

    [Theory]
    [InlineData("example.com", "example.com", true)]
    [InlineData("example.com", "files.example.com", true)]
    [InlineData("example.com", "EXAMPLE.com", true)]
    [InlineData("example.com", "notexample.com", false)]
    [InlineData("example.com", "example.com.evil.test", false)]
    [InlineData("", "example.com", false)]
    public void A_login_applies_to_its_site_and_subdomains_only(string site, string host, bool expected) =>
        Assert.Equal(expected, new SiteLogin { Host = site }.Matches(host));

    [Theory]
    [InlineData("https://Files.Example.com/downloads/x.zip", "files.example.com")]
    [InlineData("example.com/path", "example.com")]
    [InlineData(" example.com:8443 ", "example.com")]
    public void Pasted_site_addresses_are_reduced_to_the_host(string input, string expected) =>
        Assert.Equal(expected, SiteLogin.NormalizeHost(input));

    [Fact]
    public void A_login_is_sent_to_its_own_site_and_never_to_others()
    {
        var settings = new Settings { Logins = { new SiteLogin { Host = "members.example.test", UserName = "ann", PasswordProtected = Secret.Protect("s3cret") } } };

        using var own = Http.Request(new DownloadItem { Url = "https://members.example.test/a.zip" }, settings);
        Assert.Equal(Basic("ann", "s3cret"), own.Headers.Authorization!.ToString());

        using var other = Http.Request(new DownloadItem { Url = "https://cdn.other.test/a.zip" }, settings);
        Assert.Null(other.Headers.Authorization);
    }

    [Fact]
    public async Task A_password_protected_download_needs_the_saved_login()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        var body = TestData.Random(2 * 1024 * 1024, seed: 77);
        server.Routes["/members/file.bin"] = new Route { Body = body, RequiredAuthorization = Basic("ann", "s3cret") };

        using (var without = NewManager(dir, _ => { }))
        {
            var refused = without.Add(new AddRequest(server.Url("/members/file.bin")), startNow: true);
            await TestData.WaitUntilAsync(() => refused.State == DownloadState.Failed, what: "the refusal");
            Assert.Contains("401", refused.Error);
        }

        using var dir2 = new TempDirectory();
        using var with = NewManager(dir2, s =>
        {
            s.ConnectionsPerDownload = 3;
            s.Logins.Add(new SiteLogin { Host = "127.0.0.1", UserName = "ann", PasswordProtected = Secret.Protect("s3cret") });
        });
        var item = with.Add(new AddRequest(server.Url("/members/file.bin")), startNow: true);
        await TestData.WaitUntilAsync(() => item.State is DownloadState.Completed or DownloadState.Failed, what: $"the download ({item.Error})");

        Assert.True(item.State == DownloadState.Completed, item.Error);
        Assert.Equal(body, await File.ReadAllBytesAsync(item.FinalPath));

        // The password is stored encrypted, never as text.
        var saved = await File.ReadAllTextAsync(Path.Combine(dir2.Path, "data", "settings.json"));
        Assert.DoesNotContain("s3cret", saved);
        Assert.Contains("ann", saved);
    }

    [Fact]
    public void Proxy_choice_decides_where_requests_go()
    {
        var proxy = new SwitchableProxy();
        var site = new Uri("https://example.test/file.zip");

        proxy.Update(new ProxySettings { Mode = ProxyMode.None });
        Assert.True(proxy.IsBypassed(site));
        Assert.Null(proxy.Credentials);

        proxy.Update(new ProxySettings { Mode = ProxyMode.Custom, Host = "proxy.corp.test", Port = 3128, UserName = "u", PasswordProtected = Secret.Protect("p") });
        Assert.False(proxy.IsBypassed(site));
        Assert.Equal("http://proxy.corp.test:3128/", proxy.GetProxy(site)!.ToString());
        Assert.True(proxy.IsBypassed(new Uri("http://127.0.0.1:5000/x"))); // this PC is always reached directly
        var credential = proxy.Credentials!.GetCredential(proxy.GetProxy(site)!, "Basic")!;
        Assert.Equal(("u", "p"), (credential.UserName, credential.Password));

        proxy.Update(new ProxySettings { Mode = ProxyMode.Custom, Kind = ProxyKind.Socks5, Host = "10.0.0.9", Port = 1080 });
        Assert.Equal("socks5", proxy.GetProxy(site)!.Scheme);

        proxy.Update(new ProxySettings { Mode = ProxyMode.Custom, Host = "" }); // incomplete: behave as no proxy rather than fail
        Assert.True(proxy.IsBypassed(site));
    }

    [Fact]
    public async Task Downloads_really_travel_through_a_custom_proxy_and_stop_when_it_is_switched_off()
    {
        using var proxyServer = new TestServer(); // stands in for the proxy: it receives the full address and serves the file
        using var dir = new TempDirectory();
        var body = TestData.Random(300_000, seed: 91);
        proxyServer.Routes["/through-proxy.bin"] = new Route { Body = body };

        using var manager = NewManager(dir, s => s.Proxy = new ProxySettings { Mode = ProxyMode.Custom, Host = "127.0.0.1", Port = proxyServer.Port });
        // This host does not exist; only a proxy could answer for it.
        var item = manager.Add(new AddRequest("http://files.nowhere.invalid/through-proxy.bin"), startNow: true);
        await TestData.WaitUntilAsync(() => item.State is DownloadState.Completed or DownloadState.Failed, what: $"the download ({item.Error})");

        Assert.True(item.State == DownloadState.Completed, item.Error);
        Assert.Equal(body, await File.ReadAllBytesAsync(item.FinalPath));
        Assert.Contains(proxyServer.Log, r => r.Target.StartsWith("http://files.nowhere.invalid/"));

        // Changing the setting applies to new connections without restarting anything.
        var settings = manager.Settings;
        settings.Proxy = new ProxySettings { Mode = ProxyMode.None };
        manager.UpdateSettings(settings);
        var direct = manager.Add(new AddRequest("http://files.nowhere.invalid/second.bin"), startNow: true);
        await TestData.WaitUntilAsync(() => direct.State is DownloadState.Completed or DownloadState.Failed, 60, "the direct attempt");
        Assert.Equal(DownloadState.Failed, direct.State);
        Assert.DoesNotContain(proxyServer.Log, r => r.Target.Contains("second.bin"));
    }
}

public class RequestKindTests
{
    [Theory]
    [InlineData("https://e.test/v/master.m3u8?token=1", null, DownloadKind.Hls)]
    [InlineData("https://e.test/v/manifest.MPD", null, DownloadKind.Dash)]
    [InlineData("https://e.test/files/setup.exe", null, DownloadKind.File)]
    [InlineData("https://e.test/v/master.m3u8", "file", DownloadKind.File)] // an explicit choice wins
    [InlineData("https://e.test/watch?id=7", "dash", DownloadKind.Dash)]
    public void A_playlist_address_is_treated_as_a_stream_unless_told_otherwise(string url, string? kind, DownloadKind expected) =>
        Assert.Equal(expected, new IpcRequest { Type = "add", Url = url, Kind = kind }.ToAddRequest().Kind);
}
