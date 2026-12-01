using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AWXDownloader.Tests;

public sealed class Route
{
    public byte[] Body { get; set; } = Array.Empty<byte>();
    public bool SupportsRanges { get; set; } = true;
    public string? ETag { get; set; }
    public string? ContentDisposition { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";

    /// <summary>Pause after each 16 KB written, to keep a download alive long enough to interrupt.</summary>
    public TimeSpan ChunkDelay { get; set; }

    /// <summary>When set, requests must carry exactly this Authorization header or get 401.</summary>
    public string? RequiredAuthorization { get; set; }

    /// <summary>The first N requests are cut off after <see cref="DropAfterBytes"/> body bytes.</summary>
    public int DropFirstRequests;
    public int DropAfterBytes { get; set; }
}

/// <summary>A tiny HTTP/1.1 server with one request per connection, so tests control every byte.</summary>
public sealed class TestServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    public ConcurrentDictionary<string, Route> Routes { get; } = new();
    public ConcurrentQueue<(string Path, string? Range)> Requests { get; } = new();

    /// <summary>Every request with its headers. Target is the address as sent, which is absolute when we are used as a proxy.</summary>
    public ConcurrentQueue<(string Target, Dictionary<string, string> Headers)> Log { get; } = new();
    public long BodyBytesSent;
    private int _open, _maxOpen;

    public int MaxConcurrentConnections => _maxOpen;
    public int Port { get; }

    public TestServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var open = Interlocked.Increment(ref _open);
        int max;
        while (open > (max = _maxOpen) && Interlocked.CompareExchange(ref _maxOpen, open, max) != max) { }

        try
        {
            using (client)
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var head = await ReadHeadAsync(stream);
                if (head is null) return;

                var lines = head.Split("\r\n");
                var target = lines[0].Split(' ')[1];
                // A client using us as its proxy sends the whole address; serve it by its path.
                // Routes are matched on the path alone, whatever query follows it.
                var path = Uri.TryCreate(target, UriKind.Absolute, out var absolute) ? absolute.AbsolutePath : target.Split('?')[0];
                var headers = lines.Skip(1).Where(l => l.Contains(':'))
                    .ToDictionary(l => l[..l.IndexOf(':')].Trim(), l => l[(l.IndexOf(':') + 1)..].Trim(), StringComparer.OrdinalIgnoreCase);
                headers.TryGetValue("Range", out var range);
                Requests.Enqueue((path, range));
                Log.Enqueue((target, headers));

                if (!Routes.TryGetValue(path, out var route))
                {
                    await WriteAsync(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    return;
                }

                if (route.RequiredAuthorization is not null &&
                    (!headers.TryGetValue("Authorization", out var authorization) || authorization != route.RequiredAuthorization))
                {
                    await WriteAsync(stream, "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    return;
                }

                var body = route.Body;
                long from = 0, to = body.Length - 1;
                var partial = false;
                var validatorMatches = !headers.TryGetValue("If-Range", out var ifRange) || ifRange == route.ETag;
                if (range is not null && route.SupportsRanges && validatorMatches && body.Length > 0)
                {
                    var spec = range["bytes=".Length..].Split('-');
                    from = long.Parse(spec[0]);
                    if (spec[1].Length > 0) to = Math.Min(to, long.Parse(spec[1]));
                    partial = true;
                }

                var response = new StringBuilder();
                response.Append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                response.Append($"Content-Type: {route.ContentType}\r\n");
                response.Append($"Content-Length: {to - from + 1}\r\n");
                if (partial) response.Append($"Content-Range: bytes {from}-{to}/{body.Length}\r\n");
                if (route.SupportsRanges) response.Append("Accept-Ranges: bytes\r\n");
                if (route.ETag is not null) response.Append($"ETag: {route.ETag}\r\n");
                if (route.ContentDisposition is not null) response.Append($"Content-Disposition: {route.ContentDisposition}\r\n");
                response.Append("Connection: close\r\n\r\n");
                await WriteAsync(stream, response.ToString());

                var limit = long.MaxValue;
                if (route.DropAfterBytes > 0 && Interlocked.Decrement(ref route.DropFirstRequests) >= 0)
                    limit = route.DropAfterBytes;

                long sent = 0;
                for (var offset = from; offset <= to;)
                {
                    var count = (int)Math.Min(16 * 1024, to - offset + 1);
                    if (sent + count > limit) count = (int)(limit - sent);
                    if (count <= 0)
                    {
                        client.Client.Close(0); // abrupt close, mid-body
                        return;
                    }
                    await stream.WriteAsync(body.AsMemory((int)offset, count), _stop.Token);
                    Interlocked.Add(ref BodyBytesSent, count);
                    offset += count;
                    sent += count;
                    if (route.ChunkDelay > TimeSpan.Zero) await Task.Delay(route.ChunkDelay, _stop.Token);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    private static async Task<string?> ReadHeadAsync(NetworkStream stream)
    {
        var buffer = new byte[16 * 1024];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length));
            if (read == 0) return null;
            length += read;
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0) return text[..end];
        }
        return null;
    }

    private static Task WriteAsync(NetworkStream stream, string text) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}

/// <summary>A scratch directory that is removed when the test ends.</summary>
public sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "awxdownloader-tests", Guid.NewGuid().ToString("N"));

    public TempDirectory() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public static class TestData
{
    public static byte[] Random(int length, int seed = 1)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutSeconds = 30, string what = "condition")
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }
}
