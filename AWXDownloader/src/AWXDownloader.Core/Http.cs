using System.Net;
using System.Net.Sockets;

namespace AWXDownloader.Core;

/// <summary>The server answered with a status that will not improve by retrying (or might, see <see cref="IsTransient"/>).</summary>
public sealed class HttpStatusException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public HttpStatusException(HttpStatusCode status, string? reason)
        : base($"Server returned {(int)status} {reason ?? status.ToString()}")
        => StatusCode = status;

    public bool IsTransient =>
        (int)StatusCode >= 500 || StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
}

/// <summary>The remote file is no longer the one that was partly downloaded, so saved progress is useless.</summary>
public sealed class RemoteChangedException : Exception
{
    public RemoteChangedException() : base("The file changed on the server.") { }
}

public sealed class DownloadFailedException : Exception
{
    public DownloadFailedException(string message, Exception? inner = null) : base(message, inner) { }
}

public static class Http
{
    /// <summary>Only these request headers may be supplied from outside (the browser extension).</summary>
    public static readonly string[] AllowedHeaders = { "Referer", "Cookie", "User-Agent" };

    public const string DefaultUserAgent = "AWXDownloader/1.0";

    public static HttpClient CreateClient(IWebProxy? proxy = null)
    {
        var handler = new SocketsHttpHandler
        {
            // Byte ranges are offsets into the stored file, so the body must never be transformed.
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            MaxConnectionsPerServer = 128,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
        };
        if (proxy is not null)
        {
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static HttpRequestMessage Request(DownloadItem item, Settings settings, string? url = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url ?? item.Url);

        // A saved login for this site is sent up front, as HTTP Basic authentication.
        if (request.RequestUri is { } address && settings.LoginFor(address) is { } login)
        {
            var pair = $"{login.UserName}:{Secret.Unprotect(login.PasswordProtected)}";
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(pair)));
        }

        foreach (var name in AllowedHeaders)
            if (item.Headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) &&
                value.IndexOfAny(new[] { '\r', '\n' }) < 0)
                request.Headers.TryAddWithoutValidation(name, value);

        if (!request.Headers.Contains("User-Agent"))
            request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        return request;
    }

    /// <summary>Whether a failed attempt is worth repeating.</summary>
    public static bool IsTransient(Exception ex) => ex switch
    {
        HttpStatusException status => status.IsTransient,
        RemoteChangedException or DownloadFailedException or NotSupportedException => false,
        HttpRequestException or IOException or SocketException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    public static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(15_000, 400 * Math.Pow(2, Math.Min(attempt, 6) - 1)));
}
