using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AWXDownloader.Core;

/// <summary>A message from the browser extension (via the native host) or from a second app instance.</summary>
public sealed class IpcRequest
{
    /// <summary>"ping", "show", "add", "addMany" (a list of links to review) or "exit".</summary>
    public string Type { get; set; } = "";
    public string? Url { get; set; }
    public string? FileName { get; set; }

    /// <summary>"file" (default), "hls" or "dash".</summary>
    public string? Kind { get; set; }
    public string? Referrer { get; set; }
    public string? Cookies { get; set; }
    public string? UserAgent { get; set; }
    public string? PageTitle { get; set; }

    /// <summary>For "addMany": the links collected from a page.</summary>
    public List<string>? Urls { get; set; }

    /// <summary>
    /// For "exit": the folder of the copy that is asking. A running copy only obeys an exit request
    /// that comes from its own folder, so an installer or build replacing one copy can never close another.
    /// </summary>
    public string? From { get; set; }

    /// <summary>Whether an exit request sent from <see cref="From"/> applies to a copy running from <paramref name="ownFolder"/>.</summary>
    public bool ExitAppliesTo(string ownFolder)
    {
        if (string.IsNullOrWhiteSpace(From)) return false;
        static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return string.Equals(Normal(From), Normal(ownFolder), StringComparison.OrdinalIgnoreCase);
    }

    private static DownloadKind? StreamKindOf(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) return DownloadKind.Hls;
        if (uri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)) return DownloadKind.Dash;
        return null;
    }

    public AddRequest ToAddRequest()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Referrer)) headers["Referer"] = Referrer;
        if (!string.IsNullOrWhiteSpace(Cookies)) headers["Cookie"] = Cookies;
        if (!string.IsNullOrWhiteSpace(UserAgent)) headers["User-Agent"] = UserAgent;

        var kind = Kind?.ToLowerInvariant() switch
        {
            "hls" => DownloadKind.Hls,
            "dash" => DownloadKind.Dash,
            "file" => DownloadKind.File,
            // Not stated (the command line, for one): a playlist address is a stream, anything else a file.
            _ => StreamKindOf(Url) ?? DownloadKind.File,
        };
        // A stream's own address is rarely a useful name; the page title is. The extension is settled later.
        var name = FileName;
        if (string.IsNullOrWhiteSpace(name) && kind != DownloadKind.File && !string.IsNullOrWhiteSpace(PageTitle)) name = PageTitle + ".mp4";
        return new AddRequest(Url ?? "", null, name, kind, headers);
    }
}

public sealed record IpcResponse(bool Ok, string? Error = null);

public static class Ipc
{
    private const int MaxLineBytes = 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Sends one request to the running app. Throws <see cref="TimeoutException"/> when it is not running.</summary>
    public static async Task<IpcResponse> SendAsync(IpcRequest request, TimeSpan connectTimeout, string? pipeName = null, CancellationToken ct = default)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName ?? AppIdentity.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync((int)connectTimeout.TotalMilliseconds, ct).ConfigureAwait(false);

        await WriteLineAsync(pipe, JsonSerializer.Serialize(request, Json), ct).ConfigureAwait(false);
        var line = await ReadLineAsync(pipe, ct).ConfigureAwait(false);
        return (line is null ? null : JsonSerializer.Deserialize<IpcResponse>(line, Json))
               ?? new IpcResponse(false, "The app closed the connection without answering.");
    }

    internal static async Task WriteLineAsync(Stream stream, string line, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var one = new byte[1];
        while (buffer.Length < MaxLineBytes)
        {
            if (await stream.ReadAsync(one, ct).ConfigureAwait(false) == 0)
                return buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(buffer.ToArray());
            buffer.WriteByte(one[0]);
        }
        throw new InvalidDataException("The message is too long.");
    }
}

/// <summary>Listens on a per-user named pipe and hands each request to a handler.</summary>
public sealed class IpcServer : IDisposable
{
    private readonly Func<IpcRequest, IpcResponse> _handler;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();

    public IpcServer(Func<IpcRequest, IpcResponse> handler, string? pipeName = null)
    {
        _handler = handler;
        _pipeName = pipeName ?? AppIdentity.PipeName;
    }

    public void Start() => _ = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                // CurrentUserOnly keeps other accounts on this machine from queueing downloads.
                pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => ServeAsync(connected));
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                return;
            }
            catch (IOException)
            {
                pipe?.Dispose();
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var line = await Ipc.ReadLineAsync(pipe, timeout.Token).ConfigureAwait(false);
                if (line is null) return;

                IpcResponse response;
                try
                {
                    var request = JsonSerializer.Deserialize<IpcRequest>(line, Ipc.Json)
                                  ?? throw new JsonException("Empty message.");
                    response = _handler(request);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException)
                {
                    response = new IpcResponse(false, ex.Message);
                }
                await Ipc.WriteLineAsync(pipe, JsonSerializer.Serialize(response, Ipc.Json), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException) { }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}

/// <summary>The browser native-messaging wire format: a 4-byte little-endian length, then UTF-8 JSON.</summary>
public static class NativeMessaging
{
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    public static async Task<byte[]?> ReadAsync(Stream input, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(input, header, ct).ConfigureAwait(false)) return null;
        var length = BitConverter.ToInt32(header);
        if (length <= 0 || length > MaxMessageBytes) throw new InvalidDataException("Invalid message length.");
        var body = new byte[length];
        return await ReadExactAsync(input, body, ct).ConfigureAwait(false) ? body : null;
    }

    public static async Task WriteAsync(Stream output, byte[] body, CancellationToken ct = default)
    {
        await output.WriteAsync(BitConverter.GetBytes(body.Length), ct).ConfigureAwait(false);
        await output.WriteAsync(body, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> ReadExactAsync(Stream input, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await input.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }
}
