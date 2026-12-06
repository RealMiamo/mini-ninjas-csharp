using System.Text.Json.Nodes;
using MiniNinjas.Mods;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Enemies: the template's own dormant samurai switched on and moved (level_editor.enemy_hosts /
/// apply_enemies, ported -- standing enemies; patrol routes are not ported yet).
/// </summary>
/// <remarks>
/// An enemy is not a mesh to append. In the PRP it is a GROUP (its 9-float facing and 3-float
/// POSITION -- its parents carry the basis swap and cancel, so that position IS the world position)
/// holding one ACTOR (type 0x2007FA: the skinned samurai mesh, an `anmcol:…#Samurai*` animation set,
/// weapons, controller ZSoldier {idle mode, role, health, 50, No_Follower}). test_level ships them
/// all switched off. Placing one = taking an unused one of its kind: the group moved and turned, actor
/// and group switched on, and his SQUAD started (ZSquadScript::m_bStartActive) -- an actor under a
/// stopped squad never appears. Every other one stays off.
///
/// KINDS are told apart by their animation set (Samurai / SamuraiArcher / SamuraiSpear / Captain), and
/// a kind can restyle a host: the RED samurai is a sword samurai with ZLNKOBJ::MeshVariantId 5 and 110
/// health (read off C08/C12, where Enemy_*_Red groups are exactly that); a red captain is a captain with
/// variant 2 and 150. The variant picks which of the mesh's skins (Small_01 / Small_Red, Mid_Blue /
/// Mid_Red) and gear it wears. A patrolling host is set to stand (eIdleStand): its patrol route belongs
/// to the template's ground, not ours.
/// </remarks>
static class Enemies
{
    public const uint ActorType = 0x2007FA;

    /// <param name="Pool">the animation set its hosts carry</param>
    /// <param name="Weapon">the first weapon its hosts carry</param>
    /// <param name="Variant">MeshVariantId to write (null = keep the host's)</param>
    /// <param name="Health">ZSoldier's health to write (null = keep)</param>
    /// <param name="Body">the material its library body wears (to find that body)</param>
    /// <param name="Skin">the skin it is drawn in, in the editor (the body carries every skin of its mesh)</param>
    public sealed record KindSpec(string Key, string Label, string Pool, string Weapon, int? Variant, float? Health, string Body, string Skin);

    public static readonly KindSpec[] Kinds =
    [
        new("samurai_sword", "Samurai (sword)", "Samurai", "Sword_Samurai_01", 1, null, "Samurai_Small_01", "Samurai_Small_01"),
        new("samurai_red", "Red samurai", "Samurai", "Sword_Samurai_01", 5, 110, "Samurai_Small_01", "Samurai_Small_Red"),
        new("samurai_bow", "Samurai archer (bow)", "SamuraiArcher", "Bow_Ninja_01", 2, null, "Samurai_Small_01", "Samurai_Small_01"),
        new("samurai_spear", "Samurai (spear)", "SamuraiSpear", "Spear_Samurai_01", 3, null, "Samurai_Small_01", "Samurai_Small_01"),
        new("samurai_captain", "Samurai captain", "Captain", "Sword_Samurai_Mid_01", 1, 100, "Samurai_Mid_Blue", "Samurai_Mid_Blue"),
        new("samurai_captain_red", "Red samurai captain", "Captain", "Sword_Samurai_Mid_01", 2, 150, "Samurai_Mid_Blue", "Samurai_Mid_Red"),
    ];

    /// <summary>The library body each kind is drawn with: its material (for turning a body placed as a prop into the enemy).</summary>
    public static readonly Dictionary<string, string> BodyMaterial = Kinds.ToDictionary(k => k.Key, k => k.Body);

    sealed class Host
    {
        public string Pool = "", Weapon = "";
        public int Actor, Group, PosIdx, RotIdx;
        public int? SquadFlag, VariantIdx, IdleIdx, HealthIdx;
        public bool SquadOn, Patrol;
    }

    public sealed record Wanted(string Kind, double[] Pos, double Yaw);

    static List<Host> Hosts(LevelFile lv)
    {
        var ins = lv.ParsedPrp().Ins;
        var (gms, _) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var ents = Breakables.Entities(lv, gms);
        var objs = SceneGraph.Walk(ins);
        var by = objs.ToDictionary(o => o.Index);
        // every squad's m_bStartActive, matched by the controller's NAME (its body varies)
        var squads = new Dictionary<int, int>();
        foreach (var o in objs)
        {
            if (o.Ctl == 0) continue;
            foreach (var (name, a, _) in Breakables.Controllers(ins, o))
                if (name == "ZSquadScript" && a < ins.Count && ins[a].Op == PrpOp.Bool) { squads[o.Index] = a; break; }
        }
        // squads that carry a patrol: their soldiers would walk a route that is not on our ground
        var patrolSquads = new HashSet<int>();
        foreach (var o in objs)
        {
            if (!ents.TryGetValue(o.Index - 1, out var en) || !en.Name.Contains("PatrolBehaviour", StringComparison.OrdinalIgnoreCase)) continue;
            int t = o.Parent;
            while (t > 0 && by.ContainsKey(t)) { if (squads.ContainsKey(t)) { patrolSquads.Add(t); break; } t = by[t].Parent; }
        }
        var pools = Kinds.Select(k => k.Pool).ToHashSet();
        var outl = new List<Host>();
        foreach (var (ei, e) in ents)
        {
            if (e.Type != ActorType || !by.TryGetValue(ei + 1, out var rec) || rec.Parent <= 0 || !by.TryGetValue(rec.Parent, out var grp)) continue;
            int pe = SceneGraph.PropsEnd(ins, rec);
            // the animation set names the kind; the MeshVariantId is the Int32 three before it
            int? animIdx = null;
            for (int j = rec.First; j < pe; j++)
                if (ins[j].Op is PrpOp.String or PrpOp.StringOrArrayE && ins[j].Text is { } s && s.StartsWith("anmcol:", StringComparison.Ordinal)) { animIdx = j; break; }
            if (animIdx is not { } ai) continue;
            var pool = ins[ai].Text!.Split('#')[^1];
            if (!pools.Contains(pool)) continue;
            int? variant = ai >= 3 && ins[ai - 3].Op == PrpOp.Int32 ? ai - 3 : null;
            var weapons = new List<string>();
            for (int j = rec.First; j < rec.End && j < ins.Count; j++)
                if (ins[j].Op is PrpOp.String or PrpOp.StringOrArrayE && ins[j].Text is { } s && s.Contains("Weapon")) weapons.Add(s.Split('\\')[^1]);
            if (weapons.Count == 0) continue;
            // ZSoldier {idle, role, health, …}
            int? idle = null, health = null;
            foreach (var (name, a, b) in Breakables.Controllers(ins, rec))
            {
                if (name != "ZSoldier") continue;
                if (a < b && ins[a].Text is { } t0 && t0.StartsWith("eIdle", StringComparison.Ordinal)) idle = a;
                for (int j = a; j < b; j++) if (ins[j].Op == PrpOp.Float32) { health = j; break; }
                break;
            }
            if (idle is null) continue;
            var (pos, rot) = Breakables.Arrays(ins, grp);
            if (pos is null || rot is null) continue;
            int? flag = null; int squad = -1;
            for (int t = rec.Parent; t > 0 && by.ContainsKey(t); t = by[t].Parent)
                if (squads.TryGetValue(t, out var f)) { flag = f; squad = t; break; }
            outl.Add(new Host
            {
                Pool = pool, Weapon = weapons[0], Actor = ei, Group = grp.Index - 1, PosIdx = pos.Value, RotIdx = rot.Value,
                SquadFlag = flag, SquadOn = flag is { } ff && ins[ff].Num != 0, Patrol = squad > 0 && patrolSquads.Contains(squad) || ins[idle.Value].Text == "eIdlePatrol",
                VariantIdx = variant, IdleIdx = idle, HealthIdx = health,
            });
        }
        // already-running squads first (proven by the level loading), patrollers last, squadless never
        return [.. outl.Where(h => h.SquadFlag is not null).OrderBy(h => !h.SquadOn).ThenBy(h => h.Patrol).ThenBy(h => h.Actor)];
    }

    public static List<string> Apply(LevelFile lv, List<Wanted> wanted)
    {
        var steps = new List<string>();
        if (wanted.Count == 0) return steps;
        var hosts = Hosts(lv);
        var ins = lv.ParsedPrp().Ins;
        var (gms, slack) = SceneGraph.GmsDecompress(lv.Get(".gms"));
        var used = new HashSet<int>();
        var missing = new Dictionary<string, int>();
        var placed = new Dictionary<string, int>();
        foreach (var w in wanted)
        {
            var kind = Kinds.FirstOrDefault(k => k.Key == w.Kind);
            if (kind is null) { missing[w.Kind] = missing.GetValueOrDefault(w.Kind) + 1; continue; }
            var h = hosts.FirstOrDefault(c => c.Pool == kind.Pool && c.Weapon == kind.Weapon && !used.Contains(c.Actor));
            if (h is null) { missing[w.Kind] = missing.GetValueOrDefault(w.Kind) + 1; continue; }
            used.Add(h.Actor);
            for (int k = 0; k < 3; k++) ins[h.PosIdx + 1 + k].Num = (float)w.Pos[k];
            double a = w.Yaw * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
            double[] m = [c, 0, s, 0, 1, 0, s, 0, -c];                 // level_editor._write_yaw
            for (int n = 0; n < 9; n++) ins[h.RotIdx + 1 + n].Num = (float)m[n];
            if (kind.Variant is { } v && h.VariantIdx is { } vi) ins[vi].Num = v;
            if (kind.Health is { } hp && h.HealthIdx is { } hi) ins[hi].Num = hp;
            if (h.IdleIdx is { } ii && ins[ii].Text != "eIdleStand") ins[ii].Text = "eIdleStand";
            SceneGraph.SetActive(gms, h.Actor, true);
            SceneGraph.SetActive(gms, h.Group, true);
            if (h.SquadFlag is { } sf) ins[sf].Num = 1;                // the squad is what brings him up
            placed[kind.Label] = placed.GetValueOrDefault(kind.Label) + 1;
        }
        foreach (var h in hosts.Where(h => !used.Contains(h.Actor))) SceneGraph.SetActive(gms, h.Actor, false);
        int patrols = StopPatrols(lv, ins, gms);
        if (patrols > 0) steps.Add($"{patrols} template patrol{(patrols == 1 ? "" : "s")} switched off — the samurai stand where you put them and never walk off to the template village's routes");
        lv.Set(".gms", SceneGraph.GmsCompress(gms, slack));
        if (placed.Count > 0) steps.Add($"{placed.Values.Sum()} enem{(placed.Values.Sum() == 1 ? "y" : "ies")} placed ({string.Join(", ", placed.Select(p => $"{p.Value} {p.Key.ToLowerInvariant()}"))}) — the template's own, switched on where you put them");
        foreach (var (k, n) in missing)
        {
            var kind = Kinds.FirstOrDefault(x => x.Key == k);
            int have = kind is null ? 0 : hosts.Count(x => x.Pool == kind.Pool && x.Weapon == kind.Weapon);
            steps.Add($"⚠ {n} × {kind?.Label ?? k}: the level has no more of those to use ({have} in all{(kind is { Pool: "Samurai" } ? ", shared by sword and red samurai" : kind is { Pool: "Captain" } ? ", shared by both captains" : "")})");
        }
        return steps;
    }

    /// <summary>
    /// Every template PATROL switched off (level_editor.apply_enemies' "others" branch, and more).
    /// </summary>
    /// <remarks>
    /// A patrol belongs to the SQUAD: a PatrolBehaviour entity whose PatrolBehaviourRout controller
    /// holds {mode, auto-start, base, …} and a spline child with the route. A squad we start for our
    /// samurai walked that route -- the template village's, nowhere on our ground -- and with "base"
    /// set it is what the squad falls back to whenever it is unsure of the player, so mid-fight the
    /// samurai broke off and marched back to it, snapping across the old route's points (the author
    /// 2026-12-03: "mid fight the samurais force themself too go too their path"). Python cleared
    /// auto and the spline; this also clears "base", so it is not what the squad falls back to.
    /// Routes of our own are not ported yet, so every patrol goes.
    /// </remarks>
    static int StopPatrols(LevelFile lv, List<PrpIns> ins, byte[] gms)
    {
        const uint SplineType = 0x2000CF;
        var ents = Breakables.Entities(lv, gms);
        var objs = SceneGraph.Walk(ins);
        var kids = objs.GroupBy(o => o.Parent).ToDictionary(g => g.Key, g => g.ToList());
        int n = 0;
        foreach (var o in objs)
        {
            if (o.Ctl == 0) continue;
            foreach (var (name, a, b) in Breakables.Controllers(ins, o))
            {
                if (name != "PatrolBehaviourRout") continue;
                // ePath, auto, base, minicut, moveset, sync, end-as-idle, leader, spline
                var ops = Enumerable.Range(a, Math.Max(0, b - a)).Where(j => ins[j].Op is PrpOp.String or PrpOp.StringOrArrayE or PrpOp.Bool).ToList();
                if (ops.Count >= 3)
                {
                    if (ins[ops[1]].Op == PrpOp.Bool) ins[ops[1]].Num = 0;     // does not start by itself
                    if (ins[ops[2]].Op == PrpOp.Bool) ins[ops[2]].Num = 0;     // is not what the squad returns to
                }
                // (the PatrolBehaviour entity itself stays: its squad script refers to it)
                foreach (var c in kids.GetValueOrDefault(o.Index) ?? [])
                    if (ents.TryGetValue(c.Index - 1, out var ce) && ce.Type == SplineType) SceneGraph.SetActive(gms, c.Index - 1, false);
                n++;
                break;
            }
        }
        return n;
    }

    /// <summary>The enemy kind a library asset's body is, if it is one (a samurai body placed from the props list).</summary>
    public static string? KindOfAsset(string assetsDir, string assetId)
    {
        try
        {
            if (JsonNode.Parse(PyStudio.JsonText(Path.Combine(assetsDir, "entities", assetId, "asset.json"))) is not JsonObject a) return null;
            var mats = (a["parts"] as JsonArray ?? []).OfType<JsonObject>().Select(p => p["material_name"]?.ToString() ?? "").ToList();
            foreach (var kind in Kinds)                                // the first kind that wears it (sword before red, blue captain before red)
                if (mats.Any(n => n.EndsWith("/" + kind.Body, StringComparison.Ordinal))) return kind.Key;
        }
        catch { }
        return null;
    }
}
