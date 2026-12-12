using System.Runtime.InteropServices;

namespace Skiff.Services;

/// <summary>
/// System physical-memory facts for the governance path, read through
/// <c>GlobalMemoryStatusEx</c>. Extracted from <c>MainWindow</c> unchanged.
/// </summary>
public static class SystemMemory
{
    /// <summary>System available physical memory below this fraction defers the prewarm.</summary>
    private const double SystemMemoryLowFraction = 0.10;

    /// <summary>
    /// System available physical memory and the 10% low-memory threshold in bytes.
    /// A failed call reports "plenty available" so a missing counter can only ever
    /// fail to defer, never spuriously cold-restart.
    /// </summary>
    public static (long AvailableBytes, long LowThresholdBytes) Read()
    {
        var status = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>(),
        };

        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
        {
            return (long.MaxValue, 1);
        }

        var total = (long)Math.Min(status.TotalPhys, long.MaxValue);
        var available = (long)Math.Min(status.AvailPhys, long.MaxValue);
        return (available, Math.Max(1L, (long)(total * SystemMemoryLowFraction)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
