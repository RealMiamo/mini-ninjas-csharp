using System.Diagnostics;
using System.Runtime.InteropServices;

// mninject <pid|ninja.exe> <overlay.dll> [soundfile]
//
// Loads the overlay into the game and calls its OverlayStart export. Prints one line per step so a
// failure says where it stopped — there is nowhere else to look once the dll is inside the game.

static class Program
{
    const uint PROCESS_CREATE_THREAD = 0x0002, PROCESS_QUERY_INFORMATION = 0x0400,
               PROCESS_VM_OPERATION = 0x0008, PROCESS_VM_WRITE = 0x0020, PROCESS_VM_READ = 0x0010;
    const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000;
    const uint PAGE_READWRITE = 0x04;
    const uint INFINITE = 0xFFFFFFFF;

    static int Main(string[] args)
    {
        if (args.Length < 2) { Console.WriteLine("usage: mninject <pid|name> <overlay.dll> [sound]"); return 2; }

        // ⚠ SPAWN SUSPENDED FOR THE D3D HOOK. The overlay patches ninja.exe's Direct3DCreate9
        // IMPORT, which only works if it is in place before the game calls it. Created suspended,
        // the loader has already filled the import table and not one game instruction has run, so
        // there is no race at all. Injecting into an already-running game is too late: the device
        // exists and its creation can never be caught.
        IntPtr suspendedThread = IntPtr.Zero;
        int pid;
        if (args[0].StartsWith("--spawn", StringComparison.OrdinalIgnoreCase))
        {
            var exe = args.Length > 3 ? args[3] : null;
            if (exe is null) { Console.WriteLine("usage: mninject --spawn <dll> <sound|-> <game.exe>"); return 2; }
            if (!Spawn(exe, out pid, out suspendedThread)) { Console.WriteLine("inject: could not start the game"); return 3; }
            Console.WriteLine($"inject: started suspended, pid {pid}");
        }
        else
        {
            pid = int.TryParse(args[0], out var p) ? p : FindPid(args[0]);
            if (pid <= 0) { Console.WriteLine("inject: game not running"); return 3; }
        }
        var dll = Path.GetFullPath(args[1]);
        if (!File.Exists(dll)) { Console.WriteLine("inject: no such dll: " + dll); return 4; }
        var call = "OverlayStart";
        var rest = args.Skip(2).ToArray();
        int ci = Array.IndexOf(rest, "--call");
        if (ci >= 0 && rest.Length > ci + 1) call = rest[ci + 1];
        var sound = rest.Length > 0 && rest[0] != "--call" ? rest[0] : null;

        var h = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION
                            | PROCESS_VM_WRITE | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero) { Console.WriteLine($"inject: OpenProcess failed ({Marshal.GetLastWin32Error()})"); return 5; }
        Console.WriteLine($"inject: pid {pid} opened");

        // already in? calling OverlayStart twice is harmless, but say so
        var hMod = RemoteModule(pid, Path.GetFileName(dll));
        if (hMod == IntPtr.Zero)
        {
            hMod = LoadRemote(h, dll);
            if (hMod == IntPtr.Zero) { Console.WriteLine("inject: LoadLibraryW in the game failed"); return 6; }
            Console.WriteLine($"inject: loaded at 0x{hMod:x}");
        }
        else Console.WriteLine($"inject: already loaded at 0x{hMod:x}");

        // OverlayStart's address in the game = its module base + the same RVA it has here
        var local = LoadLibraryExW(dll, IntPtr.Zero, 0x00000001 /* DONT_RESOLVE_DLL_REFERENCES */);
        if (local == IntPtr.Zero) { Console.WriteLine("inject: cannot map the dll locally to find the export"); return 7; }
        var localStart = GetProcAddress(local, call);
        if (localStart == IntPtr.Zero) { Console.WriteLine("inject: no export named " + call); return 8; }
        var rva = (nint)localStart - (nint)local;
        var remoteStart = (IntPtr)((nint)hMod + rva);
        Console.WriteLine($"inject: {call} rva=0x{rva:x} -> 0x{remoteStart:x}");

        IntPtr arg = IntPtr.Zero;
        if (!string.IsNullOrEmpty(sound)) arg = WriteString(h, sound);

        var t = CreateRemoteThread(h, IntPtr.Zero, 0, remoteStart, arg, 0, out _);
        if (t == IntPtr.Zero) { Console.WriteLine("inject: could not start " + call); return 9; }
        WaitForSingleObject(t, 10000);
        GetExitCodeThread(t, out var rc);
        CloseHandle(t);
        Console.WriteLine($"inject: {call} returned {rc}");
        if (suspendedThread != IntPtr.Zero)
        {
            // ⚠ HOLD THE GAME A MOMENT. The Frida console worker attaches by polling for the
            // process, and its own hooks (the DirectInput fix above all) must be in before the
            // game runs. Staying suspended gives it that window; without it the two race and the
            // console attaches to a game that has already done its slow input enumeration.
            int wait = 0;
            int wi = Array.IndexOf(args, "--resume-delay");
            if (wi >= 0 && args.Length > wi + 1) int.TryParse(args[wi + 1], out wait);
            if (wait > 0) { Console.WriteLine($"inject: holding suspended {wait}ms for the console"); Thread.Sleep(wait); }
            ResumeThread(suspendedThread);
            CloseHandle(suspendedThread);
            Console.WriteLine("inject: game resumed");
        }
        CloseHandle(h);
        return 0;
    }

    /// <summary>CreateProcess with CREATE_SUSPENDED, returning the pid and its main thread.</summary>
    static bool Spawn(string exe, out int pid, out IntPtr thread)
    {
        pid = 0; thread = IntPtr.Zero;
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        var dir = Path.GetDirectoryName(Path.GetFullPath(exe))!;
        if (!CreateProcessW(exe, null, IntPtr.Zero, IntPtr.Zero, false,
                            0x00000004 /* CREATE_SUSPENDED */, IntPtr.Zero, dir, ref si, out var pi))
            return false;
        pid = pi.dwProcessId;
        thread = pi.hThread;
        CloseHandle(pi.hProcess);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFO
    {
        public int cb; public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? app, string? cmd, IntPtr pa, IntPtr ta, bool inherit,
        uint flags, IntPtr env, string? cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint ResumeThread(IntPtr thread);

    static int FindPid(string name)
    {
        name = Path.GetFileNameWithoutExtension(name);
        foreach (var pr in Process.GetProcessesByName(name)) return pr.Id;
        return -1;
    }

    /// <summary>Is the dll already in the target? Avoids loading it twice.</summary>
    static IntPtr RemoteModule(int pid, string fileName)
    {
        try
        {
            foreach (ProcessModule m in Process.GetProcessById(pid).Modules)
                if (string.Equals(m.ModuleName, fileName, StringComparison.OrdinalIgnoreCase))
                    return m.BaseAddress;
        }
        catch { }
        return IntPtr.Zero;
    }

    static IntPtr WriteString(IntPtr h, string s)
    {
        var bytes = System.Text.Encoding.Unicode.GetBytes(s + "\0");
        var mem = VirtualAllocEx(h, IntPtr.Zero, (UIntPtr)bytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (mem == IntPtr.Zero) return IntPtr.Zero;
        WriteProcessMemory(h, mem, bytes, bytes.Length, out _);
        return mem;
    }

    static IntPtr LoadRemote(IntPtr h, string dll)
    {
        var mem = WriteString(h, dll);
        if (mem == IntPtr.Zero) return IntPtr.Zero;
        // ⚠ OUR kernel32 IS the target's, because this program is x86 too. That is the whole
        // reason this is a separate 32-bit exe instead of code inside the 64-bit launcher.
        var k32 = GetModuleHandleW("kernel32.dll");
        var load = GetProcAddress(k32, "LoadLibraryW");
        if (load == IntPtr.Zero) return IntPtr.Zero;
        var t = CreateRemoteThread(h, IntPtr.Zero, 0, load, mem, 0, out _);
        if (t == IntPtr.Zero) return IntPtr.Zero;
        WaitForSingleObject(t, 20000);
        GetExitCodeThread(t, out var rc);
        CloseHandle(t);
        VirtualFreeEx(h, mem, UIntPtr.Zero, MEM_RELEASE);
        return (IntPtr)rc;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint a, bool inh, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr VirtualAllocEx(IntPtr h, IntPtr addr, UIntPtr size, uint type, uint prot);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool VirtualFreeEx(IntPtr h, IntPtr addr, UIntPtr size, uint type);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, int n, out IntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateRemoteThread(IntPtr h, IntPtr sa, uint stack, IntPtr start, IntPtr param, uint flags, out uint tid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeThread(IntPtr h, out uint code);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr GetModuleHandleW(string n);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryExW(string n, IntPtr f, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)] static extern IntPtr GetProcAddress(IntPtr m, [MarshalAs(UnmanagedType.LPStr)] string n);
}
