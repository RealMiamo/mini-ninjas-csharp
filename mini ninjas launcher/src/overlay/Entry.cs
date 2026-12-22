using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay;

/// <summary>
/// What the dinput8 proxy (src/proxy) calls once it has loaded this dll into ninja.exe.
/// </summary>
public static unsafe class Entry
{
    static int _started;

    /// <summary>
    /// Arm the overlay. Safe to call more than once; only the first call does anything.
    /// </summary>
    /// <param name="soundPathW">
    /// UTF-16 path to the unlock sound, or null for silence. The literal <c>-nopopup</c> means the
    /// person has turned achievement popups off: no sound AND no watcher, while everything else
    /// the overlay does — the console, the camera hooks, the fast-input fix — still goes in.
    /// <para>
    /// ⚠ IT IS A SENTINEL IN THIS ARGUMENT ON PURPOSE. Not injecting at all was the old way of
    /// honouring that setting, and it silently removed the console and the input fix too (a ~40s
    /// launch in a release, where there is no Python worker to fall back to). Carrying the flag in
    /// the one string the injector already forwards avoids changing the exported signature and the
    /// injector's argument order, which the suspended-spawn sequence depends on.
    /// </para>
    /// </param>
    [UnmanagedCallersOnly(EntryPoint = "OverlayStart",
                          CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    public static int OverlayStart(char* soundPathW)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return 1;
        try
        {
            Win32.Log($"--- overlay starting in pid {Win32.GetCurrentProcessId()} ---");
            // ⚠ EVERYTHING THIS COPY WAS TOLD TO BE ARRIVES IN THIS ONE STRING. See Options for
            // why, and for the two older spellings that still have to work.
            Options.Parse(soundPathW != null ? Marshal.PtrToStringUni((IntPtr)soundPathW) : null);
            bool popups = Options.Popups;
            Win32.Log("options: " + Options.Describe());
            if (Options.Sound is not null) Sound.Configure(Options.Sound);

            // ⚠ BEFORE ANYTHING IS CHANGED IN THE GAME: every hook below goes to a fixed address, and in another build of
            // ninja.exe that is the middle of something else (GameExe). Such a game is left alone and runs plain.
            var exe = MiniNinjas.Launcher.GameExe.Look((va, n) =>
            {
                var at = Hooking.Mem.Va(va);
                if (!Hooking.Mem.Readable(at, n)) return null;
                var b = new byte[n];
                Marshal.Copy(at, b, 0, n);
                return b;
            });
            Win32.Log("ninja.exe: " + exe.What);
            if (!exe.Ours)
            {
                Win32.Log("NOTHING IS PUT IN: the game runs without the console");
                _ready.Set();
                return 0;
            }

            // ⚠ THE NAMED-OBJECT RENAME HAS TO BE IN BEFORE THE GAME TAKES ITS LOCK, which it
            // does within the first instructions of its own startup. We are called by the dinput8
            // proxy on the game's main thread before any of the game's code has run, so this is
            // the one piece that must NOT be moved onto the hook thread below.
            if (Options.SecondInstance) SecondInstance.Install();

            // ⚠ THE HOOKS GO IN ON THEIR OWN THREAD (as when this was injected from a remote thread
            // inside the loader lock). The proxy then waits for them in OverlayWaitReady.
            new Thread(() =>
            {
                try
                {
                    Win32.Log("thread: running");
                    // the game creates its DirectInput devices early, so the hook has to be in
                    // before then or there is nothing to patch (seen as "dinput devices=0")
                    Console.InputBlock.Install();
                    // ⚠ CAMERA HOOKS GO IN ONCE THE GAME IS RUNNING, not at load. They detour
                    // engine functions, so ninja.exe has to be mapped and past its own init first.
                    Console.Camera.Install();
                    Console.CherryBombDamage.Install();
                    Console.CaltropsDamage.Install();
                    // a crash in the SHIPPED game, not ours: see CaptainFix for the whole chain
                    Console.CaptainFix.Install();
                    // the same shape of bug a few bytes away: a captain in a level with no squad
                    Console.SquadBackPointer.Install();
                    // the ~2 s stutter, when the launcher's Fixes tab has it on
                    Console.HidFix.Install();
                    // the game menu's Servers button talks to us through a scene name, and the
                    // page's rows are kept up to date in place while the menu is up
                    // every slow-down and time stop in the game goes through one setter
                    Console.TimeScale.Install();
                    // Vanilla Enhanced: a potion is drunk from its own model, not the Healing Potion's
                    Console.PotionInHand.Install();
                    // the built-in item mods (the flasks, Shadow Step): they can be used
                    Console.FlaskItems.Install();
                    // with them the item scroll has more than its 24 cells: pages
                    Console.InventoryPages.Install();
                    Console.MenuHook.Install();
                    Console.ServersMenuPage.Start();
                    // the second player: a ZLNKOBJ body we build, placed and animated from the
                    // remote player's snapshots. The watches must be in before a level loads --
                    // the draw assigner only runs then.
                    Mp.P2Body.Install();
                    // the superseded borrowed-actor path; its Install() returns immediately
                    Mp.MpBodies.Install();
                    // ⚠ READ THE SAVE FILE AFTER THE HOOKS, BEFORE RESTORING. Restoring fov sets
                    // a field the probe hook re-asserts; with no hook in place it would be dropped
                    // on the first frame the engine rewrote the register.
                    Console.UserSave.Load();
                    Console.Camera.LoadSaved();
                    Console.Binds.LoadSaved();
                    Console.ShurikenSpeed.LoadSaved();
                    Console.Slowdown.LoadSaved();
                    // the launcher's Vanilla++: its settings, run once the console runs (on the first frames)
                    if (Options.StartCommands is { Length: > 0 } startCmds) Console.DevConsole.Queue(startCmds, "Vanilla++, from the launcher");
                    Win32.Log("snowballs: " + (Options.SnowballsOn ? "on" : "off (the launcher's Snowballs mod is off)"));
                    // asked for by the launcher or the server, as opposed to by the person: a
                    // copy in a session must not stop when another window is clicked.
                    if (Options.BackgroundPlay)
                        Win32.Log(Console.BackgroundPlay.Enable(out var bgWhy)
                            ? "background play: on"
                            : "background play: " + bgWhy);
                    // ⚠ JOINED FROM THE START WHEN THE LAUNCHER SAID SO, because a copy opened by
                    // the server window has nobody to type `join` into it. A copy sitting in the
                    // menu keeps its slot (see MpClient.SendPos) so this is safe long before a
                    // level is loaded.
                    if (Options.Session.Length > 0)
                        Mp.MpClient.Start(Options.Session, Options.PlayerName, Win32.Log);
                    Console.Commands.Announce();
                    bool hooked = D3D9Hook.Install();
                    _ready.Set();   // the game may go on now: its Direct3DCreate9 import is ours
                    if (!hooked) { Win32.Log("overlay: hook failed, nothing will draw"); return; }
                    // mods with code of their own (docs/code_mods.md): their DLLs, and the connection
                    // their programs talk to the game through
                    Console.ModApi.Start();
                    if (popups) AchievementWatch.Run();
                }
                catch (Exception e) { Win32.Log("overlay thread died: " + e); }
                finally { _ready.Set(); }
            })
            { IsBackground = true, Name = "mn-overlay" }.Start();
            return 0;
        }
        catch (Exception e) { Win32.Log("OverlayStart failed: " + e); _ready.Set(); return -1; }
    }

    static readonly ManualResetEventSlim _ready = new(false);

    /// <summary>
    /// Block until the early hooks are in (the D3D9 import above all), or <paramref name="ms"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ CALLED BY THE dinput8 PROXY ON THE GAME'S MAIN THREAD, before the game's own code runs
    /// (src/proxy/dinput8_proxy.c). That is what replaced starting the game suspended and resuming
    /// it 2.5 s later: the game now waits exactly as long as the hooks take, no more. Returns 1 when
    /// ready, 0 on a timeout -- the game goes on either way.
    /// </remarks>
    [UnmanagedCallersOnly(EntryPoint = "OverlayWaitReady",
                          CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    public static int OverlayWaitReady(uint ms)
    {
        try
        {
            bool ok = _ready.Wait((int)Math.Min(ms, int.MaxValue));
            Win32.Log(ok ? "ready: the game goes on" : $"ready: NOT after {ms} ms -- the game goes on anyway");
            return ok ? 1 : 0;
        }
        catch { return 0; }
    }

    /// <summary>Show a popup now, so the injection can be proven without earning anything.</summary>
    [UnmanagedCallersOnly(EntryPoint = "OverlayTest",
                          CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    public static int OverlayTest()
    {
        try { Renderer.Show("eBEARWITHME", "Bear With Me", "Defeat 10 enemies as the bear"); return 0; }
        catch { return -1; }
    }
}
