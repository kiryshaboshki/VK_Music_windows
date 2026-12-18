using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VkMusic.Desktop.Services;

public static partial class MemoryTrimmer
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSize(IntPtr proc, nint min, nint max);

    public static void TrimWorkingSet(bool aggressive = false)
    {
        try
        {
            if (aggressive)
            {
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                GC.WaitForPendingFinalizers();
            }
            using var proc = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(proc.Handle, -1, -1);
        }
        catch
        {
            // Ignore
        }
    }
}
