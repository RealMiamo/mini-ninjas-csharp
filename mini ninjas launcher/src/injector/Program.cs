using MiniNinjas.Launcher;

// mninject --spawn <overlay.dll> <options|-> <ninja.exe> [--resume-delay ms]
//
// Starts the game with the overlay in it. Prints one line per step so a failure says where it
// stopped.
//
// ⚠ NOTHING IS INJECTED ANY MORE (2026-12-07), and that is the point of this program's shape.
// It used to start ninja.exe suspended and put the overlay in with VirtualAllocEx +
// WriteProcessMemory + CreateRemoteThread(LoadLibraryW) -- textbook process injection, which
// Windows Defender's behaviour model reports as Behavior:Win32/DefenseEvasion.A!ml and answers by
// QUARANTINING ninja.exe, on players' machines after the public release. Now:
//   1. our dinput8.dll (tools/mn_dinput8.dll, built from src/proxy) is put beside ninja.exe. The
//      game imports DirectInput8Create from DINPUT8.dll, so Windows loads it from the game's own
//      folder -- the game loads it itself, like ReShade or an ASI loader;
//   2. ninja.exe is started NORMALLY, with MN_OVERLAY_DLL / MN_OVERLAY_ARGS in its environment;
//   3. the proxy, seeing those, loads the overlay on the game's main thread before the game's
//      code runs and waits for its early hooks (what the suspended start used to guarantee).
// This program never opens the game's process. Keep it that way: any OpenProcess-for-writing,
// remote allocation or remote thread here brings the quarantine back.

static class Program
{
    const string ProxyFile = "mn_dinput8.dll";

    static int Main(string[] args)
    {
        if (args.Length < 4 || !args[0].StartsWith("--spawn", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("usage: mninject --spawn <overlay.dll> <options|-> <ninja.exe> [--resume-delay ms]");
            return 2;
        }
        var dll = Path.GetFullPath(args[1]);
        var opts = args[2];
        var exe = Path.GetFullPath(args[3]);
        if (!File.Exists(dll)) { Console.WriteLine("inject: no such dll: " + dll); return 4; }
        if (!File.Exists(exe)) { Console.WriteLine("inject: no such game: " + exe); return 3; }
        var gameDir = Path.GetDirectoryName(exe)!;

        // the proxy has to be in the game's folder before the game starts
        var why = GameStart.PlaceProxy(Path.Combine(AppContext.BaseDirectory, ProxyFile), gameDir, m => Console.WriteLine("inject: " + m));
        if (why is not null) { Console.WriteLine("inject: " + why); return 6; }

        // ⚠ "--resume-delay" WAS HOW LONG THE GAME WAS HELD SUSPENDED (2000-2500 ms) while the
        // overlay went in. There is no hold now -- the proxy waits exactly as long as the hooks take
        // -- so only what is beyond 2500 ms is kept, as a wait BEFORE starting: the session window
        // staggers its copies with it (2500 + i*1500).
        int delay = 0;
        int wi = Array.IndexOf(args, "--resume-delay");
        if (wi >= 0 && args.Length > wi + 1) int.TryParse(args[wi + 1], out delay);
        if (delay > 2500) { Console.WriteLine($"inject: waiting {delay - 2500}ms before starting"); Thread.Sleep(delay - 2500); }

        try
        {
            using var p = GameStart.Start(exe, dll, opts);   // opts as the injector used to pass it, "-" included
            if (p is null) { Console.WriteLine("inject: could not start the game"); return 3; }
            Console.WriteLine($"inject: started, pid {p.Id} (the overlay loads through dinput8.dll)");
        }
        catch (Exception e) { Console.WriteLine("inject: could not start the game: " + e.Message); return 3; }
        return 0;
    }
}
