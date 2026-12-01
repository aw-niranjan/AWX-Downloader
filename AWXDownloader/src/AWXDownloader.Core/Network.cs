using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AWXDownloader.Core;

/// <summary>
/// Encrypts saved passwords with Windows data protection, tied to the signed-in user.
/// The settings file therefore never holds a password in readable form.
/// </summary>
public static class Secret
{
    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Saved passwords need Windows.");
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));
    }

    /// <summary>Returns the password, or an empty string when it cannot be read (for example on another PC or account).</summary>
    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !OperatingSystem.IsWindows()) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return "";
        }
    }
}

public enum ProxyMode { System, None, Custom }

public enum ProxyKind { Http, Socks5 }

public sealed class ProxySettings
{
    public ProxyMode Mode { get; set; } = ProxyMode.System;
    public ProxyKind Kind { get; set; } = ProxyKind.Http;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 8080;
    public string UserName { get; set; } = "";
    public string PasswordProtected { get; set; } = "";

    public Uri? Address =>
        Mode == ProxyMode.Custom && !string.IsNullOrWhiteSpace(Host) &&
        Uri.TryCreate($"{(Kind == ProxyKind.Socks5 ? "socks5" : "http")}://{Host.Trim()}:{Port}", UriKind.Absolute, out var uri)
            ? uri
            : null;
}

/// <summary>A user name and password for one website, sent as HTTP Basic authentication.</summary>
public sealed class SiteLogin
{
    public string Host { get; set; } = "";
    public string UserName { get; set; } = "";
    public string PasswordProtected { get; set; } = "";

    /// <summary>True for the site itself and its subdomains: "example.com" covers "files.example.com".</summary>
    public bool Matches(string host)
    {
        var site = Host.Trim().TrimStart('.');
        return site.Length > 0 &&
               (host.Equals(site, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Accepts what people paste (an address, or a name with a path) and keeps just the host.</summary>
    public static string NormalizeHost(string input)
    {
        var text = input.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0) return uri.Host.ToLowerInvariant();
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];
        var colon = text.IndexOf(':');
        if (colon >= 0) text = text[..colon];
        return text.ToLowerInvariant();
    }
}

/// <summary>
/// The proxy every connection goes through. It reads the current settings on each request, so
/// changing the proxy in Settings takes effect without restarting the app.
/// </summary>
public sealed class SwitchableProxy : IWebProxy
{
    private volatile ProxySettings _settings = new();

    public void Update(ProxySettings settings) => _settings = settings;

    public Uri? GetProxy(Uri destination)
    {
        var settings = _settings;
        return settings.Mode switch
        {
            ProxyMode.Custom => settings.Address,
            ProxyMode.System => HttpClient.DefaultProxy.GetProxy(destination),
            _ => null,
        };
    }

    public bool IsBypassed(Uri destination)
    {
        var settings = _settings;
        return settings.Mode switch
        {
            ProxyMode.None => true,
            // This PC is always reached directly; a proxy could not connect back to it anyway.
            ProxyMode.Custom => settings.Address is null || destination.IsLoopback,
            _ => HttpClient.DefaultProxy.IsBypassed(destination),
        };
    }

    public ICredentials? Credentials
    {
        get
        {
            var settings = _settings;
            if (settings.Mode == ProxyMode.System) return HttpClient.DefaultProxy.Credentials ?? CredentialCache.DefaultCredentials;
            if (settings.Mode == ProxyMode.Custom && settings.UserName.Length > 0)
                return new NetworkCredential(settings.UserName, Secret.Unprotect(settings.PasswordProtected));
            return null;
        }
        set { /* credentials come from settings */ }
    }
}
