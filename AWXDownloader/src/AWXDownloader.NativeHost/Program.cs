// AWX Downloader native-messaging host.
// The browser starts this program and talks to it over stdin/stdout. It relays each message to
// the running AWX Downloader app over a named pipe, starting the app first when it is not running.

using System.Diagnostics;
using System.Text.Json;
using AWXDownloader.Core;

var input = Console.OpenStandardInput();
var output = Console.OpenStandardOutput();

while (true)
{
    byte[]? body;
    try
    {
        body = await NativeMessaging.ReadAsync(input);
    }
    catch (InvalidDataException)
    {
        break;
    }
    if (body is null) break; // the browser closed the connection

    IpcResponse response;
    try
    {
        var request = JsonSerializer.Deserialize<IpcRequest>(body, Ipc.Json) ?? throw new JsonException("Empty message.");
        // A web browser may check on the app and send it downloads, nothing else (it must not be able to close it).
        response = request.Type is "ping" or "add" or "addMany" or "show"
            ? await RelayAsync(request)
            : new IpcResponse(false, $"Unknown request '{request.Type}'.");
    }
    catch (Exception ex) when (ex is JsonException or IOException or TimeoutException or InvalidOperationException)
    {
        response = new IpcResponse(false, ex.Message);
    }

    await NativeMessaging.WriteAsync(output, JsonSerializer.SerializeToUtf8Bytes(response, Ipc.Json));
}

return 0;

static async Task<IpcResponse> RelayAsync(IpcRequest request)
{
    try
    {
        return await Ipc.SendAsync(request, TimeSpan.FromMilliseconds(800));
    }
    catch (TimeoutException)
    {
        // The app is not running. A ping must not start it; anything else should.
        if (request.Type == "ping") return new IpcResponse(false, "AWX Downloader is not running.");
    }

    var app = Path.Combine(AppContext.BaseDirectory, "AWXDownloader.exe");
    if (!File.Exists(app)) throw new InvalidOperationException("AWXDownloader.exe was not found next to the browser helper.");
    Process.Start(new ProcessStartInfo(app) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory });

    var deadline = DateTime.UtcNow.AddSeconds(20);
    while (true)
    {
        try
        {
            return await Ipc.SendAsync(request, TimeSpan.FromMilliseconds(800));
        }
        catch (TimeoutException) when (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
        }
    }
}
