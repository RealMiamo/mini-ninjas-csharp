using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// DEV: a hardware write-watchpoint on one address -- which code writes it, and from where.
/// </summary>
/// <remarks>
/// Built to answer one question (2026-11-23): what writes the other player's body's draw-entry
/// position (+0x34) every frame, and so why it stops after an effect spawns nearby. DR0 is set on
/// every thread of the process (write, 4 bytes); a vectored handler logs the writing EIP and the code
/// addresses on its stack, up to a few distinct writers, then disarms everywhere. Left out of release
/// builds (SHIP_BUILD).
/// </remarks>
internal static unsafe class EntryWatch
{
    [DllImport("kernel32.dll")] static extern IntPtr AddVectoredExceptionHandler(uint first, IntPtr handler);
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll")] static extern bool Thread32First(IntPtr snap, byte* te);
    [DllImport("kernel32.dll")] static extern bool Thread32Next(IntPtr snap, byte* te);
    [DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll")] static extern uint SuspendThread(IntPtr h);
    [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GetThreadContext(IntPtr h, byte* ctx);
    [DllImport("kernel32.dll")] static extern bool SetThreadContext(IntPtr h, byte* ctx);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    const uint THREAD_ALL = 0x001F03FF, TH32CS_SNAPTHREAD = 0x4, CONTEXT_DEBUG = 0x10010;
    const int CTX_SIZE = 0x2cc, C_DR0 = 4, C_DR6 = 0x14, C_DR7 = 0x18, C_EIP = 184, C_ESP = 196;
    const int MAX_HITS = 6;

    static bool _installed, _armed, _done;
    static uint _addr;
    static int _hits, _traps;
    static readonly HashSet<uint> _eips = [];

    public static bool Done => _done;

    /// <summary>Arm a write watchpoint on <paramref name="addr"/> (4 bytes), once per process.</summary>
    public static void Arm(IntPtr addr, string what)
    {
#if !SHIP_BUILD
        try
        {
            if (_armed || _done) return;
            if (!_installed)
            {
                AddVectoredExceptionHandler(1, (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&OnException);
                _installed = true;
            }
            _addr = (uint)(nint)addr;
            _armed = true;
            // from a worker: SetAll cannot set the CALLING thread (the render thread -- maybe the writer)
            new Thread(() =>
            {
                try { int n = SetAll(_addr, true); Win32.Log($"entry watch: armed a write watchpoint on 0x{_addr:x} ({what}) on {n} thread(s)"); }
                catch (Exception e) { Win32.Log("entry watch arm: " + e.Message); }
            }) { IsBackground = true }.Start();
        }
        catch (Exception e) { Win32.Log("entry watch: " + e.Message); }
#endif
    }

    static int SetAll(uint addr, bool on)
    {
        int n = 0;
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == (IntPtr)(-1)) return 0;
        var te = stackalloc byte[28];
        *(uint*)te = 28;
        uint me = GetCurrentProcessId(), self = GetCurrentThreadId();
        var ctxBuf = stackalloc byte[CTX_SIZE + 16];
        var ctx = (byte*)(((nint)ctxBuf + 15) & ~15);
        if (Thread32First(snap, te))
        {
            do
            {
                uint tid = *(uint*)(te + 8), owner = *(uint*)(te + 12);
                if (owner != me || tid == self) continue;
                var h = OpenThread(THREAD_ALL, false, tid);
                if (h == IntPtr.Zero) continue;
                if (SuspendThread(h) != 0xFFFFFFFF)
                {
                    new Span<byte>(ctx, CTX_SIZE).Clear();
                    *(uint*)ctx = CONTEXT_DEBUG;
                    if (GetThreadContext(h, ctx))
                    {
                        if (on) { *(uint*)(ctx + C_DR0) = addr; *(uint*)(ctx + C_DR7) = (*(uint*)(ctx + C_DR7) & ~0xF0003u) | 0x000D0001u; }
                        else { *(uint*)(ctx + C_DR0) = 0; *(uint*)(ctx + C_DR7) &= ~0xF0003u; }
                        *(uint*)(ctx + C_DR6) = 0;
                        if (SetThreadContext(h, ctx)) n++;
                    }
                    ResumeThread(h);
                }
                CloseHandle(h);
            }
            while (Thread32Next(snap, te));
        }
        CloseHandle(snap);
        return n;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int OnException(IntPtr pointers)
    {
        try
        {
            var rec = *(IntPtr*)pointers;
            var ctx = *(byte**)(pointers + 4);
            if (*(uint*)rec != 0x80000004) return 0;               // not a single step / debug trap
            uint dr6 = *(uint*)(ctx + C_DR6);
            if ((dr6 & 1) == 0 || !_armed) return 0;
            *(uint*)(ctx + C_DR6) = 0;
            uint eip = *(uint*)(ctx + C_EIP), esp = *(uint*)(ctx + C_ESP);
            if (_hits < MAX_HITS && _eips.Add(eip))
            {
                _hits++;
                var sb = new StringBuilder();
                uint lo = (uint)(nint)Mem.Va(0x401000), hi = (uint)(nint)Mem.Va(0x760000);
                int found = 0;
                for (int i = 0; i < 256 && found < 10; i++)
                {
                    var p = (IntPtr)(esp + 4u * (uint)i);
                    if (!Mem.Readable(p, 4)) break;
                    uint w = *(uint*)p;
                    if (w >= lo && w < hi) { sb.Append($" 0x{w:x}"); found++; }
                }
                Win32.Log($"entry watch: 0x{_addr:x} written at eip 0x{eip:x}; code on the stack:{sb}");
            }
            _traps++;
            if (_hits >= MAX_HITS || _eips.Count >= 3 || _traps > 300)
            {
                // disarm in THIS thread's context now; the others from a worker
                *(uint*)(ctx + C_DR7) &= ~0xF0003u;
                *(uint*)(ctx + C_DR0) = 0;
                if (_armed)
                {
                    _armed = false; _done = true;
                    new Thread(() => { try { int n = SetAll(0, false); Win32.Log($"entry watch: disarmed on {n} thread(s)"); } catch { } }) { IsBackground = true }.Start();
                }
            }
            return -1;                                              // EXCEPTION_CONTINUE_EXECUTION
        }
        catch { return 0; }
    }
}
