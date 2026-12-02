using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay;

/// <summary>
/// Lets a second copy of the game run: every named kernel object this copy asks for gets its own
/// name.
/// </summary>
/// <remarks>
/// Without this the second copy says "Mini Ninjas is already running on your system." and quits.
/// The game takes a named mutex as its single-instance lock and names the events its draw thread
/// waits on, and a name is global to the machine — so two copies share one lock and one set of
/// events, and the second one either refuses to start or waits on an event the other process
/// signals.
/// <para>
/// Each name gets <c>_&lt;pid&gt;</c> appended, which is unique per copy and the same within a copy,
/// so the lock is free and each copy's draw thread talks to itself.
/// </para>
/// <para>
/// ⚠ THE IMPORT TABLE, NOT THE API. Hooking kernel32 itself means seeing every call in the
/// process — including the ones user32, dwmapi and d3d9 make on the game's behalf — and the Frida
/// version got that wrong twice: a rule that skipped namespaced names skipped the single-instance
/// lock itself, and a rule that took every unnamespaced name renamed the text-services and desktop
/// compositor objects, after which no copy survived startup. ninja.exe's own import slots are
/// reached by ninja.exe's code and nothing else, so there is no rule to get wrong.
/// </para>
/// <para>
/// ⚠ EXACTLY THREE FUNCTIONS, because that is what the exe imports: <c>CreateMutexA</c>,
/// <c>OpenMutexA</c> and <c>CreateEventA</c>. There are no W variants and no semaphores in its
/// import table — <c>PulseEvent</c>, <c>SetEvent</c> and <c>ResetEvent</c> take a handle, not a
/// name, so they need nothing.
/// </para>
/// <para>
/// ⚠ IDEMPOTENT. The game asks for the same name more than once (create, then open) and our own
/// renamed string can come back in. Renaming twice would give one call <c>X_pid</c> and another
/// <c>X_pid_pid</c> — two different objects inside one process, so the draw thread would wait on
/// an event the main thread never signals.
/// </para>
/// </remarks>
internal static unsafe class SecondInstance
{
    static IntPtr _origCreateMutex, _origOpenMutex, _origCreateEvent;
    static string _suffix = "";

    public static bool Installed { get; private set; }
    public static int Renamed { get; private set; }

    public static bool Install()
    {
        if (Installed) return true;
        _suffix = "_" + Win32.GetCurrentProcessId();

        var cm = Mem.IatSlot("KERNEL32.dll", "CreateMutexA");
        var om = Mem.IatSlot("KERNEL32.dll", "OpenMutexA");
        var ce = Mem.IatSlot("KERNEL32.dll", "CreateEventA");
        if (cm == null && om == null && ce == null)
        {
            Win32.Log("second instance: the exe imports none of CreateMutexA/OpenMutexA/CreateEventA — not patched");
            return false;
        }

        if (cm != null)
        {
            _origCreateMutex = *cm;
            delegate* unmanaged[Stdcall]<IntPtr, int, byte*, IntPtr> mine = &CreateMutexDetour;
            if (!Mem.WritePtr(cm, (IntPtr)mine)) { Win32.Log("second instance: CreateMutexA slot refused"); return false; }
        }
        if (om != null)
        {
            _origOpenMutex = *om;
            delegate* unmanaged[Stdcall]<uint, int, byte*, IntPtr> mine = &OpenMutexDetour;
            if (!Mem.WritePtr(om, (IntPtr)mine)) { Win32.Log("second instance: OpenMutexA slot refused"); return false; }
        }
        if (ce != null)
        {
            _origCreateEvent = *ce;
            delegate* unmanaged[Stdcall]<IntPtr, int, int, byte*, IntPtr> mine = &CreateEventDetour;
            if (!Mem.WritePtr(ce, (IntPtr)mine)) { Win32.Log("second instance: CreateEventA slot refused"); return false; }
        }

        Installed = true;
        Win32.Log($"second instance: named objects get {_suffix} " +
                  $"(mutex={cm != null}, open={om != null}, event={ce != null})");
        return true;
    }

    /// <summary>
    /// The renamed name, in memory the call can use, or null to leave the name alone.
    /// </summary>
    /// <remarks>
    /// ⚠ THE BUFFER MUST OUTLIVE THE CALL and this runs on the game's own threads, so it is a
    /// plain native allocation that is never freed. The number of distinct names a run asks for is
    /// a handful; leaking them is the correct trade against a freed string being read inside
    /// kernel32.
    /// </remarks>
    static byte* Rename(byte* name)
    {
        if (name == null) return null;                       // unnamed: nothing to do
        try
        {
            var s = Marshal.PtrToStringAnsi((IntPtr)name);
            if (string.IsNullOrEmpty(s)) return null;
            if (s.EndsWith(_suffix, StringComparison.Ordinal)) return null;   // already ours
            var p = (byte*)Mem.AllocAnsi(s + _suffix);
            if (p == null) return null;
            Renamed++;
            Win32.Log("second instance: " + s + " -> " + s + _suffix);
            return p;
        }
        catch { return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static IntPtr CreateMutexDetour(IntPtr sa, int initialOwner, byte* name)
    {
        var mine = Rename(name);
        return ((delegate* unmanaged[Stdcall]<IntPtr, int, byte*, IntPtr>)_origCreateMutex)(
            sa, initialOwner, mine != null ? mine : name);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static IntPtr OpenMutexDetour(uint access, int inherit, byte* name)
    {
        var mine = Rename(name);
        return ((delegate* unmanaged[Stdcall]<uint, int, byte*, IntPtr>)_origOpenMutex)(
            access, inherit, mine != null ? mine : name);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static IntPtr CreateEventDetour(IntPtr sa, int manualReset, int initialState, byte* name)
    {
        var mine = Rename(name);
        return ((delegate* unmanaged[Stdcall]<IntPtr, int, int, byte*, IntPtr>)_origCreateEvent)(
            sa, manualReset, initialState, mine != null ? mine : name);
    }
}
