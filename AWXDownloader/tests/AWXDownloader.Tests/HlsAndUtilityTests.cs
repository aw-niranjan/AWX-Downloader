using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AWXDownloader.Core;

namespace AWXDownloader.Tests;

public class HlsTests
{
    private static DownloadContext Context(DownloadItem item) => new()
    {
        Item = item,
        // These streams are random bytes, not real video, so they must be saved exactly as received.
        Settings = new Settings { ConnectionsPerDownload = 4, MaxRetries = 3, SaveStreamsAsMp4 = false },
        Limiter = new RateLimiter(),
        Checkpoint = flush => flush(),
    };

    private static byte[] Encrypt(byte[] plain, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
    }

    private static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
        return iv;
    }

    [Fact]
    public async Task Encrypted_stream_is_decrypted_and_joined_in_order_from_the_best_variant()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var http = Http.CreateClient();

        var key = TestData.Random(16, seed: 40);
        var explicitIv = TestData.Random(16, seed: 41);
        var plain = Enumerable.Range(0, 6).Select(i => TestData.Random(50_000 + i * 1000, seed: 50 + i)).ToArray();

        server.Routes["/v/master.m3u8"] = Text(
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=400000,RESOLUTION=640x360\nlow/index.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=2400000,RESOLUTION=1920x1080\nhigh/index.m3u8\n");
        server.Routes["/v/key.bin"] = new Route { Body = key };

        // Segments 0-2 use the sequence-number IV; segments 3-5 switch to an explicit one.
        var playlist = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:7\n#EXT-X-KEY:METHOD=AES-128,URI=\"../key.bin\"\n");
        for (var i = 0; i < 6; i++)
        {
            if (i == 3) playlist.Append($"#EXT-X-KEY:METHOD=AES-128,URI=\"../key.bin\",IV=0x{Convert.ToHexString(explicitIv)}\n");
            playlist.Append($"#EXTINF:4.0,\nseg{i}.ts\n");
            server.Routes[$"/v/high/seg{i}.ts"] = new Route { Body = Encrypt(plain[i], key, i < 3 ? SequenceIv(7 + i) : explicitIv) };
        }
        playlist.Append("#EXT-X-ENDLIST\n");
        server.Routes["/v/high/index.m3u8"] = Text(playlist.ToString());

        var item = new DownloadItem { Url = server.Url("/v/master.m3u8"), Kind = DownloadKind.Hls, Directory = dir.Path, FileName = "My Talk.ts" };
        await new StreamDownloader(http).RunAsync(Context(item), CancellationToken.None);

        Assert.Equal("My Talk.ts", item.FileName);
        Assert.Equal(plain.SelectMany(p => p).ToArray(), await File.ReadAllBytesAsync(item.FinalPath));
        Assert.Equal(6, item.PartsTotal);
        Assert.Equal(6, item.PartsDone);
        Assert.DoesNotContain(server.Requests, r => r.Path.Contains("/low/"));
        Assert.False(Directory.Exists(item.PartsDirectory));
    }

    [Fact]
    public async Task Resuming_a_stream_skips_segments_already_on_disk()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var http = Http.CreateClient();

        var plain = Enumerable.Range(0, 4).Select(i => TestData.Random(20_000, seed: 70 + i)).ToArray();
        var playlist = new StringBuilder("#EXTM3U\n");
        for (var i = 0; i < 4; i++)
        {
            playlist.Append($"#EXTINF:2.0,\ns{i}.ts\n");
            server.Routes[$"/r/s{i}.ts"] = new Route { Body = plain[i] };
        }
        server.Routes["/r/index.m3u8"] = Text(playlist + "#EXT-X-ENDLIST\n");

        var item = new DownloadItem { Url = server.Url("/r/index.m3u8"), Kind = DownloadKind.Hls, Directory = dir.Path, FileName = "clip.ts" };
        Directory.CreateDirectory(Path.Combine(item.PartsDirectory, "track0"));
        await File.WriteAllBytesAsync(Path.Combine(item.PartsDirectory, "track0", "000000.bin"), plain[0]);
        await File.WriteAllBytesAsync(Path.Combine(item.PartsDirectory, "track0", "000002.bin"), plain[2]);

        await new StreamDownloader(http).RunAsync(Context(item), CancellationToken.None);

        Assert.Equal(plain.SelectMany(p => p).ToArray(), await File.ReadAllBytesAsync(item.FinalPath));
        Assert.DoesNotContain(server.Requests, r => r.Path is "/r/s0.ts" or "/r/s2.ts");
    }

    [Theory]
    [InlineData("#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\"")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"k\",KEYFORMAT=\"com.apple.streamingkeydelivery\"")]
    public void Copy_protected_streams_are_refused(string keyLine)
    {
        var text = $"#EXTM3U\n{keyLine}\n#EXTINF:4,\na.ts\n#EXT-X-ENDLIST\n";
        var error = Assert.Throws<NotSupportedException>(() => HlsParser.Parse(text, new Uri("http://example.test/p.m3u8")));
        Assert.Contains("DRM", error.Message);
    }

    [Fact]
    public async Task Live_streams_are_refused()
    {
        using var server = new TestServer();
        using var dir = new TempDirectory();
        using var http = Http.CreateClient();
        server.Routes["/live.m3u8"] = Text("#EXTM3U\n#EXTINF:4,\na.ts\n");

        var item = new DownloadItem { Url = server.Url("/live.m3u8"), Kind = DownloadKind.Hls, Directory = dir.Path, FileName = "live.ts" };
        await Assert.ThrowsAsync<NotSupportedException>(() => new StreamDownloader(http).RunAsync(Context(item), CancellationToken.None));
    }

    [Fact]
    public void Byte_ranges_and_init_sections_are_parsed()
    {
        const string text = "#EXTM3U\n#EXT-X-MAP:URI=\"main.mp4\",BYTERANGE=\"800@0\"\n" +
                            "#EXTINF:4,\n#EXT-X-BYTERANGE:1000@800\nmain.mp4\n" +
                            "#EXTINF:4,\n#EXT-X-BYTERANGE:500\nmain.mp4\n#EXT-X-ENDLIST\n";
        var playlist = HlsParser.Parse(text, new Uri("http://example.test/a/p.m3u8"));

        Assert.True(playlist.HasInitSection);
        Assert.Equal(new (long?, long?)[] { (0, 800), (800, 1000), (1800, 500) }, playlist.Parts.Select(p => (p.Offset, p.Length)).ToArray());
        Assert.All(playlist.Parts, p => Assert.Equal("http://example.test/a/main.mp4", p.Uri.ToString()));
    }

    private static Route Text(string text) => new() { Body = Encoding.UTF8.GetBytes(text), ContentType = "application/vnd.apple.mpegurl" };
}

public class UtilityTests
{
    [Theory]
    [InlineData("..\\..\\Windows\\System32\\evil.dll", "evil.dll")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\me\\Startup\\run.bat", "run.bat")]
    [InlineData("a<b>c:d|e?.txt", "a_b_c_d_e_.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("  trailing dots... ", "trailing dots")]
    [InlineData("..", "download")]
    [InlineData("", "download")]
    public void File_names_from_outside_cannot_escape_the_download_folder(string input, string expected) =>
        Assert.Equal(expected, FileNaming.Sanitize(input));

    [Fact]
    public void Url_names_are_decoded() =>
        Assert.Equal("annual report.pdf", FileNaming.FromUrl("https://example.test/files/annual%20report.pdf?token=1"));

    [Fact]
    public void Existing_files_are_not_overwritten()
    {
        using var dir = new TempDirectory();
        var path = Path.Combine(dir.Path, "a.zip");
        Assert.Equal(path, FileNaming.UniquePath(path));
        File.WriteAllText(path, "x");
        File.WriteAllText(Path.Combine(dir.Path, "a (1).zip"), "x");
        Assert.Equal(Path.Combine(dir.Path, "a (2).zip"), FileNaming.UniquePath(path));
    }

    [Fact]
    public void Schedule_windows_cover_same_day_overnight_and_start_only()
    {
        var wednesday = new DateTime(2026, 12, 2);
        var sameDay = new Schedule { Enabled = true, Start = new(1, 0, 0), UseStop = true, Stop = new(7, 0, 0) };
        Assert.False(sameDay.IsInWindow(wednesday.AddHours(0.9)));
        Assert.True(sameDay.IsInWindow(wednesday.AddHours(1)));
        Assert.True(sameDay.IsInWindow(wednesday.AddHours(6.9)));
        Assert.False(sameDay.IsInWindow(wednesday.AddHours(7)));

        var overnight = new Schedule { Enabled = true, Start = new(23, 0, 0), UseStop = true, Stop = new(6, 0, 0), Days = { } };
        overnight.Days = new List<DayOfWeek> { DayOfWeek.Wednesday };
        Assert.True(overnight.IsInWindow(wednesday.AddHours(23.5)));        // Wednesday night
        Assert.True(overnight.IsInWindow(wednesday.AddDays(1).AddHours(5))); // still Wednesday's window on Thursday morning
        Assert.False(overnight.IsInWindow(wednesday.AddHours(5)));          // Tuesday's window is not enabled
        Assert.False(overnight.IsInWindow(wednesday.AddDays(1).AddHours(23.5)));

        var startOnly = new Schedule { Enabled = true, Start = new(9, 30, 0) };
        Assert.True(startOnly.IsInWindow(wednesday.AddHours(9.5).AddSeconds(20)));
        Assert.False(startOnly.IsInWindow(wednesday.AddHours(9.5).AddMinutes(2)));

        sameDay.Enabled = false;
        Assert.False(sameDay.IsInWindow(wednesday.AddHours(3)));
    }

    [Fact]
    public async Task Rate_limiter_delays_in_proportion_to_bytes()
    {
        var limiter = new RateLimiter { BytesPerSecond = 100_000 };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10; i++) await limiter.AcquireAsync(20_000, CancellationToken.None);
        Assert.InRange(clock.Elapsed.TotalSeconds, 1.5, 3.5); // 200 KB at 100 KB/s

        limiter.BytesPerSecond = 0;
        clock.Restart();
        for (var i = 0; i < 1000; i++) await limiter.AcquireAsync(1_000_000, CancellationToken.None);
        Assert.True(clock.Elapsed.TotalSeconds < 0.5);
    }

    [Fact]
    public async Task Browser_messages_reach_the_app_over_the_pipe()
    {
        var pipeName = "AWXDownloader.Test." + Guid.NewGuid().ToString("N");
        IpcRequest? received = null;
        using var server = new IpcServer(request =>
        {
            received = request;
            return request.Type == "add" ? new IpcResponse(true) : new IpcResponse(false, "unknown");
        }, pipeName);
        server.Start();

        var response = await Ipc.SendAsync(new IpcRequest
        {
            Type = "add", Url = "https://example.test/a.zip", Referrer = "https://example.test/", Cookies = "sid=1", Kind = "hls", PageTitle = "Talk",
        }, TimeSpan.FromSeconds(5), pipeName);

        Assert.True(response.Ok);
        Assert.NotNull(received);
        var add = received!.ToAddRequest();
        Assert.Equal(DownloadKind.Hls, add.Kind);
        Assert.Equal("Talk.mp4", add.FileName);
        Assert.Equal("sid=1", add.Headers!["Cookie"]);
        Assert.Equal("https://example.test/", add.Headers["Referer"]);

        var second = await Ipc.SendAsync(new IpcRequest { Type = "ping" }, TimeSpan.FromSeconds(5), pipeName);
        Assert.False(second.Ok);
    }

    [Fact]
    public async Task Sending_fails_fast_when_the_app_is_not_running() =>
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Ipc.SendAsync(new IpcRequest { Type = "ping" }, TimeSpan.FromMilliseconds(300), "AWXDownloader.Test.Absent." + Guid.NewGuid().ToString("N")));

    [Fact]
    public async Task Native_messages_round_trip_and_oversized_ones_are_rejected()
    {
        using var stream = new MemoryStream();
        var body = JsonSerializer.SerializeToUtf8Bytes(new IpcRequest { Type = "add", Url = "https://example.test/ü.zip" }, Ipc.Json);
        await NativeMessaging.WriteAsync(stream, body);
        await NativeMessaging.WriteAsync(stream, "{}"u8.ToArray());
        stream.Position = 0;

        var first = JsonSerializer.Deserialize<IpcRequest>(await NativeMessaging.ReadAsync(stream), Ipc.Json)!;
        Assert.Equal("https://example.test/ü.zip", first.Url);
        Assert.Equal("{}"u8.ToArray(), await NativeMessaging.ReadAsync(stream));
        Assert.Null(await NativeMessaging.ReadAsync(stream)); // end of input

        var huge = new MemoryStream(BitConverter.GetBytes(NativeMessaging.MaxMessageBytes + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeMessaging.ReadAsync(huge));
    }

    [Fact]
    public void Only_allowed_headers_are_forwarded_to_servers()
    {
        var item = new DownloadItem { Url = "https://example.test/a" };
        item.Headers["Cookie"] = "a=b";
        item.Headers["X-Injected"] = "nope";
        item.Headers["Referer"] = "https://example.test/\r\nX-Evil: 1";
        using var request = Http.Request(item, new Settings());

        Assert.Equal("a=b", request.Headers.GetValues("Cookie").Single());
        Assert.False(request.Headers.Contains("X-Injected"));
        Assert.False(request.Headers.Contains("Referer"));
        Assert.Equal(Http.DefaultUserAgent, request.Headers.GetValues("User-Agent").Single());
    }
}
