using MiniNinjas.Overlay.Console;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// A samurai's own senses: shut, opened, and woken onto our player the way the game does it.
/// </summary>
/// <remarks>
/// ⚠ THE EYES KEEP THEIR OWN COPY OF THE SIGHT RANGE. The script holds it (+0x98 idle, +0xa0 in
/// combat) but the perception manager's sensor has its own (entry +0xc), and the game writes that only
/// in ZSoldier::SetIdleVision 0x6dfd50 / SetCombatVision 0x6dfdb0 -- when a goal starts, and when the
/// actor wakes up (0x5a5540). Writing the script's numbers alone did two wrong things:
///   - given its senses BACK, a samurai stayed blind until some goal happened to start again: the
///     "chasing" samurai that stood about, searched, or walked home instead of attacking;
///   - with its senses OFF, a samurai whose sensor was already set went on seeing: it drew its sword
///     and circled our player without being allowed to strike, in a place round the player that a
///     samurai which WAS after us could then not have.
/// So the two vision functions are called after every change of the numbers, as 0x5a5540 does.
/// <para>
/// The wake is ObjectVisible (script command 0x12, data = pointer to the object), exactly what the
/// perception manager sends when its ray reaches a player: the target goes on the list marked visible,
/// the idle goal picks it and starts its surprise, then combat. Command 0x23 (data = pointer to the
/// object's handle) goes straight into combat. That a soldier pushed into combat WITHOUT a target it
/// can see leaves it again at once and walks home, and the list + visible + combat order that does
/// work, are greyshim's findings (note of 10 December 2026).
/// </para>
/// </remarks>
internal static unsafe class SamuraiSenses
{
    const uint FN_IDLE_VISION = 0x6dfd50, FN_COMBAT_VISION = 0x6dfdb0, FN_HANDLE_OF = 0x4f8f40, FN_REF = 0x4f8f60;
    const uint PERCEPTION = 0x9c4a54, COMBAT_CFG = 0x9e8f0c;
    const int SC_SIGHT_IDLE = 0x98, SC_SIGHT_COMBAT = 0xa0, SC_STATE = 0xcc, SC_IMPL = 0x128;
    const int IMPL_LIST = 0x35c, IMPL_CURRENT = 0x484;
    const int CFG_SIGHT_IDLE = 0x164, CFG_SIGHT_COMBAT = 0x154;
    // the perception manager: a row per sensor
    const int PM_SENSORS = 0x88, PM_FIRST = 0x40c8, PM_ROW = 0x14c, ROW_RANGE = 0xc, ROW_SEEN = 0x3c, OBJ_INDEX = 0x80;
    const int CMD_VISIBLE = 0x12, CMD_NOT_VISIBLE = 0x13, CMD_TO_COMBAT = 0x23, CMD_CLEAR_TARGETS = 0x4f;
    const int SLOT_ON_COMMAND = 1;

    static bool Plausible(uint p) => p > 0x10000 && p < 0x7ff00000;
    static uint U(IntPtr a) => Mem.Readable(a, 4) ? *(uint*)a : 0;

    /// <summary>The script's sight numbers, into the eyes (idle or combat, whichever it is in).</summary>
    public static void Eyes(IntPtr sc)
    {
        if (!Mem.Readable(sc + SC_STATE, 4) || !Plausible(U(Mem.Va(PERCEPTION))) || !Plausible(U(Mem.Va(COMBAT_CFG)))) return;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, void>)Mem.Va(State(sc) != 0 ? FN_COMBAT_VISION : FN_IDLE_VISION))(sc); }
        catch { }
    }

    /// <summary>
    /// A samurai that is to fight must be able to see: a sight range saved as nothing (it was read
    /// before the script had its numbers) becomes the game's own default.
    /// </summary>
    public static void MakeSighted(IntPtr sc)
    {
        uint cfg = U(Mem.Va(COMBAT_CFG));
        if (!Plausible(cfg) || !Mem.Readable(sc + SC_SIGHT_IDLE, 12) || !Mem.Readable((IntPtr)cfg + CFG_SIGHT_COMBAT, 0x14)) return;
        Fix(SC_SIGHT_IDLE, CFG_SIGHT_IDLE); Fix(SC_SIGHT_COMBAT, CFG_SIGHT_COMBAT);
        void Fix(int at, int from)
        {
            float have = *(float*)(sc + at), def = *(float*)((IntPtr)cfg + from);
            if ((!float.IsFinite(have) || have < 100f) && float.IsFinite(def) && def is >= 100f and <= 20000f) *(float*)(sc + at) = def;
        }
    }

    /// <summary>m_eBaseState: 0 idle; anything else = surprised, fighting, searching.</summary>
    public static int State(IntPtr sc) => (int)U(sc + SC_STATE);

    static IntPtr Row(IntPtr actor)
    {
        uint pm = U(Mem.Va(PERCEPTION));
        if (!Plausible(pm)) return IntPtr.Zero;
        uint n = Math.Min(U((IntPtr)pm + PM_SENSORS), 200);
        for (int i = 0; i < n; i++)
        {
            var row = (IntPtr)pm + PM_FIRST + i * PM_ROW;
            if (!Mem.Readable(row, PM_ROW)) return IntPtr.Zero;
            if (*(uint*)row == (uint)(nint)actor) return row;
        }
        return IntPtr.Zero;
    }

    /// <summary>How far its eyes reach now; -1 = it has no sensor (asleep far away, dead).</summary>
    public static float Range(IntPtr actor) { var r = Row(actor); return r == IntPtr.Zero ? -1f : *(float*)(r + ROW_RANGE); }

    /// <summary>Do its eyes have this player right now? The game's own answer: range, cone, walls, hiding.</summary>
    public static bool Sees(IntPtr actor, IntPtr player)
    {
        if (player == IntPtr.Zero || !Mem.Readable(player + OBJ_INDEX, 1)) return false;
        int at = *(byte*)(player + OBJ_INDEX);
        if (at >= 200) return false;
        var row = Row(actor);
        return row != IntPtr.Zero && (*(byte*)(row + ROW_SEEN + at) & 0x80) != 0;
    }

    /// <summary>Its current target, and whether the script holds it as visible.</summary>
    public static (uint Obj, bool Visible) Target(IntPtr sc)
    {
        uint impl = U(sc + SC_IMPL);
        if (!Plausible(impl) || !Mem.Readable((IntPtr)impl + IMPL_CURRENT, 12)) return (0, false);
        var t = (uint*)((IntPtr)impl + IMPL_CURRENT);
        return t[2] == 0 ? (0, false) : (t[1], (t[0] & 1) != 0);
    }

    static bool Command(IntPtr sc, int id, uint* data)
    {
        var vt = (IntPtr)U(sc);
        uint fn = U(vt + SLOT_ON_COMMAND * 4);
        if (!Plausible(fn)) return false;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, int, uint*, void>)fn)(sc, id, data); return true; }
        catch { return false; }
    }

    /// <summary>Would it fight this player at all? (An actor on a side its own side is against.)</summary>
    static bool Enemy(IntPtr actor, IntPtr player)
    {
        uint mine = U(actor + 0x50), theirs = U(player + 0x50);
        if (!Plausible(mine) || !Plausible(theirs)) return false;
        return (U((IntPtr)mine + 0xc) & (1u << (int)(U((IntPtr)theirs + 4) & 0x1f))) != 0;
    }

    static bool CanTell(IntPtr actor, IntPtr sc, IntPtr player)
    {
        uint impl = U(sc + SC_IMPL);
        return player != IntPtr.Zero && Plausible(impl) && U((IntPtr)impl + IMPL_LIST + 4) <= 10 && Enemy(actor, player);
    }

    /// <summary>"You see this player": the game's own alert. Its surprise, then the fight, follow by themselves.</summary>
    public static bool Alert(IntPtr actor, IntPtr sc, IntPtr player)
    {
        if (!CanTell(actor, sc, player)) return false;
        var d = stackalloc uint[4] { (uint)(nint)player, 0, 0, 0 };
        return Command(sc, CMD_VISIBLE, d);
    }

    /// <summary>Straight into combat with this player, then the alert.</summary>
    /// <remarks>
    /// ⚠ IN THIS ORDER: the combat command (0x6e4a10) marks the target visible only if the eyes have it
    /// right now, and takes the mark away otherwise; the alert puts it back, and a samurai in combat
    /// without a target it can see leaves combat at once.
    /// </remarks>
    public static bool IntoFight(IntPtr actor, IntPtr sc, IntPtr player)
    {
        if (!CanTell(actor, sc, player)) return false;
        try
        {
            uint h = ((delegate* unmanaged[Thiscall]<IntPtr, uint>)Mem.Va(FN_HANDLE_OF))(player);
            // ⚠ the game stops dead (int3) on a handle that is nobody's
            if (h == 0 || ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(FN_REF))(h) != player) return false;
            var d = stackalloc uint[4] { h, 0, 0, 0 };
            return Command(sc, CMD_TO_COMBAT, d) && Alert(actor, sc, player);
        }
        catch { return false; }
    }

    /// <summary>"You do not see this player any more": it looks for them, as the game's samurai do.</summary>
    public static void LostSight(IntPtr sc, IntPtr player)
    {
        if (player == IntPtr.Zero) return;
        var d = stackalloc uint[4] { (uint)(nint)player, 0, 0, 0 };
        Command(sc, CMD_NOT_VISIBLE, d);
    }

    /// <summary>It forgets everyone; a fight without a target ends itself and gives its place round the player back.</summary>
    public static void Calm(IntPtr sc)
    {
        var d = stackalloc uint[4] { 0, 0, 0, 0 };
        Command(sc, CMD_CLEAR_TARGETS, d);
    }
}
