using System.Runtime.InteropServices;
using StorageLib.Abstractions;

namespace StorageLib.Tests.Connectors.Sftp;

/// <summary>Reads and writes through an <see cref="IStorage"/> handle with byte arrays.</summary>
public static class SftpTestFiles
{
    public static async Task WriteAsync(IStorage storage, string path, IntPtr handle, long offset, byte[] data)
    {
        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            await storage.WriteAsync(path, handle, offset, data.Length, buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static async Task<byte[]> ReadAsync(IStorage storage, string path, IntPtr handle, long offset, int size)
    {
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            int read = await storage.ReadAsync(path, handle, offset, size, buffer);
            byte[] result = new byte[read];
            Marshal.Copy(buffer, result, 0, read);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
