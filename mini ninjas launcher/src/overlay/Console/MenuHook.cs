using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The game menu asking for a scene by name — which is how the Servers button reaches us.
/// </summary>
/// <remarks>
/// A menu entry can only do what the engine's XML offers, and none of it is "run our code". The
/// one usable door is <c>LoadScene</c>: the engine resolves the scene NAME here, so a button whose
/// scene is a name no scene has is a message addressed to us. We read it, act on it, and never
/// let the call through.
/// <para>
/// ⚠ IT HAS TO BE DROPPED, NOT WATCHED. Letting the call continue sends the engine looking for a
/// scene called MP_Servers; it finds none and bounces back to the menu, which is the loading
/// flash the Python build showed before it replaced the function instead of attaching to it.
/// </para>
/// <para>
/// Two call sites resolve a menu scene name (0x678c50 and 0x678d10) and either can carry the
/// click, so both are taken. <c>int fn(const char* name)</c>, cdecl — returning 0 is "no such
/// scene", which is exactly the answer we want the menu to get.
/// </para>
/// </remarks>
internal static unsafe class MenuHook
{
    /// <summary>When the frontend (main menu) scene was last asked for; 0 = never. See MpClient.TryGoToLevel.</summary>
    public static long FrontendAt;

    const uint FN_SCENE_BY_NAME_A = 0x678c50, FN_SCENE_BY_NAME_B = 0x678d10;
    const uint FN_CHANGE_LEVEL = 0x678ba0;

    /// <summary>The names the Servers PAGE carries. They are not scenes; they are messages.</summary>
    const string RefreshScene = MiniNinjas.Launcher.ServersPage.RefreshScene;
    const string SlotPrefix = MiniNinjas.Launcher.ServersPage.SlotPrefix;
    const string JoinPrefix = MiniNinjas.Launcher.ServersPage.JoinPrefix;
    const string LanRefreshScene = MiniNinjas.Launcher.ServersPage.LanRefreshScene;

    static IntPtr _origA, _origB, _origChange;

    /// <summary>
    /// Until when a level change is the engine acting on our signal, and must be dropped.
    /// </summary>
    /// <remarks>
    /// ⚠ RETURNING "NO SUCH SCENE" IS NOT ENOUGH. The resolver answers with a scene INDEX, and the
    /// caller goes on to change level with whatever it got — 0 being a real index, that reloaded
    /// the frontend, which is the "it did a reload screen back too the main menu" The author saw. So the
    /// change itself is swallowed, once, right after the button is pressed. The window is short
    /// and the console's own `load` clears it, so a real level change is never lost.
    /// </remarks>
    internal static long SwallowUntil;

    /// <summary>What the engine answers for a name it does not know. Asked once, never guessed.</summary>
    static int Unknown = -1;


    static readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

    public static void Install()
    {
        try
        {
            delegate* unmanaged[Cdecl]<IntPtr, int> a = &SceneA;
            delegate* unmanaged[Cdecl]<IntPtr, int> b = &SceneB;
            delegate* unmanaged[Cdecl]<void> ch = &ChangeLevel;
            _origA = Detour.Install(Mem.Va(FN_SCENE_BY_NAME_A), (IntPtr)a);
            _origB = Detour.Install(Mem.Va(FN_SCENE_BY_NAME_B), (IntPtr)b);
            _origChange = Detour.Install(Mem.Va(FN_CHANGE_LEVEL), (IntPtr)ch);
            Win32.Log($"menu: scene-by-name hooked (a={_origA != IntPtr.Zero}, b={_origB != IntPtr.Zero}, " +
                      $"change={_origChange != IntPtr.Zero})");

            // ⚠ WHAT DOES THE ENGINE ITSELF SAY FOR A NAME IT DOES NOT KNOW? Answering a menu
            // entry with 0 is a guess, and 0 is a REAL scene index — so a guess here is the
            // engine being told to load the wrong thing. Ask it once, with a name nothing can
            // have, and use its own answer for the entries we drop.
            if (_origA != IntPtr.Zero)
            {
                var probe = Marshal.StringToHGlobalAnsi("ZZ_not_a_scene_ZZ");
                try
                {
                    Unknown = ((delegate* unmanaged[Cdecl]<IntPtr, int>)_origA)(probe);
                    Win32.Log($"menu: the engine answers {Unknown} for a scene it does not know");
                }
                catch (Exception e) { Win32.Log("menu: probe failed: " + e.Message); }
                finally { Marshal.FreeHGlobal(probe); }
            }
        }
        catch (Exception e) { Win32.Log("menu: " + e.Message); }
    }

    /// <summary>
    /// The name behind the pointer the menu passed.
    /// </summary>
    /// <remarks>
    /// ⚠ IT IS SOMETIMES THE STRING AND SOMETIMES A POINTER TO IT, depending on the call site, so
    /// both are tried and whichever reads as plain text wins. Anything else is left alone.
    /// </remarks>
    static string? Name(IntPtr p)
    {
        for (int round = 0; round < 2; round++)
        {
            var at = p;
            if (round == 1)
            {
                if (!Mem.Readable(p, 4)) return null;
                at = *(IntPtr*)p;
            }
            if (at == IntPtr.Zero || !Mem.Readable(at, 1)) continue;
            try
            {
                var s = Marshal.PtrToStringAnsi(at);
                if (!string.IsNullOrEmpty(s) && s.Length < 128) return s;
            }
            catch { }
        }
        return null;
    }

    /// <summary>-> true when this name was ours and the engine must not see it.</summary>
    /// <summary>
    /// What the menu asked for, and what we want the engine to be told it is.
    /// </summary>
    /// <remarks>
    /// ⚠ ANSWERING WITH AN INDEX IS HOW A LOAD IS HANDED BACK TO THE ENGINE. Dropping the call
    /// and loading the level ourselves - writing the upcoming level and calling ChangeLevel from
    /// the frame tick - is what crashed on the way into a session's level. The engine's own menu
    /// does far more than that one call, so the level a row picks is loaded by answering the
    /// resolver with the index of the scene, exactly as it would for a shipped chapter.
    /// </remarks>
    enum Answer { NotOurs, Drop, Index }

    static Answer Ours(IntPtr namePtr, out int index)
    {
        index = 0;
        try
        {
            var n = Name(namePtr);
            if (n is null) return Answer.NotOurs;
            // ⚠ SAY WHAT THE MENU ASKED FOR, ONCE PER NAME. "the button does nothing" is otherwise
            // impossible to tell apart from "the click never reached us" — and this is the only
            // place that knows. One line per distinct name costs nothing.
            if (_seen.Add(n)) Win32.Log("menu: scene asked for — " + n);

            // ⚠ THE MENU ANNOUNCES ITSELF HERE. Loading the frontend re-parses the whole menu, so
            // the Servers rows move and have to be found again; any other scene means the menu is
            // gone and there is nothing to keep up to date. Watching for this is what replaced
            // polling memory on a timer.
            if (n.IndexOf("frontend", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                FrontendAt = Environment.TickCount64;
                ServersMenuPage.MenuLoading();
            }
            else if (n.EndsWith(".gms", StringComparison.OrdinalIgnoreCase))
            {
                ServersMenuPage.MenuGone();
                // a new level builds its own objects, and the previous level's pointers are freed
                Mp.MpBodies.LevelChanged(n);
                Mp.P2Body.LevelChanged();
                PotionInHand.Forget();
                FlaskItems.Forget();
            }

            // ⚠ A CUSTOM LEVEL'S NAME IS ANSWERED WHOEVER ASKED, including the idle demo. The
            // engine only knows the scenes in its own table, so being asked to resolve
            // "pooltest" sends it to whatever the free slot points at — a path with no file
            // behind it, which takes the game down with no message. The demo walks these entries
            // by itself, which is how the game died twenty seconds after reaching the menu with
            // nobody touching anything.
            //
            // A shipped chapter never reaches this: its file is C01_NinjaVillage_Main.gms, so
            // there is no Locations\C01\C01.zip to find and the name falls through to the engine,
            // which does know it.
            if (!n.Contains('\\') && !n.EndsWith(".gms", StringComparison.OrdinalIgnoreCase)
                && !n.StartsWith(SlotPrefix, StringComparison.OrdinalIgnoreCase)
                && !n.StartsWith(JoinPrefix, StringComparison.OrdinalIgnoreCase)
                && !n.Equals(RefreshScene, StringComparison.OrdinalIgnoreCase)
                && !n.Equals(LanRefreshScene, StringComparison.OrdinalIgnoreCase)
                && GameApi.ArmCustomLevel(n, out var lvlPath, out _))
            {
                _armed = lvlPath;                   // kept alive: the engine holds the pointer
                Win32.Log($"menu: '{n}' is a custom level — slot armed, the engine answers");

                // ⚠ ARM, THEN STAND ASIDE. This resolver hands back a POINTER, not an index — a
                // number of ours put in its place is a wild pointer for the caller to follow,
                // which is exactly what killed the game on a row press. With the slot armed the
                // engine resolves the name itself, as it does for any scene it knows.
                return Answer.NotOurs;
            }

            // from here on it is only OUR OWN entries: anything else is the engine's business
            bool mine = n.StartsWith(SlotPrefix, StringComparison.OrdinalIgnoreCase)
                        || n.StartsWith(JoinPrefix, StringComparison.OrdinalIgnoreCase)
                        || n.Equals(RefreshScene, StringComparison.OrdinalIgnoreCase)
                        || n.Equals(LanRefreshScene, StringComparison.OrdinalIgnoreCase);
            if (!mine) return Answer.NotOurs;

            // ⚠ THE IDLE DEMO PRESSES THESE TOO. Left alone at the menu, the game starts its
            // attract sequence and walks the scene entries itself — which is how a copy joined a
            // session with nobody touching anything. A real press has input behind it; the demo
            // starts because there has been none for twenty seconds.
            //
            // ⚠ AND IT GUARDS ONLY OUR ENTRIES. Applying it to every name meant answering "no
            // such scene" when the engine asked for its OWN frontend, which is not ours to
            // refuse — that line in the log ("SCENES\Frontend.gms ... ignored") was this bug.
            if (!JustUsed())
            {
                Win32.Log($"menu: '{n}' came from the idle demo, not from you — ignored");
                return Answer.Drop;
            }

            if (n.Equals(RefreshScene, StringComparison.OrdinalIgnoreCase))
            {
                Win32.Log("menu: Refresh pressed on the Servers page");
                SwallowUntil = Environment.TickCount64 + 1500;
                ServersMenuPage.RefreshNow(lan: false);
                return Answer.Drop;
            }

            // the LAN page: the same page for the other computers in the house; its rows are ordinary
            // MP_Join_ rows below, which Servers.ById finds among the LAN sessions too
            if (n.Equals(LanRefreshScene, StringComparison.OrdinalIgnoreCase))
            {
                Win32.Log("menu: Refresh pressed on the LAN page");
                SwallowUntil = Environment.TickCount64 + 1500;
                ServersMenuPage.RefreshNow(lan: true);
                return Answer.Drop;
            }

            // ⚠ THE NAME IS THE ANSWER, NOT A LOOKUP. A row is MP_Join_<session id>@<level>, so
            // which session was pressed is in the string the engine just handed us. The old row
            // name was a POSITION — MP_Slot_00 — and the press had to find the session by that
            // position in a list the keeper rescans every couple of seconds; when the list was
            // empty, a different length, or sorted differently, the press matched nothing and was
            // dropped, so pressing the row did nothing at all. This is how the Python version did
            // it, and why that one never mispicked.
            string sid, fromPage;
            if (n.StartsWith(JoinPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var tail = n[JoinPrefix.Length..];
                int at = tail.IndexOf('@');
                sid = at >= 0 ? tail[..at] : tail;
                fromPage = at >= 0 ? tail[(at + 1)..] : "";
            }
            else
            {
                // an older page, written before the rows carried their session: fall back to the
                // row number, which is all such a page has
                if (!int.TryParse(n[SlotPrefix.Length..].Trim(), out var slot))
                {
                    SwallowUntil = Environment.TickCount64 + 1500;
                    return Answer.Drop;
                }
                var old = ServersMenuPage.Rows;
                if (slot < 0 || slot >= old.Count)
                {
                    Win32.Log($"menu: row {slot + 1} is empty");
                    SwallowUntil = Environment.TickCount64 + 1500;
                    return Answer.Drop;
                }
                sid = old[slot].Id;
                fromPage = old[slot].Level;
            }

            SwallowUntil = Environment.TickCount64 + 1500;
            if (sid.Length == 0) { Win32.Log("menu: a row with no session on it was pressed"); return Answer.Drop; }

            // A HELD BUTTON RE-ACTIVATES THE ENTRY. The engine asks us to resolve the row again
            // every couple of hundred milliseconds while the key is down, and each of those was a
            // full leave-and-rejoin of the session plus another queued load -- eight of them in
            // three seconds in the log. One press is one join.
            if (sid == _lastPick && Environment.TickCount64 - _lastPickAt < 3000) return Answer.Drop;
            _lastPick = sid;
            _lastPickAt = Environment.TickCount64;

            // ⚠ THE SESSION DECIDES THE LEVEL. The page's level was right when the page was
            // written; a copy that has been sitting at the menu while the server moved on would
            // otherwise load a level the session has left.
            var e = Servers.ById(sid);
            var level = (e is not null && e.Answered && e.Level.Trim().Length > 0
                         ? e.Level : fromPage).Trim();

            if (e is null)
            {
                // ⚠ SAY SO ON THE ROW. A press that quietly does nothing is indistinguishable
                // from a dead button, which is how this read from the outside.
                Win32.Log($"menu: session {sid} is not listed any more");
                ServersMenuPage.SayOnRow(sid, "that server has gone - press Refresh");
                return Answer.Drop;
            }

            Win32.Log($"menu: joining {e.Name} at {e.Host}:{e.Port} (level '{level}'"
                      + (e.Answered && e.Level.Trim().Length > 0 && e.Level.Trim() != fromPage
                         ? " — from the session, the page said '" + fromPage + "')" : ")"));
            Servers.JoinOnly(e.Id);

            // ⚠ THE ENGINE NEVER HEARS ABOUT THIS "SCENE". A row's name is not a scene, so the
            // answer is "no such thing" and the level is loaded the way the console loads one:
            // upcoming level, then ChangeLevel, from the frame tick. Handing the caller a number
            // of our own invention to follow is what took the game down.
            if (level.Length == 0)
            {
                ServersMenuPage.SayOnRow(e.Id, "joined - the session is on no level yet");
                return Answer.Drop;
            }

            if (Commands.Levels.TryGetValue(level, out var shipped)) { GameApi.LoadLevel(shipped); return Answer.Drop; }
            if (GameApi.LoadCustomLevel(level, out var why)) return Answer.Drop;

            Win32.Log($"menu: cannot go to '{level}' — {why}");
            ServersMenuPage.SayOnRow(e.Id, why.Contains("not installed", StringComparison.OrdinalIgnoreCase)
                ? $"joined - you do not have {level}" : "joined - " + why);
            return Answer.Drop;
        }
        catch (Exception ex) { Win32.Log("menu: " + ex.Message); return Answer.NotOurs; }
    }

    static IntPtr _armed;
    static string _lastPick = "";
    static long _lastPickAt;

    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    /// <summary>Has the person touched the keyboard or mouse in the last few seconds?</summary>
    static bool JustUsed()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)sizeof(LASTINPUTINFO) };
            if (!GetLastInputInfo(ref info)) return true;      // cannot tell: assume they did
            return (uint)Environment.TickCount - info.dwTime < 5000;
        }
        catch { return true; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void ChangeLevel()
    {
        if (SwallowUntil > 0 && Environment.TickCount64 < SwallowUntil)
        {
            SwallowUntil = 0;
            Win32.Log("menu: dropped the level change the Servers button would have caused");
            return;
        }
        SwallowUntil = 0;
        ((delegate* unmanaged[Cdecl]<void>)_origChange)();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int SceneA(IntPtr name)
    {
        var a = Ours(name, out var index);
        if (a == Answer.Drop) return 0;
        if (a == Answer.Index) return index;
        return ((delegate* unmanaged[Cdecl]<IntPtr, int>)_origA)(name);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int SceneB(IntPtr name)
    {
        var a = Ours(name, out var index);
        if (a == Answer.Drop) return 0;
        if (a == Answer.Index) return index;
        return ((delegate* unmanaged[Cdecl]<IntPtr, int>)_origB)(name);
    }
}
