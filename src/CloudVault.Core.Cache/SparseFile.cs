using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CloudVault.Core.Cache;

public static class SparseFile
{
    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    /// <summary>Creates (or opens) a sparse file of the given logical size. Throws if the volume cannot hold sparse files.</summary>
    public static FileStream Create(string path, long size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        if (!DeviceIoControl(fs.SafeFileHandle, FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error(); fs.Dispose();
            throw new IOException("The cache folder must be on an NTFS drive (sparse files are required).", new Win32Exception(err));
        }
        if (fs.Length != size) fs.SetLength(size);
        return fs;
    }

    /// <summary>Bytes actually allocated on disk.</summary>
    public static long PhysicalSize(string path)
    {
        var low = GetCompressedFileSizeW(path, out var high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0) throw new Win32Exception();
        return ((long)high << 32) | low;
    }
}
