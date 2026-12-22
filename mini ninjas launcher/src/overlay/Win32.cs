using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay;

/// <summary>The handful of OS calls the overlay needs, and a log it can write from inside the game.</summary>
internal static class Win32
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr LoadLibraryW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
    internal static extern IntPtr GetProcAddress(IntPtr mod, [MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool VirtualProtect(IntPtr addr, UIntPtr size, uint prot, out uint old);

    [DllImport("kernel32.dll")]
    internal static extern void RtlMoveMemory(IntPtr dst, IntPtr src, UIntPtr n);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint prot);

    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentProcessId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")]
    internal static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    internal static extern int mciSendStringW(string cmd, IntPtr ret, int retLen, IntPtr cb);

    internal const uint PAGE_EXECUTE_READWRITE = 0x40;
    internal const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000;

    /// <summary>
    /// Append a line to a log beside the game.
    /// </summary>
    /// <remarks>
    /// ⚠ THERE IS NO OTHER WAY TO SEE WHAT HAPPENS IN HERE. This code runs inside ninja.exe with no
    /// console and no debugger attached; a silent failure in the hook is otherwise invisible and
    /// indistinguishable from "the overlay did not draw". Every step writes a line.
    /// </remarks>
    /// <remarks>
    /// ⚠ IDENTICAL CONSECUTIVE LINES COLLAPSE. A runaway hook wrote the same message 49,344
    /// times in two milliseconds: the log was useless (the history that explained it had scrolled
    /// past) and writing it made the loop slower to die. Repeats are now counted and reported once
    /// the message changes, so a loop reads AS a loop - one line saying how many - instead of as a
    /// wall of text. The count itself is the diagnostic.
    /// </remarks>
    static string _lastLogged = "";
    static int _repeats;
    static readonly object _logGate = new();

    internal static void Log(string msg)
    {
        try
        {
            string? write = null;
            lock (_logGate)
            {
                if (msg == _lastLogged) { _repeats++; if (_repeats > 1) return; }
                else
                {
                    if (_repeats > 1) write = $"  (last line repeated {_repeats} times)";
                    _lastLogged = msg;
                    _repeats = 1;
                }
            }
            var dir = AppContext.BaseDirectory;
            var path = Path.Combine(dir, "overlay.log");
            // ⚠ WHICH COPY: two game copies write this one file, and their lines were indistinguishable
            int pid = 0;
            try { pid = Mp.MpClient.Pid; } catch { }
            var stamp = DateTime.Now.ToString("HH:mm:ss.fff") + (pid > 0 ? $" p{pid}" : "");
            var text = (write is not null ? stamp + write + Environment.NewLine : "") + stamp + "  " + msg + Environment.NewLine;
            // ⚠ AND NO LOST LINES: the other copy holding the file made the append throw, and the line
            // was dropped without a trace (2026-11-24: one copy's samurai lines missing for 47 s)
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try { File.AppendAllText(path, text); return; }
                catch (IOException) { Thread.Sleep(1); }
            }
        }
        catch { }
    }

    /// <summary>
    /// Ask Windows for 1 ms timer resolution, so a frame-cap sleep lands near where it was aimed.
    /// </summary>
    /// <remarks>
    /// ⚠ WITHOUT THIS A SLEEP OVERSHOOTS BY UP TO ~15 ms. The default scheduler tick is far
    /// coarser than a frame, so a cap of 60 would land nearer 40. Asked for once, never released -
    /// the process is the game and it exits on its own.
    /// </remarks>
    static bool _timePeriod;

    public static void BeginTimePeriod()
    {
        if (_timePeriod) return;
        try
        {
            timeBeginPeriod(1);
            _timePeriod = true;
            // ⚠ WINDOWS 11 IGNORES THE WISH of a program whose window is covered or minimized: a second copy behind the
            // first. ProcessPowerThrottling {version 1, control: IGNORE_TIMER_RESOLUTION, state: off}: not for us.
            SetProcessInformation(GetCurrentProcess(), 4, [1, 4, 0], 12);
        }
        catch { }
    }

    [DllImport("kernel32.dll")]
    static extern bool SetProcessInformation(IntPtr process, int what, uint[] info, int size);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint ms);

    // ── the clipboard, so console output can leave the game ─────────────────────────────────
    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetClipboardData(uint fmt, IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr GetClipboardData(uint fmt);
    [DllImport("user32.dll", SetLastError = true)] static extern bool IsClipboardFormatAvailable(uint fmt);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr h);

    const uint CF_UNICODETEXT = 13;
    const uint GMEM_MOVEABLE = 0x0002;

    /// <summary>
    /// Put text on the Windows clipboard from inside the game.
    /// </summary>
    /// <remarks>
    /// ⚠ THE HANDLE IS NOT FREED WHEN THE CALL SUCCEEDS. The clipboard TAKES OWNERSHIP of memory
    /// handed to SetClipboardData; freeing it afterwards is a use-after-free that another process
    /// triggers when it pastes. It is only freed on the failure paths, where ownership never moved.
    /// <para>
    /// ⚠ OPENING THE CLIPBOARD CAN LOSE A RACE and that is normal — any other process holding it
    /// makes OpenClipboard fail. This runs on the render thread, so it must not block: it retries a
    /// few times and gives up rather than sleeping inside EndScene.
    /// </para>
    /// </remarks>
    public static bool SetClipboardText(string text)
    {
        if (text is null) return false;
        IntPtr h = IntPtr.Zero;
        try
        {
            bool opened = false;
            for (int attempt = 0; attempt < 6 && !opened; attempt++) opened = OpenClipboard(IntPtr.Zero);
            if (!opened) { Log("clipboard: another program is holding it"); return false; }

            var bytes = (UIntPtr)((text.Length + 1) * 2);
            h = GlobalAlloc(GMEM_MOVEABLE, bytes);
            if (h == IntPtr.Zero) { CloseClipboard(); return false; }
            var p = GlobalLock(h);
            if (p == IntPtr.Zero) { GlobalFree(h); CloseClipboard(); return false; }
            unsafe
            {
                var dst = (char*)p;
                for (int i = 0; i < text.Length; i++) dst[i] = text[i];
                dst[text.Length] = '\0';
            }
            GlobalUnlock(h);

            EmptyClipboard();
            bool ok = SetClipboardData(CF_UNICODETEXT, h) != IntPtr.Zero;
            CloseClipboard();
            if (!ok) GlobalFree(h);          // ownership never transferred
            return ok;
        }
        catch (Exception e)
        {
            if (h != IntPtr.Zero) try { GlobalFree(h); } catch { }
            Log("clipboard: " + e.Message);
            return false;
        }
    }

    /// <summary>
    /// Read Unicode text from the Windows clipboard, or null when there is none.
    /// </summary>
    /// <remarks>
    /// ⚠ THE HANDLE BELONGS TO THE CLIPBOARD: it is locked and read, never freed, and nothing may
    /// outlive <c>CloseClipboard</c> — which is why the characters are copied into a managed string
    /// while the lock is still held.
    /// <para>
    /// ⚠ THE SCAN FOR THE TERMINATOR IS CAPPED. A handle whose text is not NUL-terminated, or that
    /// another process replaces mid-read, would otherwise walk off the end of the block and fault
    /// inside the game's own frame, where no try/catch can help.
    /// </para>
    /// </remarks>
    public static unsafe string? GetClipboardText()
    {
        const int MaxChars = 4096;
        try
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return null;
            bool opened = false;
            for (int attempt = 0; attempt < 6 && !opened; attempt++) opened = OpenClipboard(IntPtr.Zero);
            if (!opened) { Log("clipboard: another program is holding it"); return null; }
            try
            {
                var h = GetClipboardData(CF_UNICODETEXT);
                if (h == IntPtr.Zero) return null;
                var p = GlobalLock(h);
                if (p == IntPtr.Zero) return null;
                try
                {
                    var src = (char*)p;
                    int n = 0;
                    while (n < MaxChars && src[n] != '\0') n++;
                    return new string(src, 0, n);
                }
                finally { GlobalUnlock(h); }
            }
            finally { CloseClipboard(); }
        }
        catch (Exception e) { Log("clipboard: " + e.Message); return null; }
    }

    /// <summary>Is this still a window? False once the game has begun tearing down.</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hwnd);
}
