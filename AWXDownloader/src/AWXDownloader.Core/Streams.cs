using System.Buffers;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace AWXDownloader.Core;

/// <summary>
/// Downloads a finished video stream, HLS (.m3u8) or DASH (.mpd), into one file. Each track is
/// fetched part by part and joined; when picture and sound come separately, ffmpeg merges them.
/// </summary>
public sealed class StreamDownloader
{
    private sealed record Track(string Name, IReadOnlyList<HlsPart> Parts, string Extension);

    private const int BufferSize = 64 * 1024;
    private readonly HttpClient _http;

    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public StreamDownloader(HttpClient http) => _http = http;

    public async Task RunAsync(DownloadContext ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        Directory.CreateDirectory(item.Directory);
        var ffmpeg = Ffmpeg.Locate(ctx.Settings);

        var manifestUri = new Uri(item.Url);
        var manifest = await GetTextAsync(ctx, manifestUri, ct).ConfigureAwait(false);
        var head = manifest.TrimStart('﻿', ' ', '\r', '\n', '\t');
        List<Track> tracks;
        if (head.StartsWith("#EXTM3U", StringComparison.Ordinal))
            tracks = await PlanHlsAsync(ctx, manifest, manifestUri, ffmpeg, ct).ConfigureAwait(false);
        else if (head.StartsWith('<'))
            tracks = PlanDash(ctx, manifest, manifestUri, ffmpeg);
        else
            throw new DownloadFailedException("This address is not a video stream (an HLS or DASH playlist).");

        // Decide the finished file's type before anything is written, so its folder can follow.
        var merging = tracks.Count > 1;
        var repackaging = !merging && tracks[0].Extension == ".ts" && ctx.Settings.SaveStreamsAsMp4 && ffmpeg is not null;
        var finalExtension = merging
            ? tracks.All(t => t.Extension is ".mp4" or ".m4a" or ".ts") ? ".mp4" : ".mkv"
            : repackaging ? ".mp4" : tracks[0].Extension;
        if (!item.FileNameFixed || Path.GetExtension(item.FileName).Length == 0 || merging || repackaging)
            item.FileName = Path.ChangeExtension(string.IsNullOrWhiteSpace(item.FileName) ? "video" : item.FileName, finalExtension);
        ctx.Named?.Invoke(item);
        Directory.CreateDirectory(item.Directory);

        var workDirectory = item.PartsDirectory;
        Directory.CreateDirectory(workDirectory);
        item.TotalBytes = null;
        item.PartsTotal = tracks.Sum(t => t.Parts.Count);
        item.PartsDone = 0;
        item.DownloadedBytes = 0;
        item.State = DownloadState.Downloading;

        var trackFiles = new List<string>();
        for (var i = 0; i < tracks.Count; i++)
        {
            var file = Path.Combine(workDirectory, $"track{i}{tracks[i].Extension}");
            await DownloadTrackAsync(ctx, tracks[i], Path.Combine(workDirectory, $"track{i}"), file, ct).ConfigureAwait(false);
            trackFiles.Add(file);
        }

        var finalPath = FileNaming.UniquePath(item.FinalPath);
        if (merging)
        {
            item.Note = "Joining picture and sound…";
            var joined = Path.Combine(workDirectory, "joined" + finalExtension);
            await Ffmpeg.MuxAsync(ffmpeg!, trackFiles[0], trackFiles[1], joined, ct).ConfigureAwait(false);
            File.Move(joined, finalPath);
            item.Note = null;
        }
        else if (repackaging)
        {
            var repackaged = Path.Combine(workDirectory, "repackaged.mp4");
            try
            {
                await Ffmpeg.RepackageAsync(ffmpeg!, trackFiles[0], repackaged, ct).ConfigureAwait(false);
                File.Move(repackaged, finalPath);
            }
            catch (DownloadFailedException)
            {
                // The stream itself is complete; keep it as it arrived rather than fail the download.
                finalPath = FileNaming.UniquePath(Path.ChangeExtension(finalPath, ".ts"));
                File.Move(trackFiles[0], finalPath);
                item.Note = "Saved as .ts because it could not be repackaged as MP4.";
            }
        }
        else
        {
            File.Move(trackFiles[0], finalPath);
        }

        item.FileName = Path.GetFileName(finalPath);
        item.TotalBytes = item.DownloadedBytes = new FileInfo(finalPath).Length;
        try { Directory.Delete(workDirectory, recursive: true); } catch (IOException) { }
    }

    /// <summary>The download's own limit, else the setting. Null means no limit.</summary>
    private static int? MaxHeight(DownloadContext ctx)
    {
        var height = ctx.Item.MaxStreamHeight ?? ctx.Settings.PreferredStreamHeight;
        return height > 0 ? height : null;
    }

    /// <summary>Reads a stream's playlist and reports the picture sizes it is offered in, without downloading it.</summary>
    public async Task<IReadOnlyList<StreamQuality>> ListQualitiesAsync(string url, IReadOnlyDictionary<string, string>? headers, Settings settings, CancellationToken ct)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Enter a web address that starts with http:// or https://.");

        var item = new DownloadItem { Url = uri.AbsoluteUri };
        foreach (var (name, value) in headers ?? new Dictionary<string, string>()) item.Headers[name] = value;
        var ctx = new DownloadContext { Item = item, Settings = new Settings { MaxRetries = 1, Logins = settings.Logins }, Limiter = new RateLimiter(), Checkpoint = _ => { } };

        var text = (await GetTextAsync(ctx, uri, ct).ConfigureAwait(false)).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (text.StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            var playlist = HlsParser.Parse(text, uri);
            // A playlist with no versions is the video itself: one quality, size unknown.
            return playlist.IsMaster
                ? StreamQualities.Summarize(playlist.Variants.Select(v => (v.Height, v.Bandwidth)))
                : new[] { new StreamQuality(0, 0) };
        }
        if (text.StartsWith('<'))
        {
            var manifest = DashParser.Parse(text, uri);
            var versions = manifest.Video.Count > 0 ? manifest.Video : manifest.Audio;
            return StreamQualities.Summarize(versions.Select(r => (r.Height, r.Bandwidth)));
        }
        throw new DownloadFailedException("This address is not a video stream (an HLS or DASH playlist).");
    }

    // ---- planning ------------------------------------------------------------------------

    private async Task<List<Track>> PlanHlsAsync(DownloadContext ctx, string text, Uri uri, string? ffmpeg, CancellationToken ct)
    {
        var item = ctx.Item;
        var playlist = HlsParser.Parse(text, uri);
        HlsPlaylist? audio = null;

        if (playlist.IsMaster)
        {
            var master = playlist;
            var best = StreamQualities.Choose(master.Variants, v => v.Height, v => v.Bandwidth, MaxHeight(ctx))!;
            item.QualityLabel = new StreamQuality(best.Height, best.Bandwidth).Label;
            playlist = HlsParser.Parse(await GetTextAsync(ctx, best.Uri, ct).ConfigureAwait(false), best.Uri);

            // Sound delivered as its own playlist has to be fetched and joined to the picture.
            var separate = master.AudioTracks.Where(a => a.GroupId == best.AudioGroup && a.Uri is not null)
                .OrderByDescending(a => a.IsDefault).FirstOrDefault();
            if (separate is not null)
            {
                if (ffmpeg is null)
                    item.Note = "This stream keeps its sound in a separate track, and joining them needs ffmpeg. The file has no sound.";
                else
                    audio = HlsParser.Parse(await GetTextAsync(ctx, separate.Uri!, ct).ConfigureAwait(false), separate.Uri!);
            }
        }

        foreach (var list in new[] { playlist, audio })
        {
            if (list is null) continue;
            if (list.IsMaster || list.Parts.Count == 0)
                throw new DownloadFailedException("The playlist does not list any media segments.");
            if (!list.Ended)
                throw new NotSupportedException("Live streams are not supported; only finished recordings can be downloaded.");
        }

        var tracks = new List<Track> { new("video", playlist.Parts, playlist.HasInitSection ? ".mp4" : ".ts") };
        if (audio is not null) tracks.Add(new Track("audio", audio.Parts, audio.HasInitSection ? ".m4a" : ".ts"));
        return tracks;
    }

    private static List<Track> PlanDash(DownloadContext ctx, string text, Uri uri, string? ffmpeg)
    {
        var manifest = DashParser.Parse(text, uri);
        if (manifest.Live)
            throw new NotSupportedException("Live streams are not supported; only finished recordings can be downloaded.");

        var video = StreamQualities.Choose(manifest.Video, r => r.Height, r => r.Bandwidth, MaxHeight(ctx));
        if (video is not null) ctx.Item.QualityLabel = new StreamQuality(video.Height, video.Bandwidth).Label;
        var audio = manifest.Audio.MaxBy(r => r.Bandwidth);
        if (video is null && audio is null)
            throw new DownloadFailedException("The manifest does not list any video or audio.");
        if (video is { Protected: true } || audio is { Protected: true })
            throw new NotSupportedException("This stream is copy-protected (DRM) and cannot be downloaded.");
        if (video is not null && audio is not null && ffmpeg is null)
            throw new NotSupportedException(Ffmpeg.MissingMessage);
        if (manifest.MultiplePeriods)
            ctx.Item.Note = "This stream is in several sections; only the first was downloaded.";

        var tracks = new List<Track>();
        if (video is not null) tracks.Add(new Track("video", video.Parts, video.Extension));
        if (audio is not null) tracks.Add(new Track("audio", audio.Parts, audio.Extension));
        return tracks;
    }

    // ---- downloading ---------------------------------------------------------------------

    /// <summary>Fetches every part of one track into its folder, then joins them in order.</summary>
    private async Task DownloadTrackAsync(DownloadContext ctx, Track track, string partsDirectory, string output, CancellationToken ct)
    {
        var item = ctx.Item;
        if (File.Exists(output))
        {
            // Finished in an earlier run.
            item.PartsDone += track.Parts.Count;
            item.AddDownloaded(new FileInfo(output).Length);
            return;
        }

        Directory.CreateDirectory(partsDirectory);
        string PartFile(int index) => Path.Combine(partsDirectory, $"{index:D6}.bin");

        // Parts already on disk from an earlier run are kept: that is what makes resume work.
        var todo = new List<int>();
        for (var i = 0; i < track.Parts.Count; i++)
        {
            var info = new FileInfo(PartFile(i));
            if (info.Exists)
            {
                item.PartsDone++;
                item.AddDownloaded(info.Length);
            }
            else
            {
                todo.Add(i);
            }
        }

        var keys = new Dictionary<Uri, Task<byte[]>>();
        var progressLock = new object();
        await Parallel.ForEachAsync(todo,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, ctx.Settings.ConnectionsPerDownload), CancellationToken = ct },
            async (index, token) =>
            {
                Interlocked.Increment(ref item.ActiveConnections);
                try
                {
                    await DownloadPartAsync(ctx, track.Parts[index], PartFile(index), keys, token).ConfigureAwait(false);
                    lock (progressLock) item.PartsDone++;
                }
                finally
                {
                    Interlocked.Decrement(ref item.ActiveConnections);
                }
            }).ConfigureAwait(false);

        var joining = output + ".joining";
        await using (var target = new FileStream(joining, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            for (var i = 0; i < track.Parts.Count; i++)
            {
                await using var source = File.OpenRead(PartFile(i));
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }
        }
        File.Move(joining, output, overwrite: true);
        try { Directory.Delete(partsDirectory, recursive: true); } catch (IOException) { }
    }

    /// <summary>
    /// Fetches one part to disk. Plain parts are streamed, so a track delivered as one large file
    /// never sits in memory; encrypted parts are small and are decrypted in memory.
    /// </summary>
    private async Task DownloadPartAsync(DownloadContext ctx, HlsPart part, string path, Dictionary<Uri, Task<byte[]>> keys, CancellationToken ct)
    {
        var item = ctx.Item;
        var temporary = path + ".tmp"; // renamed when complete, so a part file that exists is always whole

        for (var attempt = 1; ; attempt++)
        {
            long counted = 0;
            try
            {
                using var request = Http.Request(item, ctx.Settings, part.Uri.ToString());
                if (part.Offset is not null && part.Length is not null)
                    request.Headers.Range = new RangeHeaderValue(part.Offset, part.Offset + part.Length - 1);

                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(StallTimeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new HttpStatusException(response.StatusCode, response.ReasonPhrase);

                await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                if (part.Key is { } key)
                {
                    using var encrypted = new MemoryStream();
                    await CopyAsync(body, encrypted).ConfigureAwait(false);

                    Task<byte[]> keyTask;
                    lock (keys)
                    {
                        if (!keys.TryGetValue(key.Uri, out keyTask!))
                            keys[key.Uri] = keyTask = GetBytesAsync(ctx, key.Uri, ct);
                    }
                    var plain = Decrypt(encrypted.ToArray(), await keyTask.ConfigureAwait(false), key.Iv ?? SequenceIv(part.Sequence));
                    await File.WriteAllBytesAsync(temporary, plain, ct).ConfigureAwait(false);
                }
                else
                {
                    await using var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize);
                    await CopyAsync(body, file).ConfigureAwait(false);
                    if (response.Content.Headers.ContentLength is long expected && file.Length != expected)
                        throw new IOException("The connection closed before the whole part arrived.");
                }

                File.Move(temporary, path, overwrite: true);
                return;

                async Task CopyAsync(Stream source, Stream target)
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                    try
                    {
                        while (true)
                        {
                            stall.CancelAfter(StallTimeout);
                            var read = await source.ReadAsync(buffer.AsMemory(0, ctx.Limiter.ChunkSize(BufferSize)), stall.Token).ConfigureAwait(false);
                            if (read == 0) return;
                            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            item.AddDownloaded(read);
                            counted += read;
                            stall.CancelAfter(Timeout.InfiniteTimeSpan); // waiting for the speed limit is not a stall
                            await ctx.Limiter.AcquireAsync(read, ct).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && Http.IsTransient(ex))
            {
                item.AddDownloaded(-counted); // the retry fetches these bytes again
                if (attempt > ctx.Settings.MaxRetries) throw new DownloadFailedException(FileDownloader.Describe(ex), ex);
                await Task.Delay(Http.Backoff(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
        return iv;
    }

    private static byte[] Decrypt(byte[] data, byte[] key, byte[] iv)
    {
        if (key.Length != 16) throw new DownloadFailedException("The stream's decryption key is not valid.");
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(data, iv, PaddingMode.PKCS7);
    }

    private async Task<string> GetTextAsync(DownloadContext ctx, Uri uri, CancellationToken ct) =>
        Encoding.UTF8.GetString(await GetBytesAsync(ctx, uri, ct).ConfigureAwait(false));

    /// <summary>Fetches a small resource (a playlist or a key) with retries.</summary>
    private async Task<byte[]> GetBytesAsync(DownloadContext ctx, Uri uri, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = Http.Request(ctx.Item, ctx.Settings, uri.ToString());
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(StallTimeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new HttpStatusException(response.StatusCode, response.ReasonPhrase);
                if (response.Content.Headers.ContentLength > 20 * 1024 * 1024)
                    throw new DownloadFailedException("The playlist is unexpectedly large.");
                return await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && Http.IsTransient(ex))
            {
                if (attempt > ctx.Settings.MaxRetries) throw new DownloadFailedException(FileDownloader.Describe(ex), ex);
                await Task.Delay(Http.Backoff(attempt), ct).ConfigureAwait(false);
            }
        }
    }
}
