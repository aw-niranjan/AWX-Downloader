using System.Security.Cryptography;
using System.Text;

namespace AWXDownloader.Core;

/// <summary>
/// Where this copy of the app keeps its data and how it names the things only one copy may own.
/// Setting the AWX_DATA_DIR environment variable gives a fully separate profile (its own list,
/// settings, single-instance lock and pipe), which is how a second copy can run for testing
/// without touching the user's real one.
/// </summary>
public static class AppIdentity
{
    public const string DataDirectoryVariable = "AWX_DATA_DIR";

    public static string DataDirectory { get; } = ResolveDataDirectory();

    /// <summary>Empty for the normal profile; a short tag derived from the folder for any other.</summary>
    public static string InstanceSuffix { get; } = ResolveSuffix();

    public static string PipeName => "AWXDownloader.Ipc.v1" + InstanceSuffix;
    public static string MutexName => "AWXDownloader.SingleInstance" + InstanceSuffix;

    private static string? Override
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(DataDirectoryVariable);
            return string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value);
        }
    }

    private static string ResolveDataDirectory() =>
        Override ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AWX Downloader");

    private static string ResolveSuffix()
    {
        if (Override is not { } path) return "";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
        return "." + Convert.ToHexString(hash, 0, 4);
    }
}
