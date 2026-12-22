using System.Numerics;

namespace MiniNinjas.Studio.IO;

/// <summary>
/// Where Hiro's sword and its holster are while a clip plays, as the game has them.
/// </summary>
/// <remarks>
/// (the author 2026-12-15: "we also need the sword too be in the right position for animations and despawn for animatiosn where
/// hiro doesent hold the sword".) No clip moves the sword: the game's CODE hangs it on one of three bones of his, and the clips
/// are made for where it is then.
/// <list type="bullet">
/// <item>In a hand a piece hangs on that hand's attacher with no turn and no step of its own: the points of the file, times the
/// bone. On his back the sword and the holster share one place (the recipe's "affine"), so the blade is inside the holster.
/// Both are from what the running game was seen to hang there (the launcher's p2_items.txt).</item>
/// <item>WHEN, in the order it is asked here: the code's fixed frames in the clips that draw it and put it away; what it puts
/// the sword away for (magic, the hat as a boat); his own list of clips, which says which are for "weapon out" and which for
/// "weapon put away" (AnmFile.Use); the keys in the boss moves (AnmFile.Keys).</item>
/// <item>What none of them says is told from his right hand: his fingers are shut round the handle in exactly one way.</item>
/// </list>
/// </remarks>
static class HiroSword
{
    public enum Place { Back, RightHand, LeftHand, Gone }

    /// <summary>From a frame of the clip on: where the two pieces are.</summary>
    public readonly record struct Step(int From, Place Sword, Place Holster);

    public const string Sword = "Sword", Holster = "Holster";

    /// <summary>From where a piece is on his back (in the model) to its own points as the file has them.</summary>
    static readonly Lazy<Matrix4x4> OffHisBack = new(() =>
    {
        var part = SubjectsBuild.Recipe()["parts"]!.AsArray().First(p => p!["meta"]?["id"]?.GetValue<int>() == 307 && p["meta"]?["frame"]?.ToString() == "worn");
        var a = part!["affine"]!.AsArray().Select(r => r!.AsArray().Select(x => (float)x!.GetValue<double>()).ToArray()).ToArray();
        return Matrix4x4.Invert(new(a[0][0], a[0][1], a[0][2], 0, a[1][0], a[1][1], a[1][2], 0, a[2][0], a[2][1], a[2][2], 0, a[3][0], a[3][1], a[3][2], 1), out var i) ? i : Matrix4x4.Identity;
    });

    /// <summary>The points of the sword or the holster, in a hand or nowhere; null: on his back, where his bones take it anyway.</summary>
    public static float[]? Move(ModelPart part, Place at, CharRig rig, Matrix4x4[] world)
    {
        if (at == Place.Back) return null;
        if (at == Place.Gone) return new float[part.Pos.Length];            // (every point on one spot: nothing to see)
        int hand = Array.FindIndex(rig.Bones, b => b.Name == (at == Place.RightHand ? "r hand attacher" : "l hand attacher"));
        if (hand < 0) return null;
        var m = OffHisBack.Value * world[hand];
        var o = new float[part.Pos.Length];
        for (int i = 0; i + 2 < o.Length; i += 3)
        {
            var v = Vector3.Transform(new Vector3(part.Pos[i], part.Pos[i + 1], part.Pos[i + 2]), m);
            (o[i], o[i + 1], o[i + 2]) = (v.X, v.Y, v.Z);
        }
        return o;
    }

    public static Step At(IReadOnlyList<Step> plan, double frame) => plan.LastOrDefault(s => s.From <= frame, plan[0]);

    /// <summary>Boss moves and scenes with the sword out that have no key and no shut hand to tell it by (seen in pictures of every one; the Warlord's from the code).</summary>
    static readonly string[] OutInThese =
    [
        "SnowBoss_Specific_01#Slash_01", "SnowBoss_Specific_01#Slash_02", "SnowBoss_Specific_01#Jump_On_Back", "SnowBoss_Specific_01#Sit_On_Back",
        "SnowBoss_Specific_01#Hiro_Bosskiller_Failure_01", "#FartBoss_Hiro_Knockback", "#Ninja_cut_stilts_part_02", "Evil_Warlord/Hiro_Specific#Hiro_Bosskiller",
        "C11_CUT_OnBackAttack_01/Hero#Hero", "C11_CUT_OnBackAttack_Wounded/Hiro#Hiro", "C11_CUT_OnBackAttack_Failure/Hiro#Hiro", "C11_CUT_Roof_QTE_Failure/Hiro#Hiro",
    ];

    /// <summary>The whole clip: never empty, the first step from frame 0.</summary>
    public static List<Step> Plan(AnmFile anm, CharRig rig, AnmFile.Clip clip)
    {
        const Place Back = Place.Back, Hand = Place.RightHand;
        List<Step> All(bool drawn) => [new(0, drawn ? Hand : Back, Back)];
        string name = clip.Name;
        bool Is(int c) => anm.Names[c] == name;                             // (a clip can be there more than once, each with uses of its own)
        var uses = anm.Uses.GetValueOrDefault("Ninja") ?? [];
        var what = uses.Where(u => Is(u.Clip)).Select(u => u.What).Distinct().ToList();

        // as an animal he has neither
        if (name.StartsWith("Animals/", StringComparison.Ordinal) || what.Any(w => Under(w, "/Movement/FishForm"))) return [new(0, Place.Gone, Place.Gone)];

        // the frames are the game's own (ZNinjaSheathSword, ZNinjaUnSheathSword and the quick ones)
        switch (name[(name.LastIndexOf('#') + 1)..].ToLowerInvariant())
        {
            case "ninja_sheath_sword" or "ninja_sheath_sword_ub": return [new(0, Hand, Back), new(1, Hand, Place.LeftHand), new(26, Back, Back)];
            case "ninja_unsheath_sword" or "ninja_unsheath_sword_ub": return [new(0, Back, Back), new(3, Hand, Back)];
            case "ub_sheat_sword": return [new(0, Hand, Back), new(5, Back, Back)];
            case "ub_unsheat_sword": return [new(0, Back, Back), new(8, Hand, Back)];
        }
        // a blow that starts with the sword away: it is in his hand when the blow starts
        if (what.Count > 0 && what.All(w => Under(w, "/CloseCombat/Sword/UnsheathAttack")))
            return [new(0, Back, Back), new(anm.Keys(clip.Index).Where(k => k.What is 13 or 34).Select(k => k.Frame).DefaultIfEmpty(0).Min(), Hand, Back)];
        // the game puts it away before it starts any of these
        if (what.Any(w => Under(w, "/KujiMagic/", "/Movement/Rafting/", "/Movement/Skiing/"))) return All(false);
        if (name.EndsWith("_tense", StringComparison.OrdinalIgnoreCase)) return All(true);      // (the team's word for "weapon out")

        int drawn = 0, away = 0;
        foreach (var of in what)
        {
            if (Under(of, "/CloseCombat/Hammer", "/CloseCombat/Spear")) continue;             // (other ninjas' weapons: every list has them)
            // blows are only struck with it
            if (Under(of, "/CloseCombat/", "/Movement/CloseCombatMovement/") || Under(of, "/Movement/Jump/") && of.Contains("Attack", StringComparison.Ordinal)) { drawn += 2; continue; }
            var here = uses.Where(u => u.What == of).ToList();
            bool armed = here.Any(u => u.Armed && Is(u.Clip)), other = here.Any(u => !u.Armed && Is(u.Clip));
            if (armed && other) continue;                                   // (the same clip either way: it says nothing)
            if (armed) drawn++;
            else if (here.Any(u => u.Armed || u.Unarmed && Is(u.Clip))) away++;
        }
        if (drawn != away) return All(drawn > away);

        var keys = anm.Keys(clip.Index).ToList();
        bool boss = what.Any(w => Under(w, "/Special_moves/"));
        if (boss && keys.Any(k => k.What is 6 or 7))
        {
            List<Step> steps = [.. keys.Where(k => k.What is 6 or 7).OrderBy(k => k.Frame).Select(k => new Step(k.Frame, k.What == 6 ? Hand : Back, Back))];
            if (steps[0].From > 0) steps.Insert(0, new(0, steps[0].Sword == Hand ? Back : Hand, Back));
            return steps;
        }
        if (boss && keys.Any(k => k.What == 34) || OutInThese.Any(x => name.EndsWith(x, StringComparison.Ordinal))) return All(true);

        if (!name.StartsWith("Cutscenes/", StringComparison.Ordinal)) return All(Grip(anm, rig, clip, clip.MaxFrame / 2.0) < Shut);
        // a scene can start without it: he draws it when his hand shuts round the handle
        for (int f = 0; f <= clip.MaxFrame; f++)
            if (Grip(anm, rig, clip, f) < Shut) return f == 0 ? All(true) : [new(0, Back, Back), new(f, Hand, Back)];
        return All(false);
    }

    static bool Under(string of, params ReadOnlySpan<string> starts) { foreach (var s in starts) if (of.StartsWith(s, StringComparison.Ordinal)) return true; return false; }

    const float Shut = 3;

    /// <summary>How far (degrees) the fingers of his right hand are from how they hold the sword when he stands ready with it.</summary>
    public static float Grip(AnmFile anm, CharRig rig, AnmFile.Clip clip, double frame)
    {
        if (_ready is not { } r || r.Anm != anm || r.Rig != rig)
        {
            int at = anm.Names.FindIndex(n => n.EndsWith("Ambient#Stand_Tense_Sword", StringComparison.Ordinal));
            _ready = r = (anm, rig, at < 0 ? [] : Fingers(rig, anm.Decode(at), 30));
        }
        return r.Fingers.Count == 0 ? 180 : r.Fingers.Zip(Fingers(rig, clip, frame), (x, y) => MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(x, y)), 0, 1)) * 360 / MathF.PI).Average();
    }

    static (AnmFile Anm, CharRig Rig, List<Quaternion> Fingers)? _ready;

    static List<Quaternion> Fingers(CharRig rig, AnmFile.Clip clip, double frame)
    {
        var world = rig.Pose(clip, frame);
        var outp = new List<Quaternion>();
        for (int i = 0; i < rig.Bones.Length; i++)
            if (rig.Bones[i].Name.StartsWith("RIGHT_FINGER", StringComparison.Ordinal) && Matrix4x4.Invert(world[rig.Bones[i].Parent], out var hand))
                outp.Add(Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(world[i] * hand)));
        return outp;
    }
}
