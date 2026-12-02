using System.Text;
using MiniNinjas.Overlay.Console;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// `samurai dump`: the STRIPPED information a server-side samurai brain needs, read from the game's
/// own AI for every samurai on the level, written to &lt;game&gt;/samurai_dump.txt.
/// </summary>
/// <remarks>
/// The author (2026-11-22): the server owns every samurai's state without running a game, and the
/// samurai must "act like a normal samurai" -- so the game's AI is reversed first. Layouts are the
/// prototype PDB's (CPPScript::ZSoldier / ZSamurai, ZPatrolBehaviourGoal, ZIdleGoal ...); every
/// class name is read through RTTI, so an offset that is wrong in retail shows up as a wrong or
/// missing name rather than being trusted.
/// <para>
/// ZSoldier: +0x4 m_TaskStack (vector of ZTask*), +0x45 m_bCulled, +0x54 m_RegisteredGoals (vector
/// of ZGoal*), +0xcc m_eBaseState, +0xd0 m_pSquad, +0x12c m_eMoveSet, +0x134 m_pSpecs, +0x138
/// m_eNinjaType, +0x158 m_vStartPos, +0x164 m_vStartDir, +0x174 m_fRubberBandLength.
/// ZPatrolBehaviourGoal: +0x28 m_pSplinePath, +0x74 m_pPathPoints, +0x78 m_ePath, +0x7c
/// m_pPathIndices, +0x84 m_iTargetIndex, +0x8c m_bGroupSync, +0x94 m_pLeader. ZIdleGoal: +0x14
/// m_vIdlePos, +0x20 m_vIdleDir. ZIdleWalkGoal: +0x14 m_vPos. ZWanderingIdleGoal: +0x14 m_vStartPos.
/// </para>
/// </remarks>
internal static unsafe class SamuraiDump
{
    static bool Plausible(uint p) => p > 0x10000 && p < 0x7ff00000;
    static uint U(IntPtr a) => Mem.Readable(a, 4) ? *(uint*)a : 0;
    static float F(IntPtr a) => Mem.Readable(a, 4) ? *(float*)a : float.NaN;
    static string V3(IntPtr a) => $"({F(a):0.#}, {F(a + 4):0.#}, {F(a + 8):0.#})";
    static string Cls(uint obj) => Plausible(obj) && Mem.Readable((IntPtr)obj, 4) ? Rtti.Name(*(uint*)obj) : "";

    static List<uint> Vec(IntPtr at, int max = 32)
    {
        var l = new List<uint>();
        uint b = U(at), e = U(at + 4);
        if (!Plausible(b) || e < b || e - b > 4u * (uint)max) return l;
        for (uint p = b; p < e; p += 4) l.Add(U((IntPtr)p));
        return l;
    }

    /// <summary>One squad behaviour, with a patrol's route in full.</summary>
    static void Behaviour(StringBuilder sb, uint g)
    {
        string c = Cls(g);
        var gp = (IntPtr)g;
        // ZBehaviourGoal: +0x8 state, +0x10 rush, +0x14 behaviour id, +0x18 behaviour rout, +0x20 completed, +0x21 one-shot
        sb.Append($"   behaviour 0x{g:x} {c}  id {U(gp + 0x14)} state {U(gp + 0x8)} rout 0x{U(gp + 0x18):x} {Cls(U(gp + 0x18))}");
        if (c.Contains("Patrol"))
        {
            uint pts = U(gp + 0x74), idx = U(gp + 0x7c), spline = U(gp + 0x28);
            sb.Append($"\n      PATROL path={U(gp + 0x78)} target={U(gp + 0x84)} maxSoldiers={U(gp + 0x80)} moveSet={U(gp + 0x88)} "
                      + $"groupSync={(Mem.Readable(gp + 0x8c, 2) ? *(byte*)(gp + 0x8c) : 255)} endAsIdle={(Mem.Readable(gp + 0x8d, 1) ? *(byte*)(gp + 0x8d) : 255)} "
                      + $"leader=0x{U(gp + 0x94):x} {Cls(U(gp + 0x94))} spline=0x{spline:x} {Cls(spline)} points=0x{pts:x} {Cls(pts)} indices=0x{idx:x} {Cls(idx)}");
            // ⚠ THE ROUTE IS A REFTAB of waypoint objects placed in the level (18:17, C01): Count is
            // slot 8, GetRefNr(i) slot 13; a ref resolves through 0x4f8f60. Each waypoint's name and
            // position -- the base geom's +0x24 and its world point (0x42e160, as 0x511068 uses it).
            if (Plausible(pts) && Cls(pts).Contains("REFTAB"))
            {
                try
                {
                    var vt = (IntPtr)(*(uint*)pts);
                    int count = ((delegate* unmanaged[Thiscall]<IntPtr, int>)(*(IntPtr*)(vt + 8 * 4)))((IntPtr)pts);
                    sb.Append($"\n      ROUTE: {count} waypoint(s)");
                    var getRef = (delegate* unmanaged[Thiscall]<IntPtr, int, uint>)(*(IntPtr*)(vt + 13 * 4));
                    for (int i = 0; i < count && i < 64; i++)
                    {
                        uint r = getRef((IntPtr)pts, i);
                        var obj = r == 0 ? IntPtr.Zero : ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(0x4f8f60))(r);
                        if (obj == IntPtr.Zero) { sb.Append($"\n        [{i}] ref {r}: nothing"); continue; }
                        string oc = Cls((uint)(nint)obj);
                        // a wrapper (has a vtable) keeps its base geom at +4; a base geom IS the geom
                        var geom = oc.Length > 0 && Plausible(U(obj + 4)) ? (IntPtr)U(obj + 4) : obj;
                        string name = "";
                        uint np = U(geom + 0x6c);
                        if (Plausible(np) && Mem.Readable((IntPtr)np, 2)) { var p = (byte*)np; int n2 = 0; while (n2 < 63 && p[n2] != 0) n2++; name = new string((sbyte*)p, 0, n2); }
                        var w3 = stackalloc float[3];
                        string world = "?";
                        // 0x42f090(geom, inout vec3): the geom's local point -> world (0x4f9430 jumps
                        // here for an actor). The origin in gives the waypoint's world position.
                        w3[0] = w3[1] = w3[2] = 0f;
                        try { ((delegate* unmanaged[Thiscall]<IntPtr, float*, void>)Mem.Va(0x42f090))(geom, w3); world = $"({w3[0]:0.#}, {w3[1]:0.#}, {w3[2]:0.#})"; } catch { }
                        sb.Append($"\n        [{i}] ref {r} -> {(oc.Length > 0 ? oc : "geom")} \"{name}\" local {V3(geom + 0x24)} world {world}");
                    }
                }
                catch (Exception e) { sb.Append($"\n      ROUTE: could not read ({e.Message})"); }
            }
            foreach (var (lab, at) in (ReadOnlySpan<(string, uint)>)[("goal", g), ("points", pts), ("indices", idx), ("spline", spline), ("rout", U(gp + 0x18))])
                if (Plausible(at) && Mem.Readable((IntPtr)at, 0x200))
                {
                    var w = new StringBuilder();
                    for (int i = 0; i < 128; i++) w.Append(((float*)at)[i].ToString("0.##")).Append(' ');
                    sb.Append($"\n      {lab} raw floats: {w}");
                    var h = new StringBuilder();
                    for (int i = 0; i < 64; i++) h.Append(((uint*)at)[i].ToString("x")).Append(' ');
                    sb.Append($"\n      {lab} raw words:  {h}");
                }
        }
        sb.AppendLine();
    }

    public static void Run()
    {
        var sb = new StringBuilder();
        int n = 0;
        sb.AppendLine($"samurai dump, level {EnemyHp.LevelPublic}, {DateTime.Now:HH:mm:ss}");
        foreach (var (a, id, prim) in EnemyHp.Known())
        {
            var sc = EnemyHp.ScriptOfPublic(a);
            sb.AppendLine();
            sb.AppendLine($"== actor id {id} model {prim} at 0x{(nint)a:x}, dead={EnemyHp.IsDeadPublic(a)}, animal={EnemySync.IsAnimal(a)}");
            if (sc == IntPtr.Zero) { sb.AppendLine("   no soldier script"); continue; }
            n++;
            sb.AppendLine($"   script 0x{(nint)sc:x} {Cls((uint)(nint)sc)}  NOW at {V3(a + 0x458)}");
            sb.AppendLine($"   start pos {V3(sc + 0x158)} dir {V3(sc + 0x164)} baseState {U(sc + 0xcc)} moveSet {U(sc + 0x12c)} "
                          + $"ninjaType {U(sc + 0x138)} culled {(Mem.Readable(sc + 0x45, 1) ? *(byte*)(sc + 0x45) : 255)} rubberBand {F(sc + 0x174):0.#}");
            uint squad = U(sc + 0xd0);
            sb.AppendLine($"   squad 0x{squad:x} {Cls(squad)}");
            uint specs = U(sc + 0x134);
            if (Plausible(specs) && Mem.Readable((IntPtr)specs, 0x80))
            {
                var w = new StringBuilder();
                for (int i = 0; i < 32; i++) w.Append(((float*)specs)[i].ToString("0.##")).Append(' ');
                sb.AppendLine($"   specs 0x{specs:x} {Cls(specs)} first floats: {w}");
            }

            sb.Append("   task stack:");
            foreach (var t in Vec(sc + 0x4)) sb.Append(' ').Append(Cls(t) is { Length: > 0 } c ? c : $"0x{t:x}");
            sb.AppendLine();

            foreach (var g in Vec(sc + 0x54, 64))
            {
                string c = Cls(g);
                var gp = (IntPtr)g;
                sb.Append($"   goal 0x{g:x} {c}");
                if (c.Contains("ZPatrolBehaviourGoal"))
                {
                    uint pts = U(gp + 0x74), idx = U(gp + 0x7c), spline = U(gp + 0x28);
                    sb.Append($"  path={U(gp + 0x78)} target={U(gp + 0x84)} groupSync={(Mem.Readable(gp + 0x8c, 1) ? *(byte*)(gp + 0x8c) : 255)} "
                              + $"leader=0x{U(gp + 0x94):x} spline=0x{spline:x} {Cls(spline)} points=0x{pts:x} {Cls(pts)} indices=0x{idx:x}");
                    if (Plausible(pts) && Mem.Readable((IntPtr)pts, 0x100))
                    {
                        var w = new StringBuilder();
                        for (int i = 0; i < 64; i++) w.Append(((float*)pts)[i].ToString("0.#")).Append(' ');
                        sb.Append($"\n      points raw: {w}");
                    }
                }
                else if (c.Contains("ZIdleGoal")) sb.Append($"  pos {V3(gp + 0x14)} dir {V3(gp + 0x20)} usePosDir {(Mem.Readable(gp + 0x2c, 1) ? *(byte*)(gp + 0x2c) : 255)}");
                else if (c.Contains("ZIdleWalkGoal")) sb.Append($"  pos {V3(gp + 0x14)} style {U(gp + 0x20)}");
                else if (c.Contains("ZWanderingIdleGoal")) sb.Append($"  start {V3(gp + 0x14)}");
                sb.AppendLine();
            }
        }
        // ⚠ PATROLS BELONG TO THE SQUAD, not to a soldier: no soldier on C01 carried a patrol goal,
        // and their idle spots were not their start spots -- the squad walks them. CPPScript::ZSquad:
        // +0x4 task stack, +0x54 registered goals, +0xcc m_pDefaultGoal, +0xd0
        // m_pCurrentBehaviourGoal, +0xd4 m_bSoldiersInactive, +0xe0 m_pCaptain, +0xfc m_iNumSoldiers.
        var squads = new HashSet<uint>();
        foreach (var (a, _, _) in EnemyHp.Known())
        {
            var sc = EnemyHp.ScriptOfPublic(a);
            if (sc != IntPtr.Zero && Plausible(U(sc + 0xd0))) squads.Add(U(sc + 0xd0));
        }
        foreach (var sq in squads)
        {
            var q = (IntPtr)sq;
            sb.AppendLine();
            sb.AppendLine($"== squad 0x{sq:x} {Cls(sq)}: soldiers {U(q + 0xfc)}, inactive {(Mem.Readable(q + 0xd4, 1) ? *(byte*)(q + 0xd4) : 255)}, "
                          + $"captain 0x{U(q + 0xe0):x} {Cls(U(q + 0xe0))}");
            sb.AppendLine($"   default goal 0x{U(q + 0xcc):x} {Cls(U(q + 0xcc))}; CURRENT behaviour 0x{U(q + 0xd0):x} {Cls(U(q + 0xd0))}");
            sb.Append("   task stack:");
            foreach (var t in Vec(q + 0x4)) sb.Append(' ').Append(Cls(t) is { Length: > 0 } c ? c : $"0x{t:x}");
            sb.AppendLine();
            // ⚠ THE CURRENT BEHAVIOUR IS NOT IN THE REGISTERED LIST (18:13: the patrolling squad's
            // ZPatrolBehaviourGoal sat only at +0xd0), so it is described on its own
            var seen = new HashSet<uint>();
            foreach (var g in (uint[])[U(q + 0xd0), U(q + 0xcc), .. Vec(q + 0x54, 64)])
                if (Plausible(g) && seen.Add(g)) Behaviour(sb, g);
        }

        var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", $"samurai_dump_level{EnemyHp.LevelPublic}_{DateTime.Now:HHmmss}.txt");
        try { File.WriteAllText(path, sb.ToString()); } catch (Exception e) { DevConsole.Log("samurai dump: " + e.Message); return; }
        DevConsole.Log($"samurai dump: {n} samurai written to {path}");
        Win32.Log($"samurai dump: {n} samurai -> {path}");
    }
}
