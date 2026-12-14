using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay.Hooking;

/// <summary>
/// A generic inline hook: <c>Hook(address, detour)</c> returns a pointer that calls the original.
/// </summary>
/// <remarks>
/// This is the C# stand-in for Frida's <c>Interceptor.attach</c>, which the console leans on in 65
/// places. A 5-byte <c>JMP</c> goes at the function start; the instructions it displaces are
/// copied to a trampoline that jumps back just past them.
/// <para>
/// ⚠ IT REFUSES RATHER THAN GUESSES. If the prologue cannot be decoded, or begins with a relative
/// jump or call (whose target is relative to where it sat), <see cref="Install"/> returns null and
/// the caller must leave that function alone. Patching anyway is how a process dies with no
/// message at all.
/// </para>
/// </remarks>
internal static unsafe class Detour
{
    const uint PAGE_EXECUTE_READWRITE = 0x40;
    const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000;

    internal sealed class Entry
    {
        public IntPtr Target, Trampoline;
        public byte[] Original = [];
    }

    static readonly List<Entry> _installed = [];

    /// <summary>Hooked functions, for anything that wants to report on them.</summary>
    public static int Count => _installed.Count;

    /// <summary>
    /// Redirect <paramref name="target"/> to <paramref name="detour"/>.
    /// </summary>
    /// <returns>A callable pointer to the original, or <see cref="IntPtr.Zero"/> if unsafe.</returns>
    public static IntPtr Install(IntPtr target, IntPtr detour)
    {
        if (detour == IntPtr.Zero) return IntPtr.Zero;
        var tramp = Prepare(target, out var pending);
        if (tramp == IntPtr.Zero) return tramp;
        return Commit(pending, detour) ? tramp : IntPtr.Zero;
    }

    /// <summary>
    /// Build the trampoline for <paramref name="target"/> WITHOUT redirecting it yet.
    /// </summary>
    /// <remarks>
    /// ⚠ A DETOUR THAT NEEDS ITS OWN TRAMPOLINE'S ADDRESS CANNOT USE <see cref="Install"/>.
    /// A generated stub has to contain a jump to the trampoline, so it can only be finished once
    /// the trampoline exists - but Install redirects the target as its last act, which would leave
    /// the function pointing at a stub whose exit jump is still blank. On a function the game calls
    /// every frame that gap is long enough to be entered, and the crash it produces says nothing.
    /// So: Prepare, finish the stub, then <see cref="Commit"/>.
    /// </remarks>
    /// <returns>The trampoline, or zero when the prologue cannot safely be moved.</returns>
    public static IntPtr Prepare(IntPtr target, out Entry? pending)
    {
        pending = null;
        if (target == IntPtr.Zero) return IntPtr.Zero;
        foreach (var e in _installed) if (e.Target == target) return e.Trampoline;

        var p = (byte*)target;
        int steal = Ldasm.SafeSteal(p, 5);
        if (steal < 5) return IntPtr.Zero;            // undecodable, or relative control flow

        var tramp = VirtualAlloc(IntPtr.Zero, (UIntPtr)(steal + 5), MEM_COMMIT | MEM_RESERVE,
                                 PAGE_EXECUTE_READWRITE);
        if (tramp == IntPtr.Zero) return IntPtr.Zero;

        var t = (byte*)tramp;
        var original = new byte[steal];
        for (int i = 0; i < steal; i++) { t[i] = p[i]; original[i] = p[i]; }
        t[steal] = 0xE9;
        *(int*)(t + steal + 1) = (int)((nint)target + steal - ((nint)tramp + steal + 5));

        pending = new Entry { Target = target, Trampoline = tramp, Original = original };
        return tramp;
    }

    /// <summary>Redirect a prepared target. Null means it was already hooked - nothing to do.</summary>
    public static bool Commit(Entry? pending, IntPtr detour)
    {
        if (pending is null) return true;
        if (detour == IntPtr.Zero) return false;
        var target = pending.Target;
        int steal = pending.Original.Length;
        var p = (byte*)target;

        if (!VirtualProtect(target, (UIntPtr)steal, PAGE_EXECUTE_READWRITE, out var old))
            return false;
        p[0] = 0xE9;
        *(int*)(p + 1) = (int)((nint)detour - ((nint)target + 5));
        for (int i = 5; i < steal; i++) p[i] = 0x90;   // keep the instruction boundary clean
        VirtualProtect(target, (UIntPtr)steal, old, out _);
        FlushInstructionCache(GetCurrentProcess(), target, (UIntPtr)steal);

        _installed.Add(pending);
        return true;
    }

    /// <summary>
    /// Like <see cref="Install"/>, but when the function is hooked already the new detour goes IN FRONT of the one
    /// there: what it gets back to call is that detour (which calls the original in its turn).
    /// </summary>
    /// <remarks>
    /// ⚠ INSTALL ALONE WOULD LEAVE THE SECOND ONE OUT. It hands back the trampoline of a function hooked already and
    /// redirects nothing, so a second hook on DrawIndexedPrimitive (the shading sliders and the live Inventory both
    /// want it) would simply never be called. ⚠ The jump is rewritten in place: call this from the thread that
    /// calls the function (the device's), never while another thread may be running through it.
    /// </remarks>
    public static IntPtr Chain(IntPtr target, IntPtr detour)
    {
        if (target == IntPtr.Zero || detour == IntPtr.Zero) return IntPtr.Zero;
        Entry? e = null;
        foreach (var x in _installed) if (x.Target == target) e = x;
        if (e is null) return Install(target, detour);
        var p = (byte*)target;
        if (p[0] != 0xE9) return IntPtr.Zero;
        var before = (IntPtr)((nint)target + 5 + *(int*)(p + 1));
        if (before == detour) return IntPtr.Zero;
        if (!VirtualProtect(target, (UIntPtr)5, PAGE_EXECUTE_READWRITE, out var old)) return IntPtr.Zero;
        *(int*)(p + 1) = (int)((nint)detour - ((nint)target + 5));
        VirtualProtect(target, (UIntPtr)5, old, out _);
        FlushInstructionCache(GetCurrentProcess(), target, (UIntPtr)5);
        return before;
    }

    /// <summary>Put a function back the way it was.</summary>
    public static bool Remove(IntPtr target)
    {
        for (int i = 0; i < _installed.Count; i++)
        {
            var e = _installed[i];
            if (e.Target != target) continue;
            if (!VirtualProtect(target, (UIntPtr)e.Original.Length, PAGE_EXECUTE_READWRITE, out var old))
                return false;
            var p = (byte*)target;
            for (int k = 0; k < e.Original.Length; k++) p[k] = e.Original[k];
            VirtualProtect(target, (UIntPtr)e.Original.Length, old, out _);
            FlushInstructionCache(GetCurrentProcess(), target, (UIntPtr)e.Original.Length);
            _installed.RemoveAt(i);
            return true;
        }
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualProtect(IntPtr addr, UIntPtr size, uint prot, out uint old);
    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")]
    static extern bool FlushInstructionCache(IntPtr proc, IntPtr addr, UIntPtr size);
}
