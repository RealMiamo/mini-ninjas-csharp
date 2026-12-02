using System.Runtime.InteropServices;
using System.Text;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay;

/// <summary>
/// When the game FREEZES, say where: the game thread's instruction pointer and the code addresses
/// on its stack, written to the log once per freeze.
/// </summary>
/// <remarks>
/// 2026-11-22 18:40: both copies "stopped responding" (Windows AppHangB1) a moment after the remote
/// body appeared on C01 -- a hang writes no dump, and the log just stops. The player-step hook beats
/// <see cref="Beat"/> every game frame; if a level was running and no beat has come for 3 s, this
/// thread suspends the game thread, reads its CONTEXT (x86: ContextFlags +0, Ebp +180, Eip +184,
/// Esp +196 -- six debug registers, see the captain-crash notes), resumes it, and logs.
/// </remarks>
internal static unsafe class Watchdog
{
    [DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll")] static extern uint SuspendThread(IntPtr h);
    [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GetThreadContext(IntPtr h, byte* ctx);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    const uint THREAD_ALL = 0x001F03FF;
    const uint CONTEXT_FULL = 0x10007;
    const int CONTEXT_SIZE = 0x2cc, CTX_EBP = 180, CTX_EIP = 184, CTX_ESP = 196;

    static volatile uint _gameThread;
    static long _beatAt, _drawAt;

    /// <summary>From the render hook: drawing still happening means a loading screen, not a freeze.</summary>
    public static void Drew() => Interlocked.Exchange(ref _drawAt, Environment.TickCount64);
    static Thread? _thread;
    static int _reports;

    /// <summary>From the game thread, once a frame.</summary>
    public static void Beat()
    {
        if (_gameThread == 0) _gameThread = GetCurrentThreadId();
        Interlocked.Exchange(ref _beatAt, Environment.TickCount64);
        if (_thread == null)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "mn-watchdog" };
            _thread.Start();
        }
    }

    static void Run()
    {
        bool reported = false;
        while (true)
        {
            Thread.Sleep(500);
            long at = Interlocked.Read(ref _beatAt);
            long idle = Environment.TickCount64 - at;
            long drawIdle = Environment.TickCount64 - Interlocked.Read(ref _drawAt);
            // ⚠ BOTH STOPPED: a loading screen or the menu stops the player's frames but keeps drawing
            if (idle < 3000 || drawIdle < 3000) { reported = false; continue; }
            if (reported || _reports >= 5 || _gameThread == 0) continue;
            reported = true;
            _reports++;
            try { Report(idle); } catch (Exception e) { Win32.Log("watchdog: " + e.Message); }
        }
    }

    /// <summary>A register's value, named: an object's RTTI class, a geom's name (+0x6c) and owner (+0x60).</summary>
    static string Describe(uint v)
    {
        try
        {
            if (v < 0x10000 || v >= 0x7ff00000 || !Mem.Readable((IntPtr)v, 0x70)) return $"0x{v:x}";
            uint w0 = *(uint*)v;
            string cls = w0 > 0x700000 && w0 < 0x900000 ? Rtti.Name(w0) : "";
            string name = "";
            uint np = *(uint*)(v + 0x6c);
            if (np > 0x10000 && np < 0x7ff00000 && Mem.Readable((IntPtr)np, 2))
            {
                var p = (byte*)np; int n = 0;
                while (n < 40 && p[n] >= 0x20 && p[n] < 0x7f) n++;
                if (n > 0 && (n == 40 || p[n] == 0)) name = new string((sbyte*)p, 0, n);
            }
            uint own = *(uint*)(v + 0x60);
            string ownCls = own > 0x10000 && own < 0x7ff00000 && Mem.Readable((IntPtr)own, 4) && *(uint*)own > 0x700000 && *(uint*)own < 0x900000 ? Rtti.Name(*(uint*)own) : "";
            return $"0x{v:x}" + (cls.Length > 0 ? $"<{cls}>" : "") + (name.Length > 0 ? $"\"{name}\"" : "") + (ownCls.Length > 0 ? $"(owner {ownCls} 0x{own:x})" : "");
        }
        catch { return $"0x{v:x}"; }
    }

    static void Report(long idle)
    {
        var h = OpenThread(THREAD_ALL, false, _gameThread);
        if (h == IntPtr.Zero) { Win32.Log("watchdog: the game has not stepped for " + idle + " ms, and its thread cannot be opened"); return; }
        var ctx = stackalloc byte[CONTEXT_SIZE + 16];
        var c = (byte*)(((nint)ctx + 15) & ~15);
        new Span<byte>(c, CONTEXT_SIZE).Clear();
        *(uint*)c = CONTEXT_FULL;
        uint eip = 0, esp = 0, ebp = 0;
        var regs = new StringBuilder();
        var stack = new List<uint>();
        if (SuspendThread(h) != 0xFFFFFFFF)
        {
            try
            {
                if (GetThreadContext(h, c))
                {
                    eip = *(uint*)(c + CTX_EIP); esp = *(uint*)(c + CTX_ESP); ebp = *(uint*)(c + CTX_EBP);
                    // ⚠ WHICH OBJECT the loop is on: every register, and [esp+0x10] (the current
                    // child in 0x45aa70's walk), each named -- class by RTTI, a geom by its name
                    foreach (var (nm, off) in (ReadOnlySpan<(string, int)>)[("eax", 176), ("ebx", 164), ("ecx", 172), ("edx", 168), ("esi", 160), ("edi", 156), ("ebp", 180)])
                        regs.Append($" {nm}={Describe(*(uint*)(c + off))}");
                    if (Mem.Readable((IntPtr)(esp + 0x10), 4)) regs.Append($" [esp+10]={Describe(*(uint*)(esp + 0x10))}");
                    // code addresses on its stack: the call chain, roughly
                    uint lo = (uint)(nint)Mem.Va(0x401000), hi = (uint)(nint)Mem.Va(0x760000);
                    for (int i = 0; i < 512 && stack.Count < 16; i++)
                    {
                        var p = (IntPtr)(esp + 4u * (uint)i);
                        if (!Mem.Readable(p, 4)) break;
                        uint w = *(uint*)p;
                        if (w >= lo && w < hi) stack.Add(w);
                    }
                }
            }
            finally { ResumeThread(h); }
        }
        CloseHandle(h);
        var sb = new StringBuilder();
        foreach (var w in stack) sb.Append($" 0x{w:x}");
        Win32.Log($"watchdog: THE GAME IS STUCK -- no frame for {idle} ms. Game thread at eip 0x{eip:x} (esp 0x{esp:x}, ebp 0x{ebp:x}); "
                  + $"code on its stack:{sb}\n   registers:{regs}");
    }
}
