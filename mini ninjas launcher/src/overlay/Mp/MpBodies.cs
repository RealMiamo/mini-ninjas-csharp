using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>Assigns an existing level body to each remote player.</summary>
/// <remarks>
/// Authored props are preferred. Actor fallback follows Python's actor path: slot 338 for ordinary
/// movement and slot 144 for large corrections, after body state is prepared.
/// </remarks>
internal static unsafe class MpBodies
{
    /// <summary>
    /// <c>CalcCenSize</c> — observed while the engine builds actor geometry.
    /// </summary>
    const uint FN_CALC_CEN_SIZE = 0x50cf10;

    const uint VT_ZFFACTOR = 0x78adf4;

    // ZFFActor vtable slots, by their prototype names. Proven: the proto's layout is the retail
    // layout, 415/415 for this class.
    const int SLOT_MOVE_TO_POSITION = 338; // (pos, dir)
    const int SLOT_MOVE_TO_MAT_POS = 144;  // (dir, pos)
    const int SLOT_IS_DEAD = 220;
    const int SLOT_IS_VISIBLE = 363;
    const int SLOT_SET_VISIBLE = 364;
    const int SLOT_SET_HP = 385;
    const int SLOT_GET_HP = 386;
    const int SLOT_SET_MAX_HP = 387;

    // the actor's own cached position, on the wrapper rather than on the base geom
    const int ACTOR_POS = 0x458;
    const int GEOM = 0x4;               // actor -> its base geom
    const int GEOM_BACKLINK = 0x60;     // base geom -> the actor, which is the liveness test
    const int GEOM_PRIM = 0x68;
    const int GEOM_POS = 0x24;
    const int GEOM_CENTER = 0x30;
    const int GEOM_RADIUS = 0x4c;
    const int GEOM_CONTROL = 0x3c;
    const int GEOM_DRAW_ENTRY = 0x58;
    const int GEOM_ROOM_LIST = 0x5a;
    const int GEOM_DYN_ID = 0x64;

    // the AI script's fields, found through its back-pointer to the actor
    const int SCRIPT_BACKLINK = 0x40;
    const int SCRIPT_DISABLED = 0x44;
    const int SCRIPT_INVULNERABLE = 0x119;
    const int SCRIPT_CAN_ATTACK = 0x13c;
    const int MODS_FROM = 0x8c, MODS_TO = 0xcc;   // the perception/combat block
    const int MODS_SIGHT_A = 0x98, MODS_SIGHT_B = 0xa0;

    const float BODY_HP = 9999f;
    const float SNAP_DISTANCE = 4000f;
    const long BODY_SETTLE_MS = 3000;

    // ── what the level built ─────────────────────────────────────────────────────────────────

    static readonly object _gate = new();
    static readonly List<IntPtr> _born = [];
    static readonly Dictionary<uint, bool> _bodyVt = [];
    static readonly List<int> _bodyPrims = [];
    static readonly Dictionary<uint, List<IntPtr>> _bodyGeoms = [];
    static long _bornAt, _levelChangedAt;
    static bool _on;

    /// <summary>Per-player state: which actor is theirs, and what has been done to it.</summary>
    sealed class Body
    {
        public IntPtr Actor;
        public IntPtr PropGeom;
        public uint PropPrim;
        public IntPtr Script;
        public bool Quieted, HpPinned, Told, HasOrder, Peaceful, HasSnapTarget;

        /// <summary>The RTTI name of the script's own class, and what may be written into it.</summary>
        /// <remarks>
        /// ⚠ THE FIELD OFFSETS BELONG TO ONE CLASS. Everything Hold and Quiet write is a
        /// CPPScript::ZSoldier or ZSamurai field; in another class those bytes are other fields and
        /// writing them corrupts the object. Python never wrote them blind -- it read the class and
        /// left villagers and animals alone because calming one BREAKS it.
        /// </remarks>
        public string ScriptKind = "";
        public bool KindKnown, SoldierShaped;
        public int SnapAttempts;
        public long AssignedAt, LastQuietAt, LastOrderAt, LastRejectedLogAt, LastScriptSearchAt;
        public long LastSnapAt;
        public long LastStatusAt;
        public float X, Y, Z, OrderX, OrderZ, SnapX, SnapY, SnapZ;
    }

    static readonly Dictionary<int, Body> _mine = [];

    /// <summary>Whether to borrow one of the level's actors as a remote player's body. OFF.</summary>
    /// <remarks>
    /// ⚠ OFF, AND IT SHOULD STAY OFF. This whole file BORROWS AN ACTOR THE LEVEL PLACED, which
    /// is a superseded approach: it turns one of the level's own enemies into the remote player, so
    /// a samurai walks around wearing Hiro's model and the level loses an enemy. The author: "now the
    /// enemy samurai is using hiros model ... in the python version we arent using the samurai
    /// anymore too become the other player we have a unique reversed enigneered second player no
    /// using other entities."
    /// <para>
    /// The real second player is the <c>p2</c> subsystem: a ZLNKOBJ body WE BUILD, documented in
    /// scripts/python/docs/subsystems/coop_second_player.md. Its load-bearing recipe is
    /// </para>
    /// <code>
    ///   p2 build pr        ZGROUP::CreateGeom + ClassInit (slot 62) IN THE PLAYER'S ROOM
    ///   p2 bind entity     m_iAnimVariationFlags = 0x20, m_iVisionID = 0, lend m_pGameEntity
    ///   p2 dynparent       borrow the player's room-list index (34) -- BEFORE p2 live
    ///   p2 live            copy a drawn geom's control word (0x48019182)
    ///   p2 draw            the assigner grants m_lDrawEntryId
    ///   p2 attach fresh    the room draw-list splice -- the step that makes it visible
    /// </code>
    /// <para>
    /// Nothing here is deleted, because the actor path's parts that are still true are reused by
    /// that work: the CalcCenSize level watch, the RTTI naming, calling by slot, and the
    /// CalcCenSize-after-a-move rule. But it does not run.
    /// </para>
    /// </remarks>
    const bool BorrowLevelActors = false;

    public static void Install()
    {
        if (!BorrowLevelActors)
        {
            Win32.Log("mp bodies: the borrowed-actor path is OFF — it turns one of the level's own "
                      + "enemies into the remote player. The real second player is the p2 built "
                      + "ZLNKOBJ body (coop_second_player.md), which is not ported yet.");
            return;
        }
        try
        {
            if (!CtxHook.Attach(Mem.Va(FN_CALC_CEN_SIZE),
                                (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnGeom))
            {
                Win32.Log("mp bodies: could not watch CalcCenSize — no bodies will be found");
                return;
            }
            _on = true;
            Win32.Log("mp bodies: watching the level build for body props and actors");
        }
        catch (Exception e) { Win32.Log("mp bodies: " + e.Message); }
    }

    /// <summary>Forget the previous level's objects and read the new level's authored body props.</summary>
    public static void LevelChanged(string sceneName)
    {
        var (level, prims, error) = ReadBodyPrims(sceneName);
        lock (_gate)
        {
            // The resolver can be called after this level has already built its actors.
            // Keep live candidates and discard pointers whose level has actually been freed.
            _born.RemoveAll(zg => !Live(zg));
            _bodyVt.Clear();
            _bodyPrims.Clear();
            _bodyPrims.AddRange(prims);
            _bodyGeoms.Clear();
            _mine.Clear();
            _bornAt = _born.Count > 0 ? Environment.TickCount64 : 0;
            _levelChangedAt = Environment.TickCount64;
            _toldNone = 0;
        }
        if (error is not null) Win32.Log($"mp bodies: {error}");
        else if (prims.Count > 0)
            Win32.Log($"mp bodies: level '{level}' has {prims.Count} configured body prim(s): "
                      + string.Join(", ", prims));
        else
            Win32.Log($"mp bodies: level '{level}' has no remote body props; actor fallback is enabled");
    }

    static (string Level, List<int> Prims, string? Error) ReadBodyPrims(string sceneName)
    {
        var leaf = sceneName.Replace('/', '\\');
        leaf = leaf[(leaf.LastIndexOf('\\') + 1)..];
        var level = Path.GetFileNameWithoutExtension(leaf);
        if (level.Length == 0) return (level, [], $"cannot determine the level name from '{sceneName}'");

        try
        {
            var gameDir = Path.GetDirectoryName(Environment.ProcessPath ?? "")
                          ?? Environment.CurrentDirectory;
            var root = Path.Combine(gameDir, "Scenes", "Locations");
            if (!Directory.Exists(root)) return (level, [], null);

            var archives = new List<string>();
            foreach (var folder in Directory.GetDirectories(root))
            {
                var archive = Path.Combine(folder, level + ".zip");
                if (File.Exists(archive)) archives.Add(archive);
            }
            var levelFolder = Path.Combine(root, level);
            if (Directory.Exists(levelFolder))
                archives.AddRange(Directory.GetFiles(levelFolder, "*.zip"));

            foreach (var archivePath in archives.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                using var archive = ZipFile.OpenRead(archivePath);
                var entry = archive.Entries.FirstOrDefault(e =>
                    e.FullName.Equals("remote_bodies.json", StringComparison.OrdinalIgnoreCase));
                if (entry is null) continue;

                using var stream = entry.Open();
                using var document = JsonDocument.Parse(stream);
                if (!document.RootElement.TryGetProperty("prims", out var values)
                    || values.ValueKind != JsonValueKind.Array)
                    return (level, [], $"{archivePath} has an invalid remote_bodies.json prims list");

                var prims = new List<int>();
                foreach (var value in values.EnumerateArray())
                    if (value.TryGetInt32(out var prim) && prim > 0 && !prims.Contains(prim))
                        prims.Add(prim);
                return (level, prims, null);
            }
        }
        catch (Exception e)
        {
            return (level, [], $"could not read remote body props for '{level}': {e.Message}");
        }
        return (level, [], null);
    }

    /// <summary>
    /// Runs for EVERY GEOM IN THE LEVEL, so it does almost nothing.
    /// </summary>
    /// <remarks>
    /// ⚠ IT MUST NOT THROW AND MUST NOT BE SLOW. It is entered from hand-written machine code with
    /// a saved register set; an exception unwinding through that does not produce a diagnosable
    /// crash. Every read is of the object the engine is itself calling a method on, so the only
    /// guard needed is that the pointer is a plausible one — a VirtualQuery per geom would be felt.
    /// <para>
    /// ⚠ THE ENGINE CAN RE-ENTER IT while building a level. Adding an actor already in the list is
    /// a no-op, which makes that safe.
    /// </para>
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnGeom(Regs* r)
    {
        try
        {
            var zg = (IntPtr)r->Ecx;
            if (!Plausible(zg)) return;
            var bg = (IntPtr)(*(uint*)(zg + GEOM));
            if (!Plausible(bg)) return;

            var prim = *(uint*)(bg + GEOM_PRIM);
            if (prim != 0)
            {
                bool captured = false;
                lock (_gate)
                {
                    if (_bodyPrims.Contains((int)prim))
                    {
                        if (!_bodyGeoms.TryGetValue(prim, out var geoms))
                            _bodyGeoms[prim] = geoms = [];
                        if (!geoms.Contains(bg))
                        {
                            geoms.Add(bg);
                            captured = true;
                        }
                    }
                }
                if (captured)
                    Win32.Log($"mp bodies: captured configured prop prim {prim} "
                              + $"(geom 0x{(nint)bg:x})");
            }

            uint vt = *(uint*)zg;
            bool isBodyType;
            lock (_gate)
            {
                if (!_bodyVt.TryGetValue(vt, out isBodyType))
                {
                    // ⚠ THE CLASS IS READ, AND THE NAME COUNTS. Restricting this to ZFFActor is
                    // the one place the C# diverged from the Python, and it is the difference
                    // between a body and nothing at all: THE BODY IS A DRESSED TENGU, and a tengu
                    // is not a ZFFActor. The Python carries a comment on this very line --
                    // "with the samurai switched off and a tengu as the body, 'actors 0' came
                    // back -- so a tengu's body is evidently NOT the ZFFActor class this was
                    // filtering for" -- and the level dresses exactly one tengu as Hiro.
                    //
                    // The log of the narrowed version is the proof: ZCHAROBJ, ZLNKOBJ and
                    // ZIKLNKOBJ all went by as "not body-compatible", so the real body was never
                    // a candidate and some never-instantiated ZFFActor was claimed instead --
                    // draw=0, no draw entry, nothing to see.
                    //
                    // ⚠ WHAT MADE THE NARROWING TEMPTING IS REAL, THOUGH: the slot numbers were
                    // proven against ZFFActor, so a class with a shorter vtable could have slot
                    // 144 read past the end of it. That is handled where the slots are called,
                    // by requiring the function pointer to be inside ninja.exe, rather than by
                    // throwing away the class that is actually the body.
                    var nm = Rtti.Name(vt);
                    isBodyType = vt == VT_ZFFACTOR || LooksLikeCharacter(nm);
                    _bodyVt[vt] = isBodyType;
                    if (isBodyType)
                        Win32.Log($"mp bodies: the level builds {(nm.Length > 0 ? nm : "class")} "
                                  + $"(vtable 0x{vt:x}) — could be a body");
                }
                if (!isBodyType) return;
                if (_born.Count >= 64 || _born.Contains(zg)) return;
                _born.Add(zg);
                _bornAt = Environment.TickCount64;
            }
        }
        catch { }
    }

    /// <summary>
    /// The class names Python keeps: anything whose name looks like a character.
    /// </summary>
    /// <remarks>
    /// ⚠ THIS IS A COMPATIBILITY TEST, NOT A DIAGNOSTIC. A tengu is the body and a tengu is not
    /// a ZFFActor, so a filter that keeps only ZFFActor keeps everything except the thing it is
    /// looking for. The vtable-layout worry that argues for narrowing it is answered in
    /// <see cref="Slot"/> instead.
    /// </remarks>
    static bool LooksLikeCharacter(string nm)
    {
        if (nm.Length == 0) return false;
        foreach (var w in (string[])["actor", "tengu", "charobj", "lnkobj"])
            if (nm.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    /// <summary>Read-only: the live ZFFActors the level built (for `hitbox on`).</summary>
    public static IntPtr[] LiveActors()
    {
        lock (_gate) return [.. _born.Where(Live)];
    }

    /// <summary>Is this still a live actor, rather than a pointer the last level freed?</summary>
    /// <remarks>
    /// The vtable AND the geom's backlink, which is the pair the Frida version trusts: freed memory
    /// often still holds the old vtable, the backlink rarely survives.
    /// </remarks>
    static bool Live(IntPtr zg)
    {
        if (!Plausible(zg) || !Mem.Readable(zg, GEOM + 4)) return false;
        try
        {
            if (*(uint*)zg != VT_ZFFACTOR) return false;
            var bg = (IntPtr)(*(uint*)(zg + GEOM));
            if (!Plausible(bg) || !Mem.Readable(bg + GEOM_BACKLINK, 4)) return false;
            return *(uint*)(bg + GEOM_BACKLINK) == (uint)(nint)zg;
        }
        catch { return false; }
    }

    static bool ActorPos(IntPtr zg, out float x, out float y, out float z)
    {
        x = y = z = 0;
        if (!Mem.Readable(zg + ACTOR_POS, 12)) return false;
        try
        {
            var p = (float*)(zg + ACTOR_POS);
            if (!float.IsFinite(p[0]) || !float.IsFinite(p[1]) || !float.IsFinite(p[2])) return false;
            x = p[0]; y = p[1]; z = p[2];
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// The actors that could be a body, preferring the Python runtime's authored player mesh.
    /// </summary>
    /// <remarks>
    /// ⚠ AN ACTOR AT THE ORIGIN IS NOT A BODY. A level builds character entities it never places
    /// (the villagers nothing instantiates), and handing those over meant phantoms were claimed and
    /// steered at 0,0,0 while the real samurai was never claimed — "still has samurai ai".
    /// <para>
    /// ⚠ BUT THEY MUST NOT BE JUDGED TOO EARLY EITHER: actors are caught as the level BUILDS, which
    /// is before the engine has positioned them, so every one reads 0,0,0 at that moment. Hence the
    /// settle delay before this answers at all.
    /// </para>
    /// </remarks>
    static List<IntPtr> Candidates()
    {
        var outv = new List<IntPtr>();
        List<IntPtr> born;
        lock (_gate)
        {
            if (_bornAt == 0 || Environment.TickCount64 - _bornAt < BODY_SETTLE_MS) return outv;
            born = [.. _born];
        }

        MiniNinjas.Overlay.Console.GameApi.WorldPos(out var mx, out _, out var mz);
        var near = new List<(IntPtr Zg, float D, bool Preferred)>();
        foreach (var zg in born)
        {
            if (!Live(zg)) continue;
            if (!ActorPos(zg, out var x, out var y, out var z)) continue;
            if (x == 0 && y == 0 && z == 0) continue;
            if (Math.Abs(x) < 1 && Math.Abs(z) < 1) continue;
            var bg = (IntPtr)(*(uint*)(zg + GEOM));
            if (!Mem.Readable(bg + GEOM_PRIM, 4)) continue;
            bool preferred = *(uint*)(bg + GEOM_PRIM) == 4779;
            var dx = x - mx; var dz = z - mz;
            near.Add((zg, dx * dx + dz * dz, preferred));
        }
        near.Sort((a, b) =>
        {
            var preferred = b.Preferred.CompareTo(a.Preferred);
            return preferred != 0 ? preferred : a.D.CompareTo(b.D);
        });
        foreach (var n in near) outv.Add(n.Zg);
        return outv;
    }

    // ── the AI script ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The script driving this actor, found by its own back-pointer.
    /// </summary>
    /// <remarks>
    /// ⚠ FOUND, NOT ASSUMED AT A FIXED OFFSET. The first attempt at this guessed the field and
    /// quieted the wrong object. A script points back at the actor it drives (+0x40), and two of
    /// its fields are booleans, which is the second check.
    /// </remarks>
    static IntPtr FindScript(IntPtr zg)
    {
        try
        {
            uint self = (uint)(nint)zg;
            for (int off = 4; off < 0x1200; off += 4)
            {
                if (!Mem.Readable(zg + off, 4)) continue;
                var v = (IntPtr)(*(uint*)(zg + off));
                if (!Plausible(v)) continue;
                if (!Mem.Readable(v + SCRIPT_BACKLINK, 4)) continue;
                if (*(uint*)(v + SCRIPT_BACKLINK) != self) continue;
                if (!Mem.Readable(v + SCRIPT_DISABLED, 2)) continue;
                byte d = *(byte*)(v + SCRIPT_DISABLED), c = *(byte*)(v + SCRIPT_DISABLED + 1);
                if (d > 1 || c > 1) continue;
                return v;
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    static IntPtr ScriptFor(Body b, long now)
    {
        if (b.Script != IntPtr.Zero || now - b.LastScriptSearchAt < 1000) return b.Script;
        b.LastScriptSearchAt = now;
        b.Script = FindScript(b.Actor);
        return b.Script;
    }

    /// <summary>
    /// Quiet a body: it cannot swing, it cannot die, and it cannot see you.
    /// </summary>
    /// <remarks>
    /// ⚠ THE SCRIPT IS LEFT RUNNING. <c>m_bDisabled</c> stops the attacking and also collapses the
    /// character, because the script is what keeps it posed — a disabled body is a shadow with
    /// nothing to draw. Blinding it instead leaves it posing itself: a soldier that cannot see
    /// cannot decide to come at you.
    /// <para>
    /// ⚠ ONLY THE SWITCHES AND THE TWO LONG RANGES. The modifier block interleaves small floats
    /// (0.05, 0.9, 0.575) with about fifteen booleans; a multiplier or a timestep of zero is how
    /// you divide by zero inside someone else's AI, so only bytes that read 0 or 1 are cleared.
    /// </para>
    /// </remarks>
    /// <summary>
    /// What kind of script drives this body, and whether a soldier's fields may be written to it.
    /// </summary>
    /// <remarks>
    /// This is Python's <c>__mpActorKind</c>: the RTTI name of the script's own vtable. Python uses
    /// it to spare villagers and animals ("a villager needs no calming, and breaks if calmed"); it
    /// is used here for that AND to decide whether the soldier field offsets apply at all, because
    /// the body is no longer guaranteed to be a samurai now that the class filter is Python's.
    /// </remarks>
    static void Classify(Body b)
    {
        if (b.KindKnown || b.Script == IntPtr.Zero) return;
        b.KindKnown = true;
        try
        {
            if (!Mem.Readable(b.Script, 4)) return;
            b.ScriptKind = Rtti.Name(*(uint*)b.Script);
        }
        catch { }

        var k = b.ScriptKind;
        bool peaceful = k.Contains("villager", StringComparison.OrdinalIgnoreCase)
                     || k.Contains("animal", StringComparison.OrdinalIgnoreCase);
        // ZSamurai derives from ZSoldier, and the fields written are theirs
        b.SoldierShaped = !peaceful
                       && (k.Contains("soldier", StringComparison.OrdinalIgnoreCase)
                           || k.Contains("samurai", StringComparison.OrdinalIgnoreCase));
        if (peaceful) b.Peaceful = true;

        Win32.Log($"mp bodies: body 0x{(nint)b.Actor:x} is driven by "
                  + (k.Length > 0 ? k : "a script of unknown class")
                  + (peaceful ? " — left alone (calming a villager breaks it)"
                     : b.SoldierShaped ? " — a soldier, so its fields can be written"
                     : " — NOT a soldier, so its fields are left alone (they would be other "
                       + "fields in this class). It keeps its AI; say so and I will target it."));
    }

    static void Quiet(Body b)
    {
        ScriptFor(b, Environment.TickCount64);
        if (b.Script == IntPtr.Zero) return;
        Classify(b);
        // ⚠ A SOLDIER'S FIELDS, ONLY INTO A SOLDIER. See Classify.
        if (!b.SoldierShaped) return;
        var sc = b.Script;
        bool first = !b.Quieted;
        try
        {
            if (Mem.Readable(sc + SCRIPT_CAN_ATTACK, 1)) *(byte*)(sc + SCRIPT_CAN_ATTACK) = 0;
            if (Mem.Readable(sc + SCRIPT_INVULNERABLE, 1)) *(byte*)(sc + SCRIPT_INVULNERABLE) = 1;
            if (Mem.Readable(sc + MODS_FROM, MODS_TO - MODS_FROM))
            {
                for (int o = MODS_FROM; o < MODS_TO; o++)
                {
                    byte cur = *(byte*)(sc + o);
                    if (cur is 0 or 1) *(byte*)(sc + o) = 0;      // a switch
                }
                *(float*)(sc + MODS_SIGHT_A) = 0f;
                *(float*)(sc + MODS_SIGHT_B) = 0f;
            }
            b.Quieted = true;
            if (first)
                Win32.Log($"mp bodies: body 0x{(nint)b.Actor:x} quieted (script 0x{(nint)sc:x}) — no swinging, cannot die, cannot see you");
        }
        catch { }
    }

    static void Hold(Body b, float x, float y, float z)
    {
        ScriptFor(b, Environment.TickCount64);
        if (b.Script == IntPtr.Zero || !Mem.Readable(b.Script + 0x158, 0x2c)) return;
        Classify(b);
        // ⚠ THE SAME OFFSETS, THE SAME RULE. Every field below is a ZSoldier or ZSamurai one.
        // Python only ever held bodies it had also classified as soldiers; writing these into a
        // villager's or an unknown script is what took the first player's game down the moment the
        // second one joined.
        if (!b.SoldierShaped) return;
        try
        {
            var sc = b.Script;
            *(byte*)(sc + 0x45) = 0;
            *(int*)(sc + 0x11c) = 0;
            *(byte*)(sc + 0x120) = 0;
            *(byte*)(sc + 0x170) = 0;
            *(float*)(sc + 0x174) = 1.0e9f;
            *(byte*)(sc + 0x119) = 1;
            *(byte*)(sc + 0x17c) = 0;
            *(uint*)(sc + 0x180) = 0;
            *(float*)(sc + 0x158) = x;
            *(float*)(sc + 0x15c) = y;
            *(float*)(sc + 0x160) = z;
        }
        catch { }
    }

    // ── calling the actor's own virtuals ─────────────────────────────────────────────────────

    /// <summary>Is this pointer inside ninja.exe's own image?</summary>
    /// <remarks>
    /// ⚠ THE SAFETY NET FOR CALLING BY SLOT ON A CLASS WHOSE VTABLE MAY BE SHORTER. The slot
    /// numbers come from the prototype and were proven against ZFFActor (415/415). On a class with
    /// fewer virtuals, slot 144 reads whatever follows the table -- and a heap or data word can
    /// easily look like a plausible pointer, which would then be CALLED. Requiring the target to
    /// lie inside the executable turns that from a native crash into a skipped call.
    /// </remarks>
    static bool InModule(IntPtr p)
    {
        try
        {
            var b = Mem.Base;
            if (b == 0) return false;
            if (_imageSize == 0)
            {
                // PE: e_lfanew at +0x3c, optional header at +0x18 from the signature,
                // SizeOfImage at +0x38 of the optional header.
                int lfa = *(int*)(b + 0x3c);
                _imageSize = *(uint*)(b + lfa + 0x18 + 0x38);
                if (_imageSize is 0 or > 0x10000000) _imageSize = 0x800000;
            }
            var off = (nint)p - b;
            return off > 0 && off < _imageSize;
        }
        catch { return false; }
    }

    static uint _imageSize;

    static IntPtr Slot(IntPtr zg, int slot)
    {
        try
        {
            var vt = (IntPtr)(*(uint*)zg);
            if (!Plausible(vt) || !Mem.Readable(vt + slot * 4, 4)) return IntPtr.Zero;
            var fn = (IntPtr)(*(uint*)(vt + slot * 4));
            return Plausible(fn) && InModule(fn) ? fn : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    static void CallVoidBool(IntPtr zg, int slot, bool on)
    {
        var fn = Slot(zg, slot);
        if (fn == IntPtr.Zero) return;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, int, void>)fn)(zg, on ? 1 : 0); } catch { }
    }

    static void CallVoidFloat(IntPtr zg, int slot, float v)
    {
        var fn = Slot(zg, slot);
        if (fn == IntPtr.Zero) return;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float, void>)fn)(zg, v); } catch { }
    }

    static float CallFloat(IntPtr zg, int slot)
    {
        var fn = Slot(zg, slot);
        if (fn == IntPtr.Zero) return 0;
        try { return ((delegate* unmanaged[Thiscall]<IntPtr, float>)fn)(zg); } catch { return 0; }
    }

    static int CallInt(IntPtr zg, int slot)
    {
        var fn = Slot(zg, slot);
        if (fn == IntPtr.Zero) return 0;
        try { return ((delegate* unmanaged[Thiscall]<IntPtr, int>)fn)(zg); } catch { return 0; }
    }

    static readonly float[] _pos = new float[3];
    static readonly float[] _dir = new float[3];

    /// <summary>
    /// Give the actor the same ordinary movement order used by the Python runtime.
    /// </summary>
    static int MoveToPosition(IntPtr zg, float x, float y, float z, float heading)
    {
        var fn = Slot(zg, SLOT_MOVE_TO_POSITION);
        if (fn == IntPtr.Zero) return -1;
        try
        {
            fixed (float* pos = _pos, dir = _dir)
            {
                pos[0] = x; pos[1] = y; pos[2] = z;
                var safeHeading = float.IsFinite(heading) ? heading : 0f;
                dir[0] = MathF.Sin(safeHeading); dir[1] = 0f; dir[2] = MathF.Cos(safeHeading);
                return ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, int>)fn)(zg, pos, dir);
            }
        }
        catch { return -1; }
    }

    static bool SnapToPosition(IntPtr zg, float x, float y, float z, float heading)
    {
        var fn = Slot(zg, SLOT_MOVE_TO_MAT_POS);
        if (fn == IntPtr.Zero)
        {
            Win32.Log("mp bodies: MoveToMatPos slot is unavailable");
            return false;
        }
        try
        {
            fixed (float* pos = _pos, dir = _dir)
            {
                pos[0] = x; pos[1] = y; pos[2] = z;
                var safeHeading = float.IsFinite(heading) ? heading : 0f;
                dir[0] = MathF.Sin(safeHeading); dir[1] = 0f; dir[2] = MathF.Cos(safeHeading);
                ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)fn)(zg, dir, pos);
            }
            ((delegate* unmanaged[Thiscall]<IntPtr, void>)Mem.Va(FN_CALC_CEN_SIZE))(zg);
            return true;
        }
        catch (Exception e)
        {
            Win32.Log($"mp bodies: MoveToMatPos snap failed: {e.Message}");
            return false;
        }
    }

    static void LogBodyStatus(Body b, int pid, float targetX, float targetY, float targetZ, long now)
    {
        if (now - b.LastStatusAt < 5000) return;
        b.LastStatusAt = now;
        try
        {
            if (!Live(b.Actor)) return;
            var geom = (IntPtr)(*(uint*)(b.Actor + GEOM));
            if (!Plausible(geom) || !Mem.Readable(b.Actor + ACTOR_POS, 12)
                || !Mem.Readable(geom + GEOM_POS, 0x2c)
                || !Mem.Readable(geom + GEOM_DRAW_ENTRY, 0x14)) return;
            var actor = (float*)(b.Actor + ACTOR_POS);
            var gp = (float*)(geom + GEOM_POS);
            var center = (float*)(geom + GEOM_CENTER);
            var script = b.Script;
            var culled = script != IntPtr.Zero && Mem.Readable(script + 0x45, 1)
                ? *(byte*)(script + 0x45) : (byte)255;
            float dx = targetX - actor[0], dy = targetY - actor[1], dz = targetZ - actor[2];
            Win32.Log($"mp bodies: player {pid} status actor="
                      + $"{actor[0]:0},{actor[1]:0},{actor[2]:0} target="
                      + $"{targetX:0},{targetY:0},{targetZ:0} gap={MathF.Sqrt(dx * dx + dy * dy + dz * dz):0} "
                      + $"geomPos={gp[0]:0},{gp[1]:0},{gp[2]:0} "
                      + $"center={center[0]:0},{center[1]:0},{center[2]:0} "
                      + $"radius={(*(float*)(geom + GEOM_RADIUS)):0.##} "
                      + $"draw={*(ushort*)(geom + GEOM_DRAW_ENTRY)} "
                      + $"room={*(ushort*)(geom + GEOM_ROOM_LIST)} "
                      + $"visible={CallInt(b.Actor, SLOT_IS_VISIBLE) & 0xFF} "
                      + $"control=0x{(*(uint*)(geom + GEOM_CONTROL)):x} "
                      + $"dyn=0x{(*(uint*)(geom + GEOM_DYN_ID)):x} "
                      + $"prim={(*(uint*)(geom + GEOM_PRIM))} culled={culled}");
        }
        catch (Exception e) { Win32.Log($"mp bodies: status read for player {pid} failed: {e.Message}"); }
    }

    static void PinHealth(Body b)
    {
        if (!b.HpPinned)
        {
            CallVoidFloat(b.Actor, SLOT_SET_MAX_HP, BODY_HP);
            b.HpPinned = true;
        }
        if (CallFloat(b.Actor, SLOT_GET_HP) < BODY_HP || CallInt(b.Actor, SLOT_IS_DEAD) != 0)
            CallVoidFloat(b.Actor, SLOT_SET_HP, BODY_HP);
    }

    static bool PropLive(IntPtr geom, uint prim)
    {
        if (!Plausible(geom) || !Mem.Readable(geom + GEOM_PRIM, 4)) return false;
        return *(uint*)(geom + GEOM_PRIM) == prim;
    }

    static (uint Prim, IntPtr Geom) FreeProp()
    {
        lock (_gate)
        {
            foreach (var configured in _bodyPrims)
            {
                var prim = (uint)configured;
                if (!_bodyGeoms.TryGetValue(prim, out var geoms)) continue;
                foreach (var geom in geoms)
                {
                    if (!PropLive(geom, prim) || _mine.Values.Any(b => b.PropGeom == geom)) continue;
                    return (prim, geom);
                }
            }
        }
        return (0, IntPtr.Zero);
    }

    static bool MoveProp(IntPtr geom, uint prim, float x, float y, float z)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)
            || !PropLive(geom, prim) || !Mem.Readable(geom + GEOM_POS, 12)) return false;

        var pos = (float*)(geom + GEOM_POS);
        if (Math.Abs(pos[0] - x) < 1 && Math.Abs(pos[1] - y) < 1 && Math.Abs(pos[2] - z) < 1)
            return true;
        pos[0] = x;
        pos[1] = y;
        pos[2] = z;
        return true;
    }

    // ── the tick ─────────────────────────────────────────────────────────────────────────────

    static long _nextTick;

    /// <summary>
    /// Claim a body for each other player and put it where they are.
    /// </summary>
    /// <remarks>
    /// ⚠ CALLED FROM THE FRAME TICK, and before any drawing check — a body that cannot be drawn
    /// still has to be moved, and a windowed copy whose overlay cannot draw is exactly the case
    /// that broke level loading for the same reason.
    /// <para>
    /// 50 ms, which is the rate snapshots arrive at. At 100 ms every second update was thrown away
    /// before the body had been told where to go.
    /// </para>
    /// </remarks>
    public static void Tick()
    {
        if (!_on || !MpClient.Running) return;
        var now = Environment.TickCount64;
        if (now < _nextTick) return;
        _nextTick = now + 50;

        try
        {
            var peers = MpClient.Peers();

            // nobody keeps a body they have left
            lock (_gate)
                foreach (var pid in _mine.Keys.ToList())
                    if (!peers.Any(p => p.Pid == pid))
                    {
                        Release(_mine[pid]);
                        _mine.Remove(pid);
                    }

            if (peers.Count == 0) return;
            bool useProps;
            lock (_gate) useProps = _bodyPrims.Count > 0;
            if (!useProps)
            {
                long levelChangedAt;
                lock (_gate) levelChangedAt = _levelChangedAt;
                if (levelChangedAt != 0 && now - levelChangedAt < BODY_SETTLE_MS) return;
            }

            List<IntPtr>? free = null;
            foreach (var peer in peers)
            {
                if (!peer.HasPos) continue;
                if (peer.X == 0 && peer.Y == 0 && peer.Z == 0) continue;
                if (!float.IsFinite(peer.X) || !float.IsFinite(peer.Y) || !float.IsFinite(peer.Z))
                    continue;

                Body? b;
                lock (_gate) _mine.TryGetValue(peer.Pid, out b);

                if (useProps)
                {
                    if (b is not null && !PropLive(b.PropGeom, b.PropPrim))
                    {
                        Win32.Log($"mp bodies: the prop for player {peer.Pid} is gone — looking for another");
                        lock (_gate) _mine.Remove(peer.Pid);
                        b = null;
                    }
                    if (b is null)
                    {
                        var pick = FreeProp();
                        if (pick.Geom == IntPtr.Zero)
                        {
                            ToldNoProp();
                            continue;
                        }
                        b = new Body { PropGeom = pick.Geom, PropPrim = pick.Prim };
                        lock (_gate) _mine[peer.Pid] = b;
                        Win32.Log($"mp bodies: player {peer.Pid} ({peer.Name}) gets prop prim "
                                  + $"{pick.Prim} (geom 0x{(nint)pick.Geom:x})");
                    }
                    if (MoveProp(b.PropGeom, b.PropPrim, peer.X, peer.Y, peer.Z))
                    {
                        b.X = peer.X; b.Y = peer.Y; b.Z = peer.Z;
                        if (!b.Told)
                        {
                            b.Told = true;
                            Win32.Log($"mp bodies: the prop for player {peer.Pid} is standing at "
                                      + $"{peer.X:0},{peer.Y:0},{peer.Z:0}");
                        }
                    }
                    continue;
                }

                // the actor may have been freed since it was claimed (killed, level reloaded)
                if (b is not null && !Live(b.Actor))
                {
                    Win32.Log($"mp bodies: the body for player {peer.Pid} is gone — looking for another");
                    lock (_gate) _mine.Remove(peer.Pid);
                    b = null;
                }

                if (b is null)
                {
                    // ⚠ ONE ACTOR PER PLAYER, and never one somebody else already has.
                    free ??= Candidates();
                    IntPtr pick = IntPtr.Zero;
                    lock (_gate)
                        foreach (var cand in free)
                        {
                            if (_mine.Values.Any(m => m.Actor == cand)) continue;
                            pick = cand;
                            break;
                        }
                    if (pick == IntPtr.Zero)
                    {
                        Told();
                        continue;
                    }
                    var bg = (IntPtr)(*(uint*)(pick + GEOM));
                    var prim = Mem.Readable(bg + GEOM_PRIM, 4) ? *(uint*)(bg + GEOM_PRIM) : 0;
                    // ⚠ PEACEFUL IS A PROPERTY OF THE SCRIPT, NOT OF THE MESH. Python marks a
                    // prim-4779 body peaceful because ITS body was a TENGU, and a tengu carries no
                    // ZSoldier at all -- there is nothing to calm. These bodies are ZSoldier
                    // samurai WEARING Hiro's mesh, so the mesh says nothing about whether the AI
                    // needs taking away: keyed on the prim they would never be calmed and would
                    // walk up and attack. Classify() decides it from the script's own class, which
                    // is the thing Python is really testing.
                    b = new Body { Actor = pick, AssignedAt = now };
                    lock (_gate) _mine[peer.Pid] = b;
                    Win32.Log($"mp bodies: player {peer.Pid} ({peer.Name}) is the body at "
                              + $"0x{(nint)pick:x} (prim {prim})");
                }

                Hold(b, peer.X, peer.Y, peer.Z);
                if (!b.Peaceful && now - b.AssignedAt >= 500
                    && (b.LastQuietAt == 0 || now - b.LastQuietAt >= 1000))
                {
                    b.LastQuietAt = now;
                    Quiet(b);
                }
                PinHealth(b);

                if (ActorPos(b.Actor, out var actorX, out var actorY, out var actorZ))
                {
                    float gapX = peer.X - actorX, gapY = peer.Y - actorY, gapZ = peer.Z - actorZ;
                    float gap = MathF.Sqrt(gapX * gapX + gapY * gapY + gapZ * gapZ);
                    float targetDx = peer.X - b.SnapX, targetDy = peer.Y - b.SnapY,
                        targetDz = peer.Z - b.SnapZ;
                    bool newSnapTarget = !b.HasSnapTarget
                        || targetDx * targetDx + targetDy * targetDy + targetDz * targetDz
                           > SNAP_DISTANCE * SNAP_DISTANCE;
                    if (newSnapTarget)
                    {
                        b.HasSnapTarget = true;
                        b.SnapX = peer.X;
                        b.SnapY = peer.Y;
                        b.SnapZ = peer.Z;
                        b.SnapAttempts = 0;
                    }

                    // Python prepares the script/health state before using slot 144 for a long
                    // discontinuity. A failed walk order is not a reason to beam a nearby actor.
                    // ⚠ NO ATTEMPT CAP. Python re-places whenever the gap is past MP_SNAP, and
                    // re-places anyway twice a second ("a body knocked aside by a hit has to be
                    // put back, and 'it is already where we want it' is exactly when nothing else
                    // would do that"). A cap of three meant a body that could not be moved spent
                    // its attempts and then stayed 15957 units away for the rest of the session.
                    if (gap > SNAP_DISTANCE
                        && (newSnapTarget || now - b.LastSnapAt >= 1000))
                    {
                        b.SnapAttempts++;
                        b.LastSnapAt = now;
                        bool snapped = SnapToPosition(b.Actor, peer.X, peer.Y, peer.Z, peer.Heading);
                        b.OrderX = peer.X;
                        b.OrderZ = peer.Z;
                        b.LastOrderAt = now;
                        b.HasOrder = true;
                        Win32.Log($"mp bodies: player {peer.Pid} {(snapped ? "snapped" : "could not snap")} "
                                  + $"across a {gap:0}-unit gap (attempt {b.SnapAttempts})");
                        LogBodyStatus(b, peer.Pid, peer.X, peer.Y, peer.Z, now);
                        continue;
                    }
                }

                // Ordinary snapshots use the same MoveToPosition order as Python. A nonzero
                // result is logged; large gaps are handled by the prepared snap path above.
                float dx = peer.X - b.OrderX, dz = peer.Z - b.OrderZ;
                bool moved = dx * dx + dz * dz > 25f;
                if ((!b.HasOrder || moved) && now - b.LastOrderAt >= 50)
                {
                    int result = MoveToPosition(b.Actor, peer.X, peer.Y, peer.Z, peer.Heading);
                    b.OrderX = peer.X;
                    b.OrderZ = peer.Z;
                    b.LastOrderAt = now;
                    b.HasOrder = true;
                    if (result != 0 && now - b.LastRejectedLogAt >= 5000)
                    {
                        b.LastRejectedLogAt = now;
                        Win32.Log($"mp bodies: MoveToPosition for player {peer.Pid} returned {result}");
                    }
                    if (!b.Told)
                    {
                        b.Told = true;
                        Win32.Log($"mp bodies: player {peer.Pid} move order targets "
                                  + $"{peer.X:0},{peer.Y:0},{peer.Z:0}");
                    }
                }
                LogBodyStatus(b, peer.Pid, peer.X, peer.Y, peer.Z, now);
            }
        }
        catch (Exception e) { Win32.Log("mp bodies: " + e.Message); }
    }

    static long _toldNone;

    /// <summary>Say once, and not often, that the level gave us nothing to use.</summary>
    static void Told()
    {
        var now = Environment.TickCount64;
        if (now - _toldNone < 10000) return;
        _toldNone = now;
        int born;
        lock (_gate) born = _born.Count;
        Win32.Log($"mp bodies: no spare actor for a body — the level built {born} verified "
                  + "ZFFActor candidate(s), none free and placed. A level needs a placed "
                  + "ZFFActor per player slot.");
    }

    static void ToldNoProp()
    {
        var now = Environment.TickCount64;
        if (now - _toldNone < 10000) return;
        _toldNone = now;
        lock (_gate)
        {
            int captured = _bodyGeoms.Values.Sum(geoms => geoms.Count);
            Win32.Log($"mp bodies: no configured body prop is available; prims "
                      + $"{string.Join(", ", _bodyPrims)}, captured {captured} matching geom(s)");
        }
    }

    /// <summary>Put a body back out of sight when its player has left.</summary>
    static void Release(Body b)
    {
        if (!Live(b.Actor)) return;
        CallVoidBool(b.Actor, SLOT_SET_VISIBLE, false);
        Win32.Log($"mp bodies: the body at 0x{(nint)b.Actor:x} is free again — its player left");
    }

    /// <summary>What the console's `bodies` command reports.</summary>
    public static string Describe()
    {
        int born, claimed, primCount, propCount;
        string prims;
        lock (_gate)
        {
            born = _born.Count;
            claimed = _mine.Count;
            primCount = _bodyPrims.Count;
            propCount = _bodyGeoms.Values.Sum(geoms => geoms.Count);
            prims = string.Join(", ", _bodyPrims);
        }
        if (!_on) return "bodies: the level watch is not installed";
        if (primCount > 0)
            return $"bodies: {primCount} configured body prim(s) [{prims}], "
                 + $"{propCount} matching geom(s) captured, {claimed} assigned";
        var cands = Candidates().Count;
        return $"bodies: {born} verified ZFFActor(s) built by the level, {cands} placed and usable, "
             + $"{claimed} standing in for a player";
    }
}
