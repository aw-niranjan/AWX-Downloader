using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;

namespace AWXDownloader.Core;

public sealed class DownloadContext
{
    public required DownloadItem Item { get; init; }
    public required Settings Settings { get; init; }
    public required RateLimiter Limiter { get; init; }

    /// <summary>
    /// Persists progress. The manager snapshots state, then runs the supplied flush, then writes
    /// the snapshot, so saved positions never get ahead of bytes that are safely on disk.
    /// </summary>
    public required Action<Action> Checkpoint { get; init; }

    /// <summary>Called once the real file name is known, before anything is written, so the folder can follow it.</summary>
    public Action<DownloadItem>? Named { get; init; }
}

/// <summary>Downloads one file over several connections using HTTP range requests, with resume.</summary>
public sealed class FileDownloader
{
    public const long MinSegmentBytes = 1024 * 1024;
    public const long MinSplitBytes = 512 * 1024;
    private const int BufferSize = 64 * 1024;

    private readonly HttpClient _http;

    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(2);

    public FileDownloader(HttpClient http) => _http = http;

    public async Task RunAsync(DownloadContext ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        Directory.CreateDirectory(item.Directory);

        for (var restart = 0; ; restart++)
        {
            try
            {
                await RunOnceAsync(ctx, ct).ConfigureAwait(false);
                return;
            }
            catch (RemoteChangedException) when (restart == 0)
            {
                Reset(item, deletePartFile: true);
                item.Note = "The file changed on the server, so the download started again.";
            }
        }
    }

    private async Task RunOnceAsync(DownloadContext ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        bool fresh;
        lock (item.Sync)
        {
            fresh = item.Segments.Count == 0;
            foreach (var s in item.Segments) s.Claimed = false;
        }

        // Saved segments are only meaningful together with the working file they describe.
        if (!fresh && !File.Exists(item.PartPath))
        {
            Reset(item, deletePartFile: false);
            fresh = true;
        }

        if (fresh)
        {
            await ProbeAsync(ctx, ct).ConfigureAwait(false);
        }
        else
        {
            // The segments are the source of truth for how much is already on disk.
            lock (item.Sync) item.DownloadedBytes = item.Segments.Sum(s => s.Position - s.Start);
        }

        item.State = DownloadState.Downloading;
        if (item.Resumable && item.TotalBytes is > 0)
            await DownloadSegmentedAsync(ctx, ct).ConfigureAwait(false);
        else
            await DownloadSingleStreamAsync(ctx, ct).ConfigureAwait(false);

        var finalPath = FileNaming.UniquePath(item.FinalPath);
        var partPath = item.PartPath;
        File.Move(partPath, finalPath);
        item.FileName = Path.GetFileName(finalPath);
        lock (item.Sync) item.Segments.Clear();
    }

    private static void Reset(DownloadItem item, bool deletePartFile)
    {
        if (deletePartFile)
            try { File.Delete(item.PartPath); } catch (IOException) { }
        lock (item.Sync) item.Segments.Clear();
        item.DownloadedBytes = 0;
        item.TotalBytes = null;
        item.ETag = null;
        item.LastModified = null;
    }

    /// <summary>Asks for the first byte only, which reveals range support, the full size and the validators.</summary>
    private async Task ProbeAsync(DownloadContext ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = Http.Request(item, ctx.Settings);
                request.Headers.Range = new RangeHeaderValue(0, 0);
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(StallTimeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.PartialContent &&
                    response.Content.Headers.ContentRange?.Length is long total)
                {
                    item.Resumable = true;
                    item.TotalBytes = total;
                }
                else if (response.IsSuccessStatusCode)
                {
                    item.Resumable = false;
                    item.TotalBytes = response.Content.Headers.ContentLength;
                }
                else if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // Typically an empty file; fetch it without a range.
                    item.Resumable = false;
                    item.TotalBytes = null;
                }
                else
                {
                    throw new HttpStatusException(response.StatusCode, response.ReasonPhrase);
                }

                item.ETag = response.Headers.ETag is { IsWeak: false } tag ? tag.Tag : null;
                item.LastModified = response.Content.Headers.LastModified?.ToString("R");

                if (!item.FileNameFixed && response.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable)
                    item.FileName = FileNaming.FromResponse(response, item.Url);
                if (string.IsNullOrWhiteSpace(item.FileName)) item.FileName = FileNaming.FromUrl(item.Url);

                ctx.Named?.Invoke(item);
                Directory.CreateDirectory(item.Directory);
                item.DownloadedBytes = 0;
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && Http.IsTransient(ex))
            {
                if (attempt > ctx.Settings.MaxRetries)
                    throw new DownloadFailedException($"Could not reach the server: {Describe(ex)}", ex);
                await Task.Delay(Http.Backoff(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task DownloadSegmentedAsync(DownloadContext ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        var total = item.TotalBytes!.Value;
        var connections = Math.Max(1, ctx.Settings.ConnectionsPerDownload);

        using var file = new FileStream(item.PartPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 1);

        bool planned;
        lock (item.Sync) planned = item.Segments.Count > 0;
        if (planned && file.Length != total)
        {
            // The working file is not the one the saved segments describe.
            lock (item.Sync) item.Segments.Clear();
            item.DownloadedBytes = 0;
            planned = false;
        }
        if (!planned)
        {
            SparseFile.TryMarkSparse(file.SafeFileHandle);
            file.SetLength(total);
            PlanSegments(item, total, connections);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = Enumerable.Range(0, connections)
            .Select(_ => Task.Run(() => WorkerAsync(ctx, file.SafeFileHandle, cts.Token), CancellationToken.None))
            .ToArray();
        var checkpoints = Task.Run(() => CheckpointLoopAsync(ctx, file, cts.Token), CancellationToken.None);

        try
        {
            // Surface the first failure straight away and stop the remaining connections.
            var pending = workers.ToList();
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(done);
                await done.ConfigureAwait(false);
            }
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(workers).ConfigureAwait(false); } catch { /* reported above */ }
            try { await checkpoints.ConfigureAwait(false); } catch (OperationCanceledException) { }
            // Leave an exact record of what reached the disk, for the next resume.
            ctx.Checkpoint(() => file.Flush(flushToDisk: true));
        }

        ct.ThrowIfCancellationRequested();
        lock (item.Sync)
        {
            if (item.Segments.Any(s => s.Remaining > 0))
                throw new DownloadFailedException("The download ended before every part was fetched.");
        }
    }

    private static void PlanSegments(DownloadItem item, long total, int connections)
    {
        var count = (int)Math.Clamp(total / MinSegmentBytes, 1, connections);
        var size = total / count;
        lock (item.Sync)
        {
            item.Segments.Clear();
            for (var i = 0; i < count; i++)
            {
                var start = i * size;
                var end = i == count - 1 ? total - 1 : start + size - 1;
                item.Segments.Add(new Segment { Start = start, End = end, Position = start });
            }
        }
    }

    /// <summary>
    /// Hands out an untouched segment, or failing that takes over the second half of the largest
    /// segment still in flight, so a connection that finishes early helps the slowest one.
    /// </summary>
    private static Segment? TakeWork(DownloadItem item)
    {
        lock (item.Sync)
        {
            var free = item.Segments.FirstOrDefault(s => !s.Claimed && s.Remaining > 0);
            if (free is not null)
            {
                free.Claimed = true;
                return free;
            }

            var victim = item.Segments.Where(s => s.Claimed).MaxBy(s => s.Remaining);
            if (victim is null) return null;
            lock (victim)
            {
                var remaining = victim.Remaining;
                if (remaining < 2 * MinSplitBytes) return null;
                var middle = victim.Position + remaining / 2;
                var tail = new Segment { Start = middle, End = victim.End, Position = middle, Claimed = true };
                victim.End = middle - 1;
                item.Segments.Add(tail);
                return tail;
            }
        }
    }

    private async Task WorkerAsync(DownloadContext ctx, SafeFileHandle handle, CancellationToken ct)
    {
        var item = ctx.Item;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var segment = TakeWork(item);
                if (segment is null) return;

                var failures = 0;
                while (true)
                {
                    long before;
                    lock (segment)
                    {
                        if (segment.Remaining <= 0) break;
                        before = segment.Position;
                    }

                    Exception? error = null;
                    Interlocked.Increment(ref item.ActiveConnections);
                    try
                    {
                        await FetchRangeAsync(ctx, segment, handle, buffer, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && Http.IsTransient(ex))
                    {
                        error = ex;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref item.ActiveConnections);
                    }

                    long after;
                    bool finished;
                    lock (segment)
                    {
                        after = segment.Position;
                        finished = segment.Remaining <= 0;
                    }
                    if (finished) break;

                    // Any progress resets the count: a slow or flaky link still gets there.
                    failures = after > before ? 0 : failures + 1;
                    if (failures > ctx.Settings.MaxRetries)
                        throw new DownloadFailedException(
                            error is null ? "The server kept closing the connection." : Describe(error), error);
                    if (failures > 0) await Task.Delay(Http.Backoff(failures), ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task FetchRangeAsync(DownloadContext ctx, Segment segment, SafeFileHandle handle, byte[] buffer, CancellationToken ct)
    {
        var item = ctx.Item;
        long from, to;
        lock (segment)
        {
            from = segment.Position;
            to = segment.End;
        }
        if (from > to) return;

        using var request = Http.Request(item, ctx.Settings);
        request.Headers.Range = new RangeHeaderValue(from, to);
        // If-Range makes the server send the whole file (200) when it is no longer the same file.
        var validator = item.ETag ?? item.LastModified;
        if (validator is not null) request.Headers.TryAddWithoutValidation("If-Range", validator);

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.OK) throw new RemoteChangedException();
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpStatusException(response.StatusCode, response.ReasonPhrase);

        var range = response.Content.Headers.ContentRange;
        if (range?.From != from) throw new IOException("The server returned a different byte range than requested.");
        if (range.Length is long length && length != item.TotalBytes) throw new RemoteChangedException();

        await using var stream = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            var read = await stream.ReadAsync(buffer.AsMemory(0, ctx.Limiter.ChunkSize(BufferSize)), stall.Token).ConfigureAwait(false);
            if (read == 0) return;

            int accepted;
            bool finished;
            lock (segment)
            {
                // Writing inside the lock keeps Position equal to what is actually in the file.
                accepted = (int)Math.Min(read, segment.Remaining);
                if (accepted > 0)
                {
                    RandomAccess.Write(handle, buffer.AsSpan(0, accepted), segment.Position);
                    segment.Position += accepted;
                }
                finished = segment.Remaining <= 0;
            }

            if (accepted > 0) item.AddDownloaded(accepted);
            if (finished) return;

            // Time spent waiting for the speed limit is not the server stalling.
            stall.CancelAfter(Timeout.InfiniteTimeSpan);
            await ctx.Limiter.AcquireAsync(accepted, ct).ConfigureAwait(false);
        }
    }

    private async Task CheckpointLoopAsync(DownloadContext ctx, FileStream file, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(CheckpointInterval, ct).ConfigureAwait(false);
            ctx.Checkpoint(() => file.Flush(flushToDisk: true));
        }
    }

    /// <summary>For servers without range support: one connection, restarted from zero on failure.</summary>
    private async Task DownloadSingleStreamAsync(DownloadContext ctx, CancellationToken ct)
    {
        var item = ctx.Item;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                item.DownloadedBytes = 0;
                Interlocked.Increment(ref item.ActiveConnections);
                try
                {
                    using var request = Http.Request(item, ctx.Settings);
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stall.CancelAfter(StallTimeout);
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new HttpStatusException(response.StatusCode, response.ReasonPhrase);

                    item.TotalBytes = response.Content.Headers.ContentLength;
                    await using var stream = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                    await using var file = new FileStream(item.PartPath, FileMode.Create, FileAccess.Write, FileShare.Read, BufferSize);
                    while (true)
                    {
                        stall.CancelAfter(StallTimeout);
                        var read = await stream.ReadAsync(buffer.AsMemory(0, ctx.Limiter.ChunkSize(BufferSize)), stall.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        item.AddDownloaded(read);
                        stall.CancelAfter(Timeout.InfiniteTimeSpan);
                        await ctx.Limiter.AcquireAsync(read, ct).ConfigureAwait(false);
                    }

                    if (item.TotalBytes is long expected && item.DownloadedBytes != expected)
                        throw new IOException("The connection closed before the whole file arrived.");
                    item.TotalBytes = item.DownloadedBytes;
                    return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && Http.IsTransient(ex))
                {
                    if (attempt > ctx.Settings.MaxRetries) throw new DownloadFailedException(Describe(ex), ex);
                    await Task.Delay(Http.Backoff(attempt), ct).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref item.ActiveConnections);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static string Describe(Exception ex) => ex switch
    {
        OperationCanceledException => "The server stopped responding.",
        HttpRequestException { InnerException: { } inner } => inner.Message,
        _ => ex.Message,
    };
}
