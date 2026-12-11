using MiniNinjas.Overlay.Hooking;

using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Reaching into the running game: the player, its health, and calls into engine functions.
/// </summary>
/// <remarks>
/// Addresses are the ones the JS console reverse-engineered, written as static 0x4xxxxx values and
/// rebased by <see cref="Mem.Va"/>.
/// <para>
/// ⚠ ENGINE CALLS MUST RUN ON THE RENDER THREAD. The JS console never calls into the game straight
/// from a command: it sets a pending flag and EndScene performs it. Calling a level change or a
/// checkpoint reload from the console's own thread is calling into engine state that is mid-frame
/// on another thread. Anything that calls the game goes through <see cref="Queue"/>.
/// </para>
/// <para>
/// ⚠ EVERY POINTER IS VALIDATED. In menus there is no player, and the globals hold stale values;
/// <see cref="Real"/> is the same range check the JS console uses before dereferencing anything.
/// </para>
/// </remarks>
internal static unsafe class GameApi
{
    const uint GAME_DATA = 0x86382c;        // -> game data; player at +0xa2c
    const uint VT_ZFFPLAYER = 0x79038c;     // the player's vtable, to prove we have the right object
    const int PLAYER_HP_PTR = 0x10d70;      // ZFFPlayer -> ZHitpoints
    const int HP_CUR = 4, HP_MAX = 8, HP_ISPLAYER = 0x20;
    const uint FN_CHANGE_LEVEL = 0x678ba0;
    const uint FN_RELOAD_CHECKPOINT = 0x6702a0;
    const uint UPCOMING_LEVEL = 0x9deb20;

    static readonly Queue<Action> _pending = new();
    static readonly object _gate = new();

    /// <summary>Run this on the render thread, at the top of the next frame.</summary>
    public static void Queue(Action a) { lock (_gate) _pending.Enqueue(a); }

    /// <summary>Called from the EndScene detour, before anything is drawn.</summary>
    public static void RunPending()
    {
        while (true)
        {
            Action? a;
            lock (_gate) { if (_pending.Count == 0) return; a = _pending.Dequeue(); }
            try { a(); } catch (Exception e) { Win32.Log("pending: " + e.Message); }
        }
    }

    /// <summary>A plausible heap pointer — the same guard the JS console uses.</summary>
    static bool Real(IntPtr p) => (nint)p > 0x1000000 && (nint)p < 0x7ff00000;

    /// <summary>The player object, or zero when there isn't one (menus).</summary>
    public static IntPtr Player()
    {
        try
        {
            var gd = *(IntPtr*)Mem.Va(GAME_DATA);
            if (!Real(gd) || !Mem.Readable(gd + 0xa2c, 4)) return IntPtr.Zero;
            var pl = *(IntPtr*)(gd + 0xa2c);
            if (!Real(pl) || !Mem.Readable(pl, 4)) return IntPtr.Zero;
            // ⚠ prove it IS a ZFFPlayer; in menus this slot holds something else
            if (*(uint*)pl != (uint)Mem.Va(VT_ZFFPLAYER)) return IntPtr.Zero;
            return pl;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// Is our ninja HIDDEN the game's way: in tall grass (ZFFPlayer +0x11138 m_bHiddenInGrass),
    /// camouflaged by Kuji magic (+0x11144 m_bCamouflaged) or hidden on a balance rope (+0x11145)?
    /// The game's own code tests exactly these three together (0x5c53e0, 0x5c8b10, slot 67 0x5de480).
    /// </summary>
    public static bool Hidden()
    {
        var pl = Player();
        if (pl == IntPtr.Zero || !Mem.Readable(pl + 0x11138, 0x10)) return false;
        try { return *(byte*)(pl + 0x11138) != 0 || *(byte*)(pl + 0x11144) != 0 || *(byte*)(pl + 0x11145) != 0; }
        catch { return false; }
    }

    /// <summary>The player's ZHitpoints, validated.</summary>
    public static IntPtr Health()
    {
        var pl = Player();
        if (pl == IntPtr.Zero || !Mem.Readable(pl + PLAYER_HP_PTR, 4)) return IntPtr.Zero;
        try
        {
            var hp = *(IntPtr*)(pl + PLAYER_HP_PTR);
            if (!Real(hp) || !Mem.Readable(hp, 0x24)) return IntPtr.Zero;
            if (*(byte*)(hp + HP_ISPLAYER) != 1) return IntPtr.Zero;      // must be the player's
            float max = *(float*)(hp + HP_MAX);
            if (!(max > 0 && max < 100000)) return IntPtr.Zero;
            return hp;
        }
        catch { return IntPtr.Zero; }
    }

    const int PLAYER_HOLDER = 0x1ac;        // -> the transform holder
    const int HOLDER_POS = 0x2a8;           // three floats: where the player IS

    /// <summary>
    /// The player's world position, or false when there is no player (menus, loading).
    /// </summary>
    /// <remarks>
    /// ⚠ THIS CHAIN AND NO OTHER. It is the one `spawn point` writes and reads, and the only one
    /// measured to be authoritative: <c>player+0x458</c> is the recomputed OUTPUT (writing it does
    /// nothing and reading it drifts), and the ZBaseGeom's own <c>m_vPos</c> stays [0,0,0] for a
    /// skinned actor — which is why a naive read looks like the player never moves.
    /// </remarks>
    public static bool WorldPos(out float x, out float y, out float z)
    {
        x = y = z = 0;
        var pl = Player();
        if (pl == IntPtr.Zero || !Mem.Readable(pl + PLAYER_HOLDER, 4)) return false;
        try
        {
            var holder = *(IntPtr*)(pl + PLAYER_HOLDER);
            if (!Real(holder) || !Mem.Readable(holder + HOLDER_POS, 12)) return false;
            var p = (float*)(holder + HOLDER_POS);
            if (!float.IsFinite(p[0]) || !float.IsFinite(p[1]) || !float.IsFinite(p[2])) return false;
            x = p[0]; y = p[1]; z = p[2];
            return true;
        }
        catch { return false; }
    }

    public static bool ReadHealth(out float cur, out float max)
    {
        cur = max = 0;
        var hp = Health();
        if (hp == IntPtr.Zero) return false;
        cur = *(float*)(hp + HP_CUR);
        max = *(float*)(hp + HP_MAX);
        return true;
    }

    public static bool SetHealth(float value)
    {
        var hp = Health();
        if (hp == IntPtr.Zero) return false;
        *(float*)(hp + HP_CUR) = value;
        return true;
    }

    public static bool SetMaxHealth(float value)
    {
        var hp = Health();
        if (hp == IntPtr.Zero) return false;
        *(float*)(hp + HP_MAX) = value;
        return true;
    }

    /// <summary>Reload the last checkpoint. Queued, because it is an engine call.</summary>
    public static void ReloadCheckpoint() =>
        Queue(() => ((delegate* unmanaged[Cdecl]<void>)Mem.Va(FN_RELOAD_CHECKPOINT))());

    /// <summary>Load a level by its scene index. Queued, and the index is written first.</summary>
    /// <summary>The last level loaded through the console, for `restart` to fall back on.</summary>
    public static int LastLoaded { get; private set; } = -1;

    /// <summary>
    /// The level the game is in, or -1.
    /// </summary>
    /// <remarks>
    /// ⚠ UPCOMING_LEVEL IS NOT RELIABLY THE CURRENT LEVEL, which is why `restart` did nothing:
    /// the field holds a level while a change is PENDING, and during play it can read anything -
    /// out of range, so the check rejected it and restart gave up. The JS console has the same
    /// problem and the same answer: fall back to the level we ourselves last loaded.
    /// <para>
    /// That still leaves restart unable to act before any `load` in a session where the field is
    /// junk, which is the honest limit of knowing the level from outside.
    /// </para>
    /// </remarks>
    public static int CurrentLevel()
    {
        try
        {
            var a = Mem.Va(UPCOMING_LEVEL);
            if (Mem.Readable(a, 4))
            {
                int v = *(int*)a;
                if (v is >= 1 and <= 25) return v;
            }
        }
        catch { }
        return LastLoaded;
    }

    /// <summary>
    /// Load a level that is not one of the shipped chapters, by its own name.
    /// </summary>
    /// <remarks>
    /// The scene table at 0x8332c4 is 23 pointers to path strings, and slot 22 — C02_Demo,
    /// referenced by the exe and never shipped — is free. Pointing it at a path of our own makes
    /// that one slot serve every custom level there will ever be; the load index for slot 22 is
    /// 24 (a slot's index is slot + 2).
    /// <para>
    /// ⚠ THE FILE MUST BE THERE FIRST. A scene slot pointed at a path with no file behind it takes
    /// the game down with no message at all, so the level's zip is checked before anything is
    /// written. The folder is the first three alphanumerics of the name, uppercased, because a
    /// minted level has "Locations/XXX/" written through its binary blobs and the length has to
    /// match.
    /// </para>
    /// <para>
    /// ⚠ THE STRING IS NEVER FREED. The engine keeps the pointer we hand it and reads it when the
    /// level loads, so the allocation outlives this call on purpose.
    /// </para>
    /// </remarks>
    /// <summary>The load index the free scene slot answers to (slot 22, and a slot is index + 2).</summary>
    public const int CustomIndex = 24;

    /// <summary>
    /// Point the free scene slot at a custom level, without loading anything.
    /// </summary>
    /// <remarks>
    /// Armed this way, the engine's own menu can load the level by asking for index
    /// <see cref="CustomIndex"/> — which is what the old console did and what this build was
    /// missing. The returned pointer must be kept alive by the caller: the engine reads the
    /// string when the level loads, long after this returns.
    /// </remarks>
    public static bool ArmCustomLevel(string name, out IntPtr path, out string why)
    {
        path = IntPtr.Zero;
        if (!ResolveCustom(name, out var full, out why)) return false;
        try
        {
            var str = Marshal.StringToHGlobalAnsi(full);
            var slot = Mem.Va(SCENE_TABLE) + 22 * 4;
            Mem.Patch(slot, 4, () => *(IntPtr*)slot = str);
            path = str;
            Win32.Log("load: custom slot -> " + full);
            return true;
        }
        catch (Exception e) { why = "the custom slot could not be set: " + e.Message; return false; }
    }

    public static bool LoadCustomLevel(string name, out string why)
    {
        if (!ArmCustomLevel(name, out _, out why)) return false;
        LoadLevel(CustomIndex);
        return true;
    }

    /// <summary>Where a custom level's scene file is, as the engine would name it.</summary>
    /// <remarks>
    /// ⚠ THE FILE MUST BE THERE. A scene slot pointed at a path with no file behind it takes the
    /// game down with no message at all.
    /// <para>
    /// ⚠ AND THE FOLDER IS NOT ALWAYS THE FIRST THREE LETTERS: a level that came with a mod keeps
    /// the code the mod gave it ("custom claude level" lives in S12), and one staged by Mod
    /// Studio is in no mod at all. So the launcher's manifest is read first, then the folders are
    /// searched for the file itself, and only then is the naming rule used.
    /// </para>
    /// </remarks>
    static bool ResolveCustom(string name, out string full, out string why)
    {
        full = "";
        why = "";
        var raw = (name ?? "").Trim();
        var letters = new string([.. raw.Where(char.IsLetterOrDigit)]);
        if (letters.Length < 3) { why = $"'{raw}' is not a level name"; return false; }

        var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? Environment.CurrentDirectory;
        var code = CodeFor(raw, dir) ?? FolderHolding(raw, dir) ?? letters[..3].ToUpperInvariant();

        var zip = Path.Combine(dir, "Scenes", "Locations", code, raw + ".zip");
        if (!File.Exists(zip))
        {
            why = $"'{raw}' is not installed in this copy of the game";
            Win32.Log("load: no such level file: " + zip);
            return false;
        }
        full = $"Locations\\{code}\\{raw}.gms";
        return true;
    }

    const uint SCENE_TABLE = 0x8332c4;

    /// <summary>The Locations folder that actually holds this level's file, if any.</summary>
    static string? FolderHolding(string level, string gameDir)
    {
        try
        {
            var root = Path.Combine(gameDir, "Scenes", "Locations");
            if (!Directory.Exists(root)) return null;
            foreach (var d in Directory.GetDirectories(root))
                if (File.Exists(Path.Combine(d, level + ".zip")))
                    return Path.GetFileName(d);
        }
        catch { }
        return null;
    }

    /// <summary>The folder a level lives in, from the manifest the launcher writes.</summary>
    /// <remarks>
    /// <c>custom_levels_menu.json</c> is a list of {level, code, mod} written when the mods are
    /// installed — the same file the Custom levels menu is built from. Hand-parsed because the
    /// overlay has no JSON reader and this is two fields.
    /// </remarks>
    static string? CodeFor(string level, string gameDir)
    {
        try
        {
            var path = Path.Combine(gameDir, "custom_levels_menu.json");
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            var needle = "\"level\": \"" + level + "\"";
            var at = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                needle = "\"level\":\"" + level + "\"";
                at = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
                if (at < 0) return null;
            }
            var c = text.IndexOf("\"code\"", at, StringComparison.OrdinalIgnoreCase);
            if (c < 0) return null;
            var q1 = text.IndexOf('"', text.IndexOf(':', c) + 1);
            if (q1 < 0) return null;
            var q2 = text.IndexOf('"', q1 + 1);
            if (q2 < 0) return null;
            var code = text[(q1 + 1)..q2].Trim();
            return code.Length > 0 ? code : null;
        }
        catch { return null; }
    }

    public static void LoadLevel(int index)
    {
        LastLoaded = index;        // so `restart` knows where we are
        Queue(() =>
        {
            // ⚠ THIS ONE IS WANTED. MenuHook swallows the level change that follows the Servers
            // button; disarming it here means a load we asked for ourselves is never the one
            // dropped, however close together the two happen to be.
            MenuHook.SwallowUntil = 0;
            *(int*)Mem.Va(UPCOMING_LEVEL) = index;
            ((delegate* unmanaged[Cdecl]<void>)Mem.Va(FN_CHANGE_LEVEL))();
        });
    }
}
