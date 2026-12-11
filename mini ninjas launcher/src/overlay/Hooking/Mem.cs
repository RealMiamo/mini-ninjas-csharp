using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay.Hooking;

/// <summary>
/// What the console's JS gets from Frida's <c>Memory.*</c> and <c>Module.*</c>, in C#.
/// </summary>
/// <remarks>
/// The console uses these ~110 times: <c>Memory.alloc</c> for out-parameters, <c>protect</c>
/// before patching, <c>scanSync</c> to find things, and string allocation for game calls.
/// <para>
/// ⚠ <see cref="Va"/> IS THE ONE TO GET RIGHT. Every RE'd address in the console is written as
/// <c>va(0x4f7310)</c> — a static address from the 0x400000 image, rebased onto wherever ninja.exe
/// actually loaded. Reading those as absolute would point into nothing.
/// </para>
/// </remarks>
internal static unsafe class Mem
{
    const uint PAGE_EXECUTE_READWRITE = 0x40;
    const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000;
    const uint PAGE_READWRITE = 0x04;

    static nint _base;

    /// <summary>ninja.exe's load address, for rebasing the console's static addresses.</summary>
    public static nint Base
    {
        get
        {
            if (_base == 0) _base = (nint)GetModuleHandleW(null);
            return _base;
        }
    }

    /// <summary>A static address from the 0x400000 image, rebased onto the running module.</summary>
    public static IntPtr Va(uint staticAddress) => (IntPtr)(Base + (nint)staticAddress - 0x400000);

    public static IntPtr Alloc(int bytes) =>
        VirtualAlloc(IntPtr.Zero, (UIntPtr)Math.Max(1, bytes), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);

    public static IntPtr AllocUtf16(string s)
    {
        var b = System.Text.Encoding.Unicode.GetBytes(s + "\0");
        var p = Alloc(b.Length);
        if (p != IntPtr.Zero) Marshal.Copy(b, 0, p, b.Length);
        return p;
    }

    public static IntPtr AllocAnsi(string s)
    {
        var b = System.Text.Encoding.ASCII.GetBytes(s + "\0");
        var p = Alloc(b.Length);
        if (p != IntPtr.Zero) Marshal.Copy(b, 0, p, b.Length);
        return p;
    }

    /// <summary>Turn freshly written bytes into code the processor will run.</summary>
    /// <remarks>
    /// Allocation is read/write only, deliberately - a page is made executable once what is on it
    /// is finished, never before.
    /// </remarks>
    public static bool MakeExecutable(IntPtr at, int len)
    {
        if (!VirtualProtect(at, (UIntPtr)Math.Max(1, len), PAGE_EXECUTE_READWRITE, out _)) return false;
        FlushInstructionCache(GetCurrentProcess(), at, (UIntPtr)Math.Max(1, len));
        return true;
    }

    [DllImport("kernel32.dll")]
    static extern bool FlushInstructionCache(IntPtr proc, IntPtr at, UIntPtr len);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    /// <summary>Make a range writable, run <paramref name="write"/>, then put the protection back.</summary>
    public static bool Patch(IntPtr at, int len, Action write)
    {
        if (!VirtualProtect(at, (UIntPtr)len, PAGE_EXECUTE_READWRITE, out var old)) return false;
        try { write(); } finally { VirtualProtect(at, (UIntPtr)len, old, out _); }
        return true;
    }

    /// <summary>
    /// Is this range safe to read right now?
    /// </summary>
    /// <remarks>
    /// ⚠ ALWAYS ASK BEFORE FOLLOWING A POINTER THE GAME GAVE US. Reading freed or unmapped memory
    /// raises a hardware fault that no try/catch can stop — it terminates the process. That is
    /// exactly how the achievement scanner killed the game.
    /// </remarks>
    /// <summary>
    /// Like <see cref="Readable"/>, but hands back the committed region's bounds.
    /// </summary>
    /// <remarks>
    /// ⚠ FOR CALLERS THAT PROBE MANY ADDRESSES IN A ROW. Readable costs a VirtualQuery SYSCALL
    /// every call, so a walk that steps through an array one stride at a time pays one syscall per
    /// step -- which on the render thread is a visible hitch. With the bounds in hand a caller can
    /// probe inside them for free and only query again when a step leaves the region.
    /// </remarks>
    public static bool ReadableRegion(IntPtr at, int len, out IntPtr lo, out IntPtr hi)
    {
        lo = hi = IntPtr.Zero;
        try
        {
            if (VirtualQuery(at, out var mbi, (uint)sizeof(MEMORY_BASIC_INFORMATION)) == 0) return false;
            if (mbi.State != MEM_COMMIT) return false;
            if ((mbi.Protect & 0x101) != 0) return false;
            if ((mbi.Protect & 0xEE) == 0) return false;
            lo = mbi.BaseAddress;
            hi = (IntPtr)((nint)mbi.BaseAddress + (nint)mbi.RegionSize);
            return (nint)at + len <= (nint)hi;
        }
        catch { return false; }
    }

    public static bool Readable(IntPtr at, int len)
    {
        try
        {
            if (VirtualQuery(at, out var mbi, (uint)sizeof(MEMORY_BASIC_INFORMATION)) == 0) return false;
            if (mbi.State != MEM_COMMIT) return false;
            if ((mbi.Protect & 0x101) != 0) return false;                 // NOACCESS / GUARD
            if ((mbi.Protect & 0xEE) == 0) return false;                  // nothing readable
            return (nint)at + len <= (nint)mbi.BaseAddress + (nint)mbi.RegionSize;
        }
        catch { return false; }
    }

    /// <summary>
    /// The import-table slot ninja.exe calls <paramref name="func"/> through, or null.
    /// </summary>
    /// <remarks>
    /// ⚠ PATCHING THE SLOT PATCHES ONLY THE GAME'S OWN CALLS, which is the whole reason to do it
    /// this way. The Frida version hooked the kernel32 function itself and then had to work out
    /// whose call it was looking at — it renamed the text-services and desktop-compositor objects
    /// by mistake and no copy survived startup. An import slot belongs to ninja.exe alone, so the
    /// question never arises.
    /// <para>
    /// ⚠ ONLY WORKS BEFORE THE GAME RUNS for anything it calls during start-up; the injector
    /// spawns the process suspended for exactly that reason.
    /// </para>
    /// </remarks>
    public static IntPtr* IatSlot(string dll, string func)
    {
        try
        {
            var b = (byte*)GetModuleHandleW(null);                // the exe itself
            if (b == null) return null;
            int e = *(int*)(b + 0x3c);
            uint importRva = *(uint*)(b + e + 0x18 + 0x60 + 8);   // DataDirectory[1] = IMPORT
            if (importRva == 0) return null;
            var desc = (IMAGE_IMPORT_DESCRIPTOR*)(b + importRva);
            for (; desc->Name != 0; desc++)
            {
                var name = Marshal.PtrToStringAnsi((IntPtr)(b + desc->Name)) ?? "";
                if (!name.Equals(dll, StringComparison.OrdinalIgnoreCase)) continue;
                var thunk = (IntPtr*)(b + desc->FirstThunk);
                uint lookup = desc->OriginalFirstThunk != 0 ? desc->OriginalFirstThunk : desc->FirstThunk;
                var orig = (uint*)(b + lookup);
                for (int i = 0; orig[i] != 0; i++)
                {
                    if ((orig[i] & 0x80000000) != 0) continue;     // imported by ordinal
                    var byName = b + orig[i] + 2;                  // skip the hint word
                    if ((Marshal.PtrToStringAnsi((IntPtr)byName) ?? "") == func) return thunk + i;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>Write one pointer through its page protection, putting the protection back.</summary>
    public static bool WritePtr(IntPtr* at, IntPtr value)
    {
        if (!VirtualProtect((IntPtr)at, (UIntPtr)sizeof(IntPtr), PAGE_EXECUTE_READWRITE, out var old))
            return false;
        *at = value;
        VirtualProtect((IntPtr)at, (UIntPtr)sizeof(IntPtr), old, out _);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IMAGE_IMPORT_DESCRIPTOR
    {
        public uint OriginalFirstThunk, TimeDateStamp, ForwarderChain, Name, FirstThunk;
    }

    public static IntPtr Export(string module, string name)
    {
        var m = GetModuleHandleW(module);
        if (m == IntPtr.Zero) m = LoadLibraryW(module);
        return m == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(m, name);
    }

    /// <summary>An export of a module already in hand.</summary>
    public static IntPtr ProcAddress(IntPtr module, string name) => GetProcAddress(module, name);

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State, Protect, Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualProtect(IntPtr addr, UIntPtr size, uint prot, out uint old);
    [DllImport("kernel32.dll")]
    static extern int VirtualQuery(IntPtr addr, out MEMORY_BASIC_INFORMATION mbi, uint len);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibraryW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr GetProcAddress(IntPtr m, [MarshalAs(UnmanagedType.LPStr)] string n);
}
