using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay.Hooking;

/// <summary>
/// Walking the process's own memory, which is how several things in the engine get found.
/// </summary>
/// <remarks>
/// This is the stand-in for Frida's <c>Process.enumerateRanges('rw-')</c>. Tuning blocks, object
/// tables and vtable instances are not at fixed addresses, so they are located by what they
/// CONTAIN - a signature of values that nothing else plausibly holds.
/// <para>
/// ⚠ THERE IS A BUDGET, AND IT IS NOT OPTIONAL. These scans run on the render thread, and sweeping
/// every committed page synchronously froze the game outright when the JS console first tried it.
/// <see cref="Regions"/> therefore skips anything implausibly large and stops once the caller has
/// what it asked for.
/// </para>
/// </remarks>
internal static unsafe class Scan
{
    const uint MEM_COMMIT = 0x1000;
    const uint PAGE_READWRITE = 0x04, PAGE_EXECUTE_READWRITE = 0x40, PAGE_WRITECOPY = 0x08;
    const uint PAGE_GUARD = 0x100, PAGE_NOACCESS = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryBasicInformation
    {
        public IntPtr BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State, Protect, Type;
    }

    /// <summary>
    /// Every committed, writable, non-guard region, smallest address first.
    /// </summary>
    /// <param name="maxRegionBytes">Regions bigger than this are skipped as implausible.</param>
    /// <param name="budgetBytes">Stop once this much has been offered up.</param>
    public static IEnumerable<(IntPtr Base, int Size)> Regions(
        int maxRegionBytes = 0x4000000, long budgetBytes = 0x18000000)
    {
        nint at = 0x10000;
        long seen = 0;
        while (at < 0x7ff00000 && seen < budgetBytes)
        {
            if (VirtualQuery((IntPtr)at, out var mbi, (UIntPtr)(uint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
                break;
            nint size = mbi.RegionSize;
            if (size <= 0) break;

            bool writable = mbi.Protect is PAGE_READWRITE or PAGE_EXECUTE_READWRITE or PAGE_WRITECOPY;
            bool usable = mbi.State == MEM_COMMIT && writable
                          && (mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS)) == 0;

            if (usable && size <= maxRegionBytes)
            {
                seen += size;
                yield return (mbi.BaseAddress, (int)size);
            }
            at = (nint)mbi.BaseAddress + size;
        }
    }

    /// <summary>
    /// Find addresses whose surrounding floats match <paramref name="probe"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ NEVER ANCHOR ON THE FIELD YOU ARE ABOUT TO CHANGE. A signature that includes the value
    /// being written stops matching the moment it is written, and - worse - matches a TEMPLATE copy
    /// rather than the live one the engine reads. The JS console learnt this the hard way: its
    /// first tuning-struct match read 5.0 at scan time and 0.00 by the time the write landed,
    /// because the AI was reading a different instance. So signatures use defaults nobody touches,
    /// and the caller writes to EVERY match.
    /// </remarks>
    /// <param name="probe">Given a float reader indexed from the candidate, says whether it fits.</param>
    /// <param name="max">Stop after this many hits.</param>
    public static List<IntPtr> FindFloats(Func<FloatWindow, bool> probe, int max = 8)
    {
        var hits = new List<IntPtr>();
        foreach (var (rbase, size) in Regions())
        {
            int words = (size & ~3) / 4;
            if (words < 0x40) continue;
            var f = (float*)rbase;
            for (int i = 0; i + 0x40 < words; i++)
            {
                if (!probe(new FloatWindow(f + i, words - i))) continue;
                hits.Add((IntPtr)(f + i));
                if (hits.Count >= max) return hits;
            }
        }
        return hits;
    }

    /// <summary>A bounds-checked view of the floats at a candidate address.</summary>
    public readonly struct FloatWindow(float* at, int remaining)
    {
        readonly float* _at = at;
        readonly int _remaining = remaining;

        public float this[int i] => i >= 0 && i < _remaining ? _at[i] : float.NaN;
        public IntPtr Address => (IntPtr)_at;
    }

    [DllImport("kernel32.dll")]
    static extern UIntPtr VirtualQuery(IntPtr at, out MemoryBasicInformation buf, UIntPtr len);
}
