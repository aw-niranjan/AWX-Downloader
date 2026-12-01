using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AWXDownloader.Core;

internal static class SparseFile
{
    private const uint FsctlSetSparse = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle handle, uint controlCode, IntPtr inBuffer, uint inSize,
        IntPtr outBuffer, uint outSize, out uint bytesReturned, IntPtr overlapped);

    /// <summary>
    /// Marks the file sparse so that writing near the end of a large, freshly sized file does not
    /// make NTFS zero-fill everything before it. Best effort: failure only costs speed.
    /// </summary>
    public static void TryMarkSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { }
    }
}
