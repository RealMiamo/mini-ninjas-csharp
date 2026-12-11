using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// The second player's own sword, sheath, head tie and cloth.
/// </summary>
/// <remarks>
/// A clone cannot be handed the player's items: one geom has one transform, so attaching the
/// player's sword to the body MOVES it off the player. Instead the engine is asked to DUPLICATE
/// each item's owning object, and the duplicate's own base geom is attached to our body with the
/// bone and transform the engine itself used — which is why those have to be captured as the level
/// attaches the player's items, rather than guessed.
/// <para>
/// ⚠ EVERY WARNING BELOW IS PAID FOR. The Frida version's notes record a crash for each one, and
/// they matter more here than there: a native access violation inside an engine routine is
/// catchable on Frida's thread and is NOT catchable in .NET — it takes the process.
/// </para>
/// <list type="bullet">
/// <item>An owner whose CLASS CANNOT BE NAMED is never duplicated. Measured: three such items
/// faulted twice each inside the engine's duplicate routines, every attempt abandoned halfway, and
/// the next pool sweep freed an object whose refcount was already negative — a double-free assert
/// at 0x437e56. "Those faults buy nothing: not one unidentified owner has ever returned a
/// duplicate."</item>
/// <item>The duplicate needs THE SAME TWO TREATMENTS THE BODY GETS: m_Status (+0x0e) == 5 and
/// control bit 0x400 clear. "a duplicate from slot 78/79 gets neither, and the first entry walk
/// that reaches one kills the game — which is the crash when the second player connects."</item>
/// <item>It is IDEMPOTENT by item name. A second pass duplicated everything again, the body's
/// twelve-slot attach table filled, attaches began returning false, and calling on into that
/// crashed.</item>
/// <item>Cloth is not a weapon: its owner reports <c>ZGROUP</c>/<c>ZCloth</c> and only slot 78
/// returns anything; weapons use slot 79. ⚠ And "an attach that returns true is not evidence that
/// the item is visible" — visibility follows the model VARIANT.</item>
/// </list>
/// <para>
/// ⚠ WHERE THIS IS STRICTER THAN THE PYTHON: it duplicates ONLY for an owner class it recognises,
/// and never falls back to a second slot. The JS tries 79 then 78 for a non-cloth owner, which can
/// fault on the first attempt; on Frida that is survivable and here it is not.
/// </para>
/// </remarks>
internal static unsafe class P2Items
{
    /// <summary>The engine's own "attach this geom to that bone of mine".</summary>
    /// <remarks>
    /// Watched, never called, to learn the bone and transform the engine uses for each of the
    /// player's items: thiscall(owner, geom, bone, mat3x3*, pos*).
    /// </remarks>
    const uint FN_ATTACH_WATCH = 0x527410;

    const int SLOT_ATTACH = 122;          // on the BODY: bool(geom, bone, mat*, pos*)
    const int SLOT_DETACH = 123;          // on the BODY: void(geom, bone)
    const int SLOT_DUP_ITEM = 79;         // ZGROUP::DuplicateInit — weapons
    const int SLOT_DUP_GROUP = 78;        // the one that returns anything for cloth

    const uint IDX_MGR = 0x883ff8;
    const int FACTORY_LOCK = 0x28;        // byte; asserts when non-zero
    const uint GATE = 0x883ffc;           // byte; asserts when non-zero

    const int O_GEOM = 0x04;
    const int O_STATUS = 0x0e;            // byte: the engine demands 5
    const int G_CTRL = 0x3c;
    const int G_PARENT = 0x50;
    const int G_RESOURCE = 0x60;          // the owning object
    const int G_PRIM = 0x68;
    const int G_NAME = 0x6c;              // -> a C string

    const uint CTRL_VALIDATOR_BAD = 0x400;
    const int O_ITEM_STATE = 0x50;         // ZItem::m_lCurrentState (ITEMSTATE bits)
    const int IS_NORMAL = 1, IS_HIDE = 2;
    const int SLOT_SET_STATE = 99;         // ZItemWeapon::SetState(ITEMSTATE, CCom*) -> bool
    const uint SET_STATE_WEAPON = 0x51f030; // retail, disassembled: the only one this calls
    const int MAX_CAPTURED = 48;

    /// <summary>One of the player's items, as the engine attached it.</summary>
    sealed class Attach
    {
        public string Name = "";
        public IntPtr Geom;
        public uint Bone, Prim, OwnerModel;
        public readonly float[] Mat = new float[9];
        public readonly float[] Pos = new float[3];
    }

    static readonly object _gate = new();
    static readonly Dictionary<string, Attach> _mine = [];

    /// <summary>
    /// Each item's transform PER BONE, because the sword lives on two.
    /// </summary>
    /// <remarks>
    /// ⚠ KEYED BY NAME AND BONE. Keyed by name alone, the second attach of the same sword is
    /// dropped as a duplicate, so only the bone the level happened to load in is ever known — and
    /// then the clone can never be told whether the sword is drawn or stowed.
    /// </remarks>
    static readonly Dictionary<string, Dictionary<uint, Attach>> _byBone = [];

    /// <summary>Which bone the player's sword is on right now: 31 the hand, 34 the back.</summary>
    static uint _playerSwordBone;

    const string SWORD = "Sword_Hiro_01";
    const uint BONE_HAND = 31, BONE_BACK = 34;

    public static uint PlayerSwordBone() => _playerSwordBone;
    static bool _on;

    public static void Install()
    {
        try
        {
            _on = CtxHook.Attach(Mem.Va(FN_ATTACH_WATCH),
                                 (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnAttach);
            Win32.Log(_on
                ? "p2 items: watching how the engine attaches the player's items"
                : "p2 items: could not watch the attach call — the body will carry nothing");
        }
        catch (Exception e) { Win32.Log("p2 items: " + e.Message); }
    }

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;
    static uint U32(IntPtr at) => Mem.Readable(at, 4) ? *(uint*)at : 0;
    static void W32(IntPtr at, uint v) { if (Mem.Readable(at, 4)) *(uint*)at = v; }

    /// <summary>
    /// The engine has attached something to somebody: if it is the PLAYER, remember how.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PLAYER GETS ITS OWN BUDGET. A single shared cap filled with samurai weapons and
    /// dropped Hiro's own sword and hat — "a cap that drops the thing you are looking for reads as
    /// an answer".
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnAttach(Regs* r)
    {
        try
        {
            var self = (IntPtr)r->Ecx;
            var pb = P2Body.PlayerBodyPublic();
            if (pb == IntPtr.Zero || self != pb) return;          // only the player's own items

            var geom = *(IntPtr*)CtxHook.Arg(r, 1);
            uint bone = *(uint*)CtxHook.Arg(r, 2);
            var mat = *(IntPtr*)CtxHook.Arg(r, 3);
            var pos = *(IntPtr*)CtxHook.Arg(r, 4);
            if (!Plausible(geom)) return;

            string name = "";
            var np = (IntPtr)U32(geom + G_NAME);
            if (Plausible(np) && Mem.Readable(np, 2))
            {
                var p = (byte*)np;
                int n = 0;
                while (n < 63 && p[n] != 0) n++;
                if (n > 0) name = new string((sbyte*)p, 0, n);
            }
            if (name.Length == 0) return;                         // nothing to key it by

            lock (_gate)
            {
                // the sword moves between the hand and the back; remember where it is now
                if (name == SWORD && (bone == BONE_HAND || bone == BONE_BACK)) _playerSwordBone = bone;

                bool haveThisBone = _byBone.TryGetValue(name, out var bb) && bb.ContainsKey(bone);
                if (haveThisBone) return;
                if (!_mine.ContainsKey(name) && _mine.Count >= MAX_CAPTURED) return;

                var a = new Attach { Name = name, Geom = geom, Bone = bone, Prim = U32(geom + G_PRIM) };
                // which ninja it belongs to: the player's model at the moment it was attached.
                // Without it every body was handed every item and Hiro's clone carried Futo's hammer.
                var pg = (IntPtr)U32(pb + O_GEOM);
                a.OwnerModel = Plausible(pg) ? U32(pg + G_PRIM) : 0;
                if (Plausible(mat) && Mem.Readable(mat, 36))
                    for (int i = 0; i < 9; i++) a.Mat[i] = ((float*)mat)[i];
                if (Plausible(pos) && Mem.Readable(pos, 12))
                    for (int i = 0; i < 3; i++) a.Pos[i] = ((float*)pos)[i];
                if (!_byBone.TryGetValue(name, out var slotsFor)) _byBone[name] = slotsFor = [];
                slotsFor[bone] = a;
                _mine.TryAdd(name, a);          // the first bone seen is the one it is given on
                Win32.Log($"p2 items: captured \"{name}\" (bone {bone}, prim {a.Prim}, model {a.OwnerModel})");
                Remember(a);
            }
        }
        catch { }
    }

    /// <summary>
    /// What each body owns: the duplicate object and geom we made for it, by item name.
    /// </summary>
    /// <remarks>
    /// ⚠ KEPT, NOT REMADE. Duplicating again on every ninja change exhausts the engine's pool —
    /// "after a handful, p2 build and slot 78/79 both began asserting" — so a retired body releases
    /// its duplicates and the next one re-attaches the same ones.
    /// </remarks>
    sealed class Owned
    {
        public IntPtr Dup, Geom; public uint Bone; public string Name = "";
        /// <summary>Which sword transform version it was attached with (see LearnLiveSword).</summary>
        public int XfVer;
        /// <summary>Its own attach transform when the captured one is not it (a cloth PIECE).</summary>
        public Attach? Use;
        /// <summary>The group's captured attach, which <see cref="Use"/> was composed from.</summary>
        public Attach? Group;
        /// <summary>The piece's own rotation inside the group (m_mMat), for the `tie` variants.</summary>
        public float[]? PieceMat, PiecePos;
        /// <summary>The cloth PIECE copy inside the group copy <see cref="Geom"/> (it holds the draw entry).</summary>
        public IntPtr Child;
    }

    const int CLOTH_BODY = 0xb8;                 // ZCloth -> the ZLNKOBJ body it hangs off
    const uint VT_BODY = 0x77c124;               // ZLNKOBJ

    /// <summary>
    /// Make the cloth copy simulate on the REMOTE body (head tie swing / gravity).
    /// </summary>
    /// <remarks>
    /// ⚠ The cloth's draw entry steps the simulation every frame (0x4bea50: 0x584180 / 0x5832d0 on
    /// entry+0xc0) and reads [cloth+0xb8] -- set by its setup (0x583620) to the ZLNKOBJ found under
    /// the PLAYER ([[0x86382c]+0xa2c]) -- for the body's transform. A duplicate of the player's cloth
    /// carries the player's body there (or nothing), so it never moved with the other player.
    /// Written only when the source's field is a ZLNKOBJ, which is what proves the offset.
    /// </remarks>
    static void BindClothToBody(Attach a, IntPtr pieceGeom, IntPtr body)
    {
        try
        {
            var copy = (IntPtr)U32(pieceGeom + G_RESOURCE);
            IntPtr srcPiece = IntPtr.Zero;
            foreach (int off in (int[])[0x40, 0x3c])
            {
                var p = (IntPtr)U32((IntPtr)U32(a.Geom + G_RESOURCE) + off);
                if (Plausible(p) && U32(p + 0x68) != 0) { srcPiece = p; break; }
            }
            var src = Plausible(srcPiece) ? (IntPtr)U32(srcPiece + G_RESOURCE) : IntPtr.Zero;
            if (!Plausible(copy) || !Plausible(src) || !Mem.Readable(copy + CLOTH_BODY, 4)) return;

            // ⚠ THE SIMULATION GATE: the step 0x584180 returns at once unless +0x78 and +0x3c are set,
            // and the duplicate call copies the cloth's mesh, not the simulation its ClassInit builds.
            string Gate(IntPtr c) => $"+0x3c 0x{U32(c + 0x3c):x} +0x70 0x{U32(c + 0x70):x} +0x78 {U32(c + 0x78)} +0x94 0x{U32(c + 0x94):x}";
            Win32.Log($"p2 items: \"{a.Name}\" cloth sim gate: player's {Gate(src)}  |  ours {Gate(copy)}");
            // ⚠ NOT ClassInit: it CRASHED BOTH COPIES (dumps 42808/29876, 22:23) at 0x583654 --
            // `cmp byte [[cloth+0xec]],1` with +0xec = 0 on the copy. The duplicate carries the mesh but
            // not the cloth's settings/constraint data (+0xec, +0x7c/+0x80, +0x98...), which come from
            // the level file at load. Read-only for now: every field that differs, to see what is missing.
            var diff = new System.Text.StringBuilder();
            for (int off = 0x40; off < 0x100; off += 4)
            {
                if (!Mem.Readable(src + off, 4) || !Mem.Readable(copy + off, 4)) break;
                uint sv = U32(src + off), cv = U32(copy + off);
                if (sv != cv) diff.Append($" +0x{off:x}:0x{sv:x}/0x{cv:x}");
            }
            Win32.Log($"p2 items: \"{a.Name}\" cloth fields player/ours (only differing):{diff}");
            if (U32(copy + 0x78) == 0 && U32(src + 0x78) != 0) GiveClothItsOwnData(a.Name, src, copy);

            uint srcBody = U32(src + CLOTH_BODY), copyBody = U32(copy + CLOTH_BODY);
            string srcCls = Plausible((IntPtr)srcBody) ? Rtti.Name(U32((IntPtr)srcBody)) : "";
            string ourCls = Rtti.Name(U32(body));
            bool srcIsBody = srcCls is "ZLNKOBJ" or "ZCHAROBJ";
            Win32.Log($"p2 items: \"{a.Name}\" cloth body: player's cloth +0xb8=0x{srcBody:x} ({(srcCls.Length > 0 ? srcCls : "?")}), our body is {ourCls}, "
                      + $"our copy +0xb8=0x{copyBody:x}, our body 0x{(nint)body:x}; +0xb0 0x{U32(src + 0xb0):x}/0x{U32(copy + 0xb0):x} "
                      + $"+0xb4 0x{U32(src + 0xb4):x}/0x{U32(copy + 0xb4):x}");
            // proto: +0xb8 is m_pLnkObj (a ZLNKOBJ*) -- the field is named, so the source's class only informs
            if (srcBody == 0 || ourCls is not ("ZLNKOBJ" or "ZCHAROBJ")) return;
            W32(copy + CLOTH_BODY, (uint)(nint)body);
            Win32.Log($"p2 items: \"{a.Name}\" cloth copy now simulates on the remote body (+0xb8 0x{copyBody:x} -> 0x{(nint)body:x})");
        }
        catch (Exception e) { Win32.Log("p2 items: cloth bind: " + e.Message); }
    }

    static readonly Dictionary<string, string> _watchWas = [];
    static int _watchLines;

    /// <summary>
    /// READ-ONLY: log the player's OWN sword and holster whenever anything about them changes.
    /// </summary>
    /// <remarks>
    /// The author: "when Hiro puts the sword into the holster parts of it get removed to fit" -- and on one
    /// screen the remote sword sticks out of its holster. The copy is only ever MOVED between bones,
    /// so whatever the engine hides on a sheathe is not mirrored. This records exactly what changes
    /// (item state +0x50, base control word, every piece's control word and prim) on the player.
    /// </remarks>
    public static void WatchPlayerSword()
    {
        if (_watchLines >= 80) return;
        try
        {
            foreach (var name in (string[])[SWORD, "SwordSheath_Hiro_01"])
            {
                Attach? any = null;
                lock (_gate)
                    if (_byBone.TryGetValue(name, out var bb)) any = bb.Values.FirstOrDefault(v => Plausible(v.Geom));
                if (any is null) continue;
                var owner = (IntPtr)U32(any.Geom + G_RESOURCE);
                if (!Plausible(owner)) continue;
                var sb = new System.Text.StringBuilder();
                sb.Append($"state {U32(owner + 0x50)} base 0x{U32(any.Geom + G_CTRL):x}");
                var seen = new HashSet<uint>();
                foreach (int off in (int[])[0x3c, 0x40])
                {
                    var p = (IntPtr)U32(owner + off);
                    if (!Plausible(p) || !seen.Add((uint)(nint)p)) continue;
                    sb.Append($" piece prim {U32(p + 0x68)} ctl 0x{U32(p + G_CTRL):x} draw {(Mem.Readable(p + 0x58, 2) ? *(ushort*)(p + 0x58) : 0)}");
                }
                string now = sb.ToString();
                if (_watchWas.TryGetValue(name, out var was) && was == now) continue;
                _watchWas[name] = now;
                _watchLines++;
                Win32.Log($"p2 swordwatch: player \"{name}\" (sword bone {_playerSwordBone}): {now}");
            }
        }
        catch { }
    }

    /// <summary>ZCloth copies given data by <see cref="GiveClothItsOwnData"/> -- cleared before the scene is deleted.</summary>
    static readonly List<IntPtr> _clothCopies = [];

    /// <summary>
    /// Give a ZCloth copy the simulation data the duplicate call never copies.
    /// </summary>
    /// <remarks>
    /// Proto ZCloth (0xf0): +0x40..+0x7c settings + counts (m_fGravity +0x50, m_lNrParticles +0x78,
    /// m_lNrConstraints +0x7c); every array (+0x80 constraints, +0x84 copy list, +0x8c particles,
    /// +0x90/+0x94 positions, +0x98 inv mass, +0x9c prim index, +0xa4 triangles, +0xbc active time)
    /// lives in ONE block, +0xec m_pDataBlockPtr; +0xac boxes and +0xcc/+0xd0 collision planes are
    /// separate; +0xb0 m_rPlayer, +0xb4 m_pPlayer, +0xb8 m_pLnkObj. The duplicate leaves all of it 0,
    /// so the step 0x584180 returns at once ([+0x78] == 0) and ClassInit dies on [+0xec] == 0.
    /// <para>
    /// The copy gets its OWN data block (a copy of the player's, every pointer into it rebased), so
    /// simulating it never moves the player's cloth; boxes and planes are shared read-only setup.
    /// ⚠ We allocated the block, so the game must never free it: <see cref="ForgetClothData"/>
    /// zeroes these fields before the scene teardown deletes the copy.
    /// </para>
    /// </remarks>
    static void GiveClothItsOwnData(string name, IntPtr src, IntPtr copy)
    {
        var block = (IntPtr)U32(src + 0xec);
        if (!Plausible(block)) { Win32.Log($"p2 items: \"{name}\" player's cloth has no data block"); return; }
        int[] inBlock = [0x80, 0x84, 0x8c, 0x90, 0x94, 0x98, 0x9c, 0xa4, 0xbc, 0xec];
        uint start = (uint)(nint)block, last = start;
        foreach (int o in inBlock)
        {
            uint v = U32(src + o);
            if (v >= start && v < start + 0x10000 && v > last) last = v;
        }
        uint particles = U32(src + 0x78);
        int size = (int)(last - start) + (int)Math.Min(particles, 4096u) * 16 + 0x40;   // the last array + slack
        if (!Mem.Readable(block, size)) { Win32.Log($"p2 items: \"{name}\" cloth data block 0x{start:x}+0x{size:x} not readable"); return; }
        var mine = Mem.Alloc(size);
        if (mine == IntPtr.Zero) return;
        Buffer.MemoryCopy((void*)block, (void*)mine, size, size);
        uint end = start + (uint)size, delta = (uint)(nint)mine - start;
        int rebasedInside = 0;
        for (int i = 0; i + 4 <= size; i += 4)
        {
            uint v = *(uint*)(mine + i);
            if (v >= start && v < end) { *(uint*)(mine + i) = v + delta; rebasedInside++; }
        }
        // settings, counts, the shared read-only setup, old position/velocity: as the player's
        for (int o = 0x40; o < 0xec; o += 4) W32(copy + o, U32(src + o));
        foreach (int o in inBlock)
        {
            uint v = U32(src + o);
            W32(copy + o, v >= start && v < end ? v + delta : v);
        }
        lock (_gate) _clothCopies.Add(copy);
        Win32.Log($"p2 items: \"{name}\" cloth copy got its own data: block 0x{start:x}+0x{size:x} -> 0x{(nint)mine:x} "
                  + $"({rebasedInside} pointer(s) inside rebased), {particles} particles, {U32(copy + 0x7c)} constraints, "
                  + $"gravity {BitConverter.UInt32BitsToSingle(U32(copy + 0x50))}");
    }

    /// <summary>The scene is going: our cloth copies must not let the game free what we allocated.</summary>
    public static void ForgetClothData()
    {
        List<IntPtr> all;
        lock (_gate) { all = [.. _clothCopies]; _clothCopies.Clear(); }
        foreach (var c in all)
        {
            try
            {
                if (!Mem.Readable(c + 0x40, 0xb0)) continue;
                foreach (int o in (int[])[0x78, 0x7c, 0x80, 0x84, 0x88, 0x8c, 0x90, 0x94, 0x98, 0x9c, 0xa0, 0xa4,
                                          0xa8, 0xac, 0xb4, 0xb8, 0xbc, 0xc4, 0xc8, 0xcc, 0xd0, 0xec])
                    W32(c + o, 0);
            }
            catch { }
        }
        if (all.Count > 0) Win32.Log($"p2 items: cleared the simulation data of {all.Count} cloth copy(ies) before the scene goes");
    }

    const uint FN_ZGROUP_DUPLICATE = 0x4fc8c0;   // ZGROUP slot 78
    const uint FN_ZGROUP_ATTACH_GEOM = 0x4fd270; // ZGROUP slot 93: AttachGeom(ZBaseGeom*, bool)
    const uint FN_SET_MAT_POS = 0x4f9500;        // slot 31 on ZGROUP and ZCloth alike
    const int SLOT_GROUP_ATTACH_GEOM = 93, SLOT_MAT_POS = 31;

    /// <summary>
    /// THE PYTHON LAYOUT: the cloth GROUP copy on the bone, with the piece copy inside it.
    /// </summary>
    /// <remarks>
    /// ⚠ Python duplicated the group and the engine placed the piece inside it -- the same layout as
    /// the player's own (group on bone 7/34, piece a child at its local m_mMat/m_vPos). Our group copy
    /// comes out EMPTY, and placing the bare piece ourselves was right in position but never in
    /// rotation. So rebuild the hierarchy and let the engine compose it: piece back at its local
    /// transform (SetMatPos, slot 31), then into the group copy (ZGROUP::AttachGeom, slot 93).
    /// Every call is checked against the exact retail function first; null on any doubt.
    /// </remarks>
    static IntPtr GroupCopyWithPiece(IntPtr room, IntPtr groupOwner, IntPtr pieceDup, IntPtr pieceGeom,
                                     float[] mat, float[] pos, string name, out IntPtr groupDup)
    {
        groupDup = IntPtr.Zero;
        var vt = (IntPtr)U32(groupOwner);
        var dupFn = U32(vt + SLOT_DUP_GROUP * 4);
        if (dupFn != FN_ZGROUP_DUPLICATE) { Win32.Log($"p2 items: \"{name}\" group slot 78 is 0x{dupFn:x} -- no group copy"); return IntPtr.Zero; }
        var nm = Mem.AllocAnsi("P2G" + name);
        var gd = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, IntPtr>)(IntPtr)dupFn)
                 (groupOwner, room, IdentityMat(), _posBuf, nm, 1);
        if (!Plausible(gd)) { Win32.Log($"p2 items: \"{name}\" group copy returned null"); return IntPtr.Zero; }
        var gg = (IntPtr)U32(gd + O_GEOM);
        if (!Plausible(gg)) return IntPtr.Zero;
        if (Mem.Readable(gd + O_STATUS, 1) && *(byte*)(gd + O_STATUS) != 5) *(byte*)(gd + O_STATUS) = 5;
        uint gw = U32(gg + G_CTRL);
        if ((gw & CTRL_VALIDATOR_BAD) != 0) W32(gg + G_CTRL, gw & ~CTRL_VALIDATOR_BAD);

        var mpFn = U32((IntPtr)U32(pieceDup) + SLOT_MAT_POS * 4);
        var atFn = U32((IntPtr)U32(gd) + SLOT_GROUP_ATTACH_GEOM * 4);
        if (mpFn != FN_SET_MAT_POS || atFn != FN_ZGROUP_ATTACH_GEOM)
        {
            Win32.Log($"p2 items: \"{name}\" SetMatPos 0x{mpFn:x} / AttachGeom 0x{atFn:x} are not the known functions -- not nesting");
            return IntPtr.Zero;
        }
        fixed (float* m = mat, p = pos)
            ((delegate* unmanaged[Thiscall]<IntPtr, float*, float*, void>)(IntPtr)mpFn)(pieceDup, m, p);
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, byte, void>)(IntPtr)atFn)(gd, pieceGeom, 1);
        Win32.Log($"p2 items: \"{name}\" nested the piece copy 0x{(nint)pieceGeom:x} into the group copy 0x{(nint)gg:x} "
                  + $"(piece parent now 0x{U32(pieceGeom + 0x50):x}); group copy {Pieces(gd)}");
        groupDup = gd;
        return gg;
    }

    /// <summary>`tie` -- how a cloth PIECE copy is put on its bone; switchable live to find the right one.</summary>
    /// ⚠ DEFAULT "flip". The author: `compose` = right place, wrong rotation. The engine's 3x3 is stored
    /// COLUMN-major and a chain composes CHILD-FIRST (see the prop-orientation finding), which on the
    /// stored arrays is Mg*Mp -- exactly `flip` -- and puts the position at Mg*pp + pg.
    static string _tieMode = "flip";

    /// <summary>`tie rot` -- an extra rotation the author dials in live; applied on top of the mode's.</summary>
    static float[] _tieExtra = [1, 0, 0, 0, 1, 0, 0, 0, 1];
    static float _tieX, _tieY, _tieZ;
    static readonly float[] _tieMove = new float[3];   // `tie move` -- position offset on the bone

    static float[] Mul(float[] a, float[] b)
    {
        var r = new float[9];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        return r;
    }

    static float[] AxisRot(char axis, float deg)
    {
        float c = MathF.Cos(deg * MathF.PI / 180f), s = MathF.Sin(deg * MathF.PI / 180f);
        return axis switch
        {
            'x' => [1, 0, 0, 0, c, s, 0, -s, c],
            'y' => [c, 0, -s, 0, 1, 0, s, 0, c],
            _ => [c, s, 0, -s, c, 0, 0, 0, 1],
        };
    }

    static Attach TieTransform(Owned o)
    {
        var t = TieBase(o);
        if (_tieX == 0 && _tieY == 0 && _tieZ == 0 && _tieMove[0] == 0 && _tieMove[1] == 0 && _tieMove[2] == 0) return t;
        var r = new Attach { Name = t.Name, Geom = t.Geom, Bone = t.Bone };
        Array.Copy(Mul(_tieExtra, t.Mat), r.Mat, 9);     // turned in the piece's own frame
        for (int i = 0; i < 3; i++) r.Pos[i] = t.Pos[i] + _tieMove[i];   // `tie move`, in the bone's frame
        return r;
    }

    static Attach TieBase(Owned o)
    {
        var g = o.Group!;
        switch (_tieMode)
        {
            case "group": return g;
            case "identity":
            {
                var r = new Attach { Name = g.Name, Geom = g.Geom, Bone = g.Bone };
                r.Mat[0] = r.Mat[4] = r.Mat[8] = 1f;
                return r;
            }
            case "rotgroup" or "rotgroupt" or "rotpiece" or "rotnone":
            {
                // the right POSITION (the author: compose/flip both place it right), one rotation only
                var r = new Attach { Name = g.Name, Geom = g.Geom, Bone = g.Bone };
                float[] m = _tieMode switch
                {
                    "rotgroup" => g.Mat,
                    "rotgroupt" => Transpose(g.Mat),
                    "rotpiece" => o.PieceMat!,
                    _ => [1, 0, 0, 0, 1, 0, 0, 0, 1],
                };
                Array.Copy(m, r.Mat, 9);
                Array.Copy(o.Use!.Pos, r.Pos, 3);
                return r;
            }
            case "flip" or "flipt" or "composet":
            {
                // ⚠ SAME POSITION, OTHER ROTATION. The author (2026-11-20): `compose` puts the head tie in the
                // right place but turned wrong -- and the multiplication order changes the position by
                // < 0.02, so only the ROTATION is in question. These keep compose's position.
                float[] mp = o.PieceMat!, mg = g.Mat;
                if (_tieMode is "flipt" or "composet") mp = Transpose(mp);
                var r = new Attach { Name = g.Name, Geom = g.Geom, Bone = g.Bone };
                bool groupFirst = _tieMode is "flip" or "flipt";     // M = Mg*Mp instead of Mp*Mg
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                    {
                        float s = 0f;
                        for (int k = 0; k < 3; k++)
                            s += groupFirst ? mg[i * 3 + k] * mp[k * 3 + j] : mp[i * 3 + k] * mg[k * 3 + j];
                        r.Mat[i * 3 + j] = s;
                    }
                Array.Copy(o.Use!.Pos, r.Pos, 3);
                if (groupFirst && o.PiecePos is not null)
                {
                    // column-major: the piece's offset turned by the group's rotation, Mg*pp + pg
                    for (int j = 0; j < 3; j++)
                    {
                        float s = g.Pos[j];
                        for (int k = 0; k < 3; k++) s += mg[j * 3 + k] * o.PiecePos[k];
                        r.Pos[j] = s;
                    }
                }
                return r;
            }
            default: return o.Use!;
        }
    }

    static float[] Transpose(float[] m) => [m[0], m[3], m[6], m[1], m[4], m[7], m[2], m[5], m[8]];

    /// <summary>
    /// `tie compose|group|identity` -- re-attach every cloth piece copy with that transform, live.
    /// compose = group-on-bone x piece-in-group (the default); group = the group's own attach;
    /// identity = on the bone with no offset (what a SKINNED mesh would want).
    /// </summary>
    public static string SetTie(string mode)
    {
        mode = mode.ToLowerInvariant();
        if (mode.StartsWith("move"))
        {
            var q = mode.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (q.Length >= 2 && q[1] == "reset") { _tieMove[0] = _tieMove[1] = _tieMove[2] = 0; }
            else if (q.Length >= 3 && q[1] is "x" or "y" or "z"
                     && float.TryParse(q[2], System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out var by))
                _tieMove[q[1][0] - 'x'] += by;
            else return "tie move: `tie move y 5` (axis x/y/z, any amount, adds up) or `tie move reset`";
            int km = ReattachTies();
            string at = $"x {_tieMove[0]:0.#} / y {_tieMove[1]:0.#} / z {_tieMove[2]:0.#}";
            Win32.Log($"p2 items: tie moved by {at}, turned x {_tieX:0} y {_tieY:0} z {_tieZ:0}, mode {_tieMode}, {km} re-attached");
            return $"tie: moved {at}, turned x {_tieX:0} / y {_tieY:0} / z {_tieZ:0} on '{_tieMode}' -- tell Claude these when it is right.";
        }
        if (mode.StartsWith("rot"))
        {
            var p = mode.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 2 && p[1] == "reset")
            {
                _tieExtra = [1, 0, 0, 0, 1, 0, 0, 0, 1]; _tieX = _tieY = _tieZ = 0;
            }
            else if (p.Length >= 3 && p[1] is "x" or "y" or "z"
                     && float.TryParse(p[2], System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out var deg))
            {
                _tieExtra = Mul(AxisRot(p[1][0], deg), _tieExtra);
                if (p[1] == "x") _tieX += deg; else if (p[1] == "y") _tieY += deg; else _tieZ += deg;
            }
            else if (!(p.Length >= 3 && p[1] is "x" or "y" or "z"))
            {
                // fall through to the mode list below for `rotgroup` etc.
                goto modes;
            }
            else return "tie rot: `tie rot x 90` (any axis x/y/z, any degrees, adds up) or `tie rot reset`";
            int k = ReattachTies();
            string turns = $"x {_tieX:0} / y {_tieY:0} / z {_tieZ:0} degrees (in that order of typing)";
            Win32.Log($"p2 items: tie extra rotation now {turns}, matrix [{string.Join(",", _tieExtra.Select(v => v.ToString("0.####")))}], "
                      + $"mode {_tieMode}, {k} re-attached");
            return $"tie: extra turn {turns} on '{_tieMode}' -- {k} piece(s). Tell Claude these numbers when it looks right.";
        }
    modes:
        if (mode == "next")
        {
            // ⚠ position is right in compose/flip (the author) -- the cycle is rotations at that position
            string[] order = ["flip", "flipt", "composet", "rotgroup", "rotgroupt", "rotpiece", "rotnone", "compose"];
            int at = Array.IndexOf(order, _tieMode);
            mode = order[(at + 1) % order.Length];
        }
        if (mode is not ("compose" or "group" or "identity" or "flip" or "flipt" or "composet"
                         or "rotgroup" or "rotgroupt" or "rotpiece" or "rotnone"))
            return $"tie: now '{_tieMode}'. Rotations: `tie compose` `tie flip` `tie flipt` `tie composet`; also `tie group`, `tie identity`.";
        _tieMode = mode;
        int n = ReattachTies();
        Win32.Log($"p2 items: tie mode -> {mode}, {n} cloth piece(s) re-attached");
        return $"tie: '{mode}' -- {n} cloth piece(s) re-attached. `tie next` for the next one, `tie rot y 90` to turn it.";
    }

    /// <summary>Detach and re-attach every cloth piece copy with the current `tie` transform.</summary>
    static int ReattachTies()
    {
        int n = 0;
        List<(IntPtr Body, Owned O)> all;
        lock (_gate)
        {
            all = [];
            foreach (var kv in _owned)
                foreach (var o in kv.Value.Values)
                    if (o.Use is not null && o.Group is not null) all.Add((kv.Key, o));
        }
        foreach (var (body, o) in all)
        {
            try
            {
                if (!Plausible(body) || !Plausible(o.Geom)) continue;
                var det = (IntPtr)U32((IntPtr)U32(body) + SLOT_DETACH * 4);
                if (!Plausible(det)) continue;
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint, void>)det)(body, o.Geom, o.Bone);
                if (AttachTo(body, o.Geom, TieTransform(o))) n++;
            }
            catch { }
        }
        return n;
    }

    /// <summary>
    /// bone &lt;- group &lt;- piece: the group's captured attach composed with the piece's local
    /// transform in the group (ZBaseGeom m_mMat +0x00, m_vPos +0x24). Row vectors, as D3D:
    /// M = Mp*Mg, p = pp*Mg + pg.
    /// </summary>
    static Attach Compose(Attach g, float[] mp, float[] pp)
    {
        var r = new Attach { Name = g.Name, Geom = g.Geom, Bone = g.Bone, Prim = g.Prim, OwnerModel = g.OwnerModel };
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                float s = 0f;
                for (int k = 0; k < 3; k++) s += mp[i * 3 + k] * g.Mat[k * 3 + j];
                r.Mat[i * 3 + j] = s;
            }
        for (int j = 0; j < 3; j++)
        {
            float s = g.Pos[j];
            for (int k = 0; k < 3; k++) s += pp[k] * g.Mat[k * 3 + j];
            r.Pos[j] = s;
        }
        return r;
    }

    static readonly Dictionary<IntPtr, Dictionary<string, Owned>> _owned = [];
    static readonly Dictionary<string, Owned> _spare = [];

    /// <summary>
    /// Give a body its own copy of each of the player's items, reusing any already made.
    /// </summary>
    /// <remarks>
    /// ⚠ FROM THE FRAME TICK: these are engine calls on the render thread's own object graph, and
    /// the factory lock and the gate both assert when non-zero, so they are forced to zero across
    /// the calls and put back - exactly as the clone's own build does.
    /// </remarks>
    /// <summary>`p2 noitems`: the test switch -- bodies get no weapons or cloth.</summary>
    public static bool Off;

    /// <summary>`p2 nocloth`: new bodies get no cloth copies (head tie, scarf) -- the fallback if they loop a walk.</summary>
    public static bool NoCloth;

    /// <summary>Where the body's player is (set by P2Body before Give): item copies are made there.</summary>
    public static bool SpawnSet;
    public static float SpawnX, SpawnY, SpawnZ;

    /// <summary>Is <paramref name="name"/> one of the items OUR player has been seen carrying?</summary>
    public static bool IsMine(string name)
    {
        lock (_gate) return name.Length > 0 && !name.StartsWith("P2") && _mine.ContainsKey(name);
    }

    /// <summary>The first weapon copy (ZFFItemWeapon) a body carries, or zero.</summary>
    public static IntPtr WeaponCopyOf(IntPtr body)
    {
        lock (_gate)
        {
            if (!_owned.TryGetValue(body, out var d)) return IntPtr.Zero;
            foreach (var o in d.Values)
                if (Plausible(o.Dup) && Mem.Readable(o.Dup, 4) && Rtti.Name(U32(o.Dup)) == "ZFFItemWeapon") return o.Dup;
        }
        return IntPtr.Zero;
    }

    public static int Give(IntPtr body, uint model, uint theirSwordBone)
    {
        if (!_on || body == IntPtr.Zero || Off) return 0;
        var room = P2Body.MainRoomPublic();
        if (room == IntPtr.Zero) return 0;
        var mgr = (IntPtr)U32(Mem.Va(IDX_MGR));
        if (!Plausible(mgr)) return 0;

        List<Attach> want;
        lock (_gate)
        {
            if (!_owned.TryGetValue(body, out var have0)) _owned[body] = have0 = [];
            // ⚠ ITS OWN MODEL'S ITEMS, with everything captured as the fallback: without the tag
            // every body was handed every item and Hiro's clone carried Futo's hammer.
            want = [.. _mine.Values.Where(a => !have0.ContainsKey(a.Name)
                                               && (model == 0 || a.OwnerModel == 0 || a.OwnerModel == model))];
        }
        // ⚠ AND WHAT THIS COPY'S OWN PLAYER HAS NEVER HELD. A copy only captures attaches made to
        // ITS player, so a remote Shun arrived empty-handed in a copy whose player had never been
        // Shun (the Blowpipe was captured -- by the OTHER copy). The transform comes from the
        // shared store, the object from this copy's own memory.
        if (model != 0)
        {
            List<string> skip;
            lock (_gate) skip = [.. have0Names(body)];
            want.AddRange(FromStore(model, want, skip));
        }
        // ⚠ NO CLOTH COPIES ON A VANILLA LEVEL (yet): on C01 both copies FROZE 3-4 s after the
        // body got its items -- the watchdog put the game thread in an endless child-list walk
        // (0x45aa70 -> 0x4fdaa0) under the engine's position update 0x511020, and the cloth group
        // copies are the only groups we nest. Off where the body's room came from the engine's own
        // room call (vanilla); kept where the room table found it (the custom levels, where it works).
        // ⚠ BACK ON (2026-11-22 21:4x): the C01 freeze came back with the cloth OFF too (18:47) --
        // it was the body's rooms (proxy record / group at the origin), fixed since. `p2 nocloth`
        // turns it off again if a nested cloth group ever loops the walk.
        if (NoCloth)
        {
            int before = want.Count;
            want.RemoveAll(a => IsCloth(a.Name));
            if (want.Count != before && !_saidNoCloth)
            {
                _saidNoCloth = true;
                Win32.Log($"p2 items: no cloth copies on this level ({before - want.Count} skipped) -- they froze the game on C01");
            }
        }
        if (want.Count == 0) return 0;

        int given = 0;
        var lockAt = mgr + FACTORY_LOCK;
        var gateAt = Mem.Va(GATE);
        byte lock0 = Mem.Readable(lockAt, 1) ? *(byte*)lockAt : (byte)0;
        byte gate0 = Mem.Readable(gateAt, 1) ? *(byte*)gateAt : (byte)0;
        try
        {
            if (lock0 != 0) Mem.Patch(lockAt, 1, () => *(byte*)lockAt = 0);
            if (gate0 != 0) Mem.Patch(gateAt, 1, () => *(byte*)gateAt = 0);

            foreach (var want0 in want)
            {
                var a = want0;
                // ⚠ REUSE A SPARE BEFORE ASKING THE ENGINE FOR ANOTHER. A body retired for a ninja
                // change released its duplicates; remaking them every time runs the pool out, and
                // then both duplicate slots start asserting.
                Owned? reuse = null;
                lock (_gate) if (_spare.Remove(a.Name, out var sp)) reuse = sp;

                if (reuse is not null && Plausible(reuse.Geom))
                {
                    if (AttachTo(body, reuse.Geom, a))
                    {
                        reuse.Bone = a.Bone;
                        lock (_gate) _owned[body][a.Name] = reuse;
                        given++;
                        Win32.Log($"p2 items: \"{a.Name}\" re-attached from a spare (bone {a.Bone})");
                    }
                    else lock (_gate) _spare[a.Name] = reuse;   // put it back, never duplicate again
                    continue;
                }

                // ⚠ THE SWORD GOES WHERE IT ACTUALLY IS, NOT WHERE IT WAS FIRST SEEN. The give
                // pass used the first bone captured, which is whichever the level happened to
                // attach it at -- so the body spawned holding a drawn sword. The back (34) is the
                // right default, the same one the JS falls back to whenever it must guess.
                if (a.Name == SWORD)
                {
                    // ⚠ THEIR BONE, NOT OURS. This body is the REMOTE player: using the local
                    // player's bone meant a body spawned holding a drawn sword whenever this
                    // player happened to be holding theirs. The back is the default when they
                    // have not said yet, which is also what a spawn wants.
                    uint startBone = theirSwordBone is BONE_HAND or BONE_BACK
                                     ? theirSwordBone : BONE_BACK;
                    if (a.Bone != startBone)
                    {
                        Dictionary<uint, Attach>? bb;
                        lock (_gate) _byBone.TryGetValue(SWORD, out bb);
                        if (bb is not null && bb.TryGetValue(startBone, out var better)) a = better;
                    }
                }

                var made = Duplicate(room, a);
                lock (_gate) _owned[body][a.Name] = made ?? new Owned();   // one attempt either way
                if (made is null) continue;
                bool attached = AttachTo(body, made.Geom, made.Use is not null && made.Group is not null ? TieTransform(made) : a);
                if (!attached) Win32.Log($"p2 items: \"{a.Name}\" could NOT be attached to the body (bone {a.Bone}) -- it stays where it was made");
                if (attached)
                {
                    made.Bone = a.Bone; given++;
                    // ⚠ NEVER HIDDEN WHILE ITS BODY IS DRAWN (2026-11-23 07:13): the piece bit 0x400 fails
                    // the draw validator 0x4fb1b0 -> int3 0x45b1f7, both copies, on the first draw of
                    // the sword. Hiding is only for a PARKED (undrawn) body.
                    // ⚠ CLOTH IS DRAWN THROUGH ITS OWN DRAW ENTRY, a weapon through the body's attach
                    // list. The player's cloth mesh piece carries draw id 0x23; our ZCloth copy had
                    // 0 ("OURS HAS NO DRAW ENTRY: nothing will ever draw it"). Same assigner the body uses.
                    var drawGeom = made.Child != IntPtr.Zero ? made.Child
                                   : Rtti.Name(U32(made.Dup)) == "ZCloth" ? made.Geom : IntPtr.Zero;
                    if (drawGeom != IntPtr.Zero)
                    {
                        ushort id = 0; string dwhy;
                        try { id = P2Body.GrantDrawEntry(drawGeom, out dwhy); }
                        catch (Exception ex) { dwhy = ex.Message; }
                        Win32.Log($"p2 items: \"{a.Name}\" cloth copy draw entry -> {(id != 0 ? $"id {id}" : "REFUSED: " + dwhy)}");
                        if (id != 0) BindClothToBody(a, drawGeom, body);
                    }
                }

                // ⚠ CLOTH IS DRAWN THROUGH THE ROOM, NOT THROUGH THE BODY. The comparison against
                // the player's own cloth geom showed ours missing the room-list index (+0x5a), the
                // drawn control bit (0x40000000) and a real draw-list link (+0x5c read as the
                // self-referential "list of one"). Those are the body's own recipe steps --
                // dynparent, live, attach to the MAIN room -- in that order.
                // ⚠ NOT CALLED: IT KILLED BOTH COPIES. RoomTreatment (dynparent + live + main-room
                // splice) did not produce a real link -- it logged `link 0x2a9a2a9a`, still the
                // self-referential list-of-one -- but it DID put a half-registered cloth geom with
                // the drawn bit into the room's dynamic draw list. The next walk of that list
                // (explosions and deaths add and remove dynamic geoms) asserted at 0x0045A963, in
                // both copies at once. The comparison that motivated it is still right about WHAT
                // differs; making the splice produce a real link is the open problem.
            }
        }
        catch (Exception e) { Win32.Log("p2 items: " + e.Message); }
        finally
        {
            if (lock0 != 0 && Mem.Readable(lockAt, 1)) Mem.Patch(lockAt, 1, () => *(byte*)lockAt = lock0);
            if (gate0 != 0 && Mem.Readable(gateAt, 1)) Mem.Patch(gateAt, 1, () => *(byte*)gateAt = gate0);
        }
        return given;
    }

    static IntPtr _namePool, _posBuf, _dirBuf;

    // ⚠ DuplicateInit(ZGROUP* room, const float* MATRIX(3x3), const float* POS, name, bool) -- the
    // copy's first transform. It was called (room, pos, dir): C01 22:12 the hammer copy read
    // mat [-9863,892,21583 / 0,0,0 / 0,0,0] pos 0,0,1 (our pos as its matrix, our dir as its pos),
    // and a copy left under ROOT with that matrix had its bounds fitted ~1e6 away -> assert at
    // 0x43098b, the crash on changing to Futo. The sword survived only by reaching the bone first.
    static IntPtr _identBuf;
    static IntPtr IdentityMat()
    {
        if (_identBuf == IntPtr.Zero)
        {
            _identBuf = Mem.Alloc(36);
            var m = (float*)_identBuf;
            for (int k = 0; k < 9; k++) m[k] = k % 4 == 0 ? 1f : 0f;
        }
        return _identBuf;
    }

    /// <summary>Ask the engine to duplicate an item's owning object.</summary>
    static Owned? Duplicate(IntPtr room, Attach a)
    {
        var owner = (IntPtr)U32(a.Geom + G_RESOURCE);
        if (!Plausible(owner)) { Win32.Log($"p2 items: \"{a.Name}\" has no owner to duplicate"); return null; }

        // ⚠ AN OWNER WE CANNOT NAME IS NEVER DUPLICATED, and nor is a class without a known-good
        // slot. Both variants fault on an unknown owner, the faults leave half-built objects, and
        // the next pool sweep dies on a double free at 0x437e56 - and a native access violation is
        // survivable on Frida's thread but NOT in .NET.
        var cls = Rtti.Name(U32(owner));
        float[]? pieceMat = null, piecePos = null;
        IntPtr groupOwner = IntPtr.Zero;

        // ⚠ CLOTH: THE GROUP IS EMPTY WHEN COPIED. `p2 itempieces` (20:57): the player's Cloth /
        // Cloth#02 group has 2 pieces, the second holding the mesh (prim 4560 / 4579), while every
        // slot-78 copy of the group had 0 pieces -- an empty container, nothing to draw. So
        // duplicate the piece that HOLDS the mesh, through its own owner object. An owner class we
        // cannot name or have no slot for is skipped below exactly as before (logged, no call).
        if ((cls == "ZGROUP" || cls.Contains("Cloth", StringComparison.OrdinalIgnoreCase))
            && Mem.Readable(owner + 0x48, 2) && *(ushort*)(owner + 0x48) > 0)
        {
            IntPtr mesh = IntPtr.Zero;
            foreach (int off in (int[])[0x40, 0x3c])
            {
                var p = (IntPtr)U32(owner + off);
                if (Plausible(p) && U32(p + 0x68) != 0) { mesh = p; break; }
            }
            var mo = mesh != IntPtr.Zero ? (IntPtr)U32(mesh + G_RESOURCE) : IntPtr.Zero;
            if (Plausible(mo) && mo != owner)
            {
                var mcls = Rtti.Name(U32(mo));
                Win32.Log($"p2 items: \"{a.Name}\" is a group of {*(ushort*)(owner + 0x48)} piece(s); its mesh "
                          + $"(prim {U32(mesh + 0x68)}) belongs to 0x{(nint)mo:x} ({(mcls.Length > 0 ? mcls : "?")}) -- duplicating that");
                groupOwner = owner;
                owner = mo;
                cls = mcls;
                // the piece's own place in the group, so it lands where the player's does
                pieceMat = new float[9]; piecePos = new float[3];
                for (int i = 0; i < 9; i++) pieceMat[i] = *(float*)(mesh + i * 4);
                for (int i = 0; i < 3; i++) piecePos[i] = *(float*)(mesh + 0x24 + i * 4);
            }
        }
        int slot;
        if (cls.Length == 0)
        {
            Win32.Log($"p2 items: \"{a.Name}\" owner class unreadable (vt 0x{U32(owner):x}) - skipped");
            return null;
        }
        if (cls.Contains("Cloth", StringComparison.OrdinalIgnoreCase) || cls == "ZGROUP")
            slot = SLOT_DUP_GROUP;              // cloth: only this one ever returns anything
        else if (cls.Contains("Item", StringComparison.OrdinalIgnoreCase)
                 || cls.Contains("Weapon", StringComparison.OrdinalIgnoreCase))
            slot = SLOT_DUP_ITEM;
        else
        {
            Win32.Log($"p2 items: \"{a.Name}\" owner is {cls}, which has no known duplicate slot - "
                      + "skipped rather than risk a fault. Tell me this class and I will add it.");
            return null;
        }

        try
        {
            _namePool = Mem.AllocAnsi("P2" + a.Name);
            if (_posBuf == IntPtr.Zero) { _posBuf = Mem.Alloc(12); _dirBuf = Mem.Alloc(12); }
            // ⚠ WHERE THE OTHER PLAYER IS, NOT BESIDE OURS (C01 22:33): a copy made next to the local
            // player and attached to a body far away was never moved off its spawn spot while that
            // body was out of the active area -- Futo's hammer floated beside the wrong player.
            float hx, hy, hz;
            if (SpawnSet) { hx = SpawnX; hy = SpawnY; hz = SpawnZ; }
            else { MiniNinjas.Overlay.Console.GameApi.WorldPos(out hx, out hy, out hz); hx += 150f; }
            var pp = (float*)_posBuf; pp[0] = hx; pp[1] = hy; pp[2] = hz;
            var dp = (float*)_dirBuf; dp[0] = 0f; dp[1] = 0f; dp[2] = 1f;

            var fn = (IntPtr)U32((IntPtr)U32(owner) + slot * 4);
            if (!Plausible(fn)) { Win32.Log($"p2 items: \"{a.Name}\" slot {slot} is not callable"); return null; }

            var dup = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, IntPtr>)fn)
                      (owner, room, IdentityMat(), _posBuf, _namePool, 1);
            if (!Plausible(dup)) { Win32.Log($"p2 items: \"{a.Name}\" ({cls}, slot {slot}) returned null"); return null; }

            var dg = (IntPtr)U32(dup + O_GEOM);
            if (!Plausible(dg)) { Win32.Log($"p2 items: \"{a.Name}\" duplicate has no base geom"); return null; }

            // ⚠ THE SAME TWO TREATMENTS THE BODY GETS, or the first draw-entry walk that reaches
            // this duplicate kills the game - the crash when the second player connects.
            if (Mem.Readable(dup + O_STATUS, 1) && *(byte*)(dup + O_STATUS) != 5)
                *(byte*)(dup + O_STATUS) = 5;

            // ⚠ ANOTHER NINJA'S WEAPON IS IN ITEMSTATE IS_HIDE (2) -- the game hides the weapons of
            // the ninjas you are not playing. (ITEMSTATE: 1 NORMAL, 2 HIDE, 4 SHOW, 8 ACTIVATE.)
            // Its duplicate carries that hidden geometry but reads m_lCurrentState 1, and
            // ZItemWeapon::SetState (0x51f030, vtable slot 99) returns at its first compare when
            // the state is unchanged -- so nothing ever showed it. Hand-written bits do not either:
            // the engine shows a geom through 0x430b70(geom, set, clear), which keeps the parents'
            // and rooms' bookkeeping for every bit in 0x24ee00 (0x400 and 0x200000 included).
            // So ask the ENGINE, exactly as a ninja switch does: SetState(HIDE) makes the copy's
            // state agree with its geometry, SetState(NORMAL) then runs MakeActive (slot 22) ->
            // 0x430b70(geom, 0, 0x400).
            // ⚠ BUT NOT HERE. Tried 2026-11-20 and it CRASHED BOTH COPIES (dumps 16296, 31564): the
            // copy still sits in the MAIN ROOM, so MakeActive's 0x430b70 adds it to the room's
            // dynamic tree (0x510f10 -> 0x4ce9da int3: box >= 0x10000 cells). An attached weapon is
            // never in that tree. ShowHiddenWeapon is kept, uncalled, until it can run where the
            // geom is not a room member. Until then: the old treatment, and a read-only log of the
            // pieces (m_NrAttachGeom +0x48, m_pGroupFirst +0x3c) to find where "hidden" lives.
            uint cw = U32(dg + G_CTRL);
            if ((cw & CTRL_VALIDATOR_BAD) != 0) W32(dg + G_CTRL, cw & ~CTRL_VALIDATOR_BAD);

            // ⚠ THE HIDDEN BIT LIVES ON THE PIECES. `p2 itempieces` (20:57): the visible sword copy's
            // pieces are 0x63338182 / 0x63138182, the invisible hammer/spear copies' 0x63138582 /
            // 0x63138582 -- identical but for 0x400, which the base-geom clear above never reached.
            // Make the pieces what the visible copy's are: 0x400 off, the first one also worn.
            if (slot == SLOT_DUP_ITEM)
            {
                var p1 = (IntPtr)U32(dup + 0x3c);
                var p2 = (IntPtr)U32(dup + 0x40);
                foreach (var p in p1 == p2 ? new[] { p1 } : new[] { p1, p2 })
                {
                    if (!Plausible(p)) continue;
                    uint pw = U32(p + G_CTRL), nw = pw & ~CTRL_VALIDATOR_BAD;
                    if (p == p1) nw |= 0x200000;
                    if (nw != pw)
                    {
                        W32(p + G_CTRL, nw);
                        Win32.Log($"p2 items: \"{a.Name}\" piece 0x{(nint)p:x} 0x{pw:x} -> 0x{nw:x} (the visible sword copy's pattern)");
                    }
                }
            }
            Win32.Log($"p2 itempieces: \"{a.Name}\" SOURCE {Pieces(owner)}  |  COPY {Pieces(dup)}");

            Win32.Log($"p2 items: \"{a.Name}\" ({cls}, slot {slot}) -> dup 0x{(nint)dup:x} geom 0x{(nint)dg:x}");
            Win32.Log($"p2 itemstate: \"{a.Name}\" SOURCE {ItemState(owner, a.Geom)}  |  COPY {ItemState(dup, dg)}");
            // ⚠ THE PYTHON LAYOUT FIRST: group copy on the bone, piece inside it, the engine places it.
            if (groupOwner != IntPtr.Zero && pieceMat is not null && piecePos is not null)
            {
                IntPtr gd = IntPtr.Zero, gg = IntPtr.Zero;
                try { gg = GroupCopyWithPiece(room, groupOwner, dup, dg, pieceMat, piecePos, a.Name, out gd); }
                catch (Exception ex) { Win32.Log($"p2 items: \"{a.Name}\" nesting threw {ex.Message}"); }
                if (gg != IntPtr.Zero)
                    return new Owned { Dup = gd, Geom = gg, Bone = a.Bone, Name = a.Name, Child = dg };
                Win32.Log($"p2 items: \"{a.Name}\" falls back to the bare piece on the bone");
            }

            var own = new Owned { Dup = dup, Geom = dg, Bone = a.Bone, Name = a.Name };
            if (pieceMat is not null && piecePos is not null)
            {
                own.Use = Compose(a, pieceMat, piecePos);
                own.Group = a;
                own.PieceMat = pieceMat;
                own.PiecePos = piecePos;
                static string F(float[] v) => string.Join(",", v.Select(x => x.ToString("0.###")));
                Win32.Log($"p2 items: \"{a.Name}\" piece-in-group mat [{F(pieceMat)}] pos [{F(piecePos)}]; group-on-bone "
                          + $"mat [{F(a.Mat)}] pos [{F(a.Pos)}] -> piece-on-bone mat [{F(own.Use.Mat)}] pos [{F(own.Use.Pos)}]");
            }
            return own;
        }
        catch (Exception e)
        {
            Win32.Log($"p2 items: \"{a.Name}\" threw {e.Message} - no further attempt for it");
            return null;
        }
    }

    /// <summary>Put a geom on one of the body's bones, with the engine's own transform.</summary>
    /// <remarks>
    /// ⚠ A TRUE RETURN IS NOT EVIDENCE THAT THE ITEM IS VISIBLE - visibility follows the model
    /// variant. A FALSE return usually means the body's twelve-slot attach table is full.
    /// </remarks>
    static bool AttachTo(IntPtr body, IntPtr geom, Attach a)
    {
        try
        {
            var att = (IntPtr)U32((IntPtr)U32(body) + SLOT_ATTACH * 4);
            if (!Plausible(att)) return false;
            fixed (float* m = a.Mat, pz = a.Pos)
                return ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint, float*, float*, byte>)att)
                       (body, geom, a.Bone, m, pz) != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Put the body's sword where the player's is: bone 31 the hand, bone 34 the back.
    /// </summary>
    /// <remarks>
    /// ⚠ THE TRANSFORM FOR THAT BONE, not the one it happens to hold. When the other bone has not
    /// been seen in this session yet, the one we do have puts the sword in the right place to
    /// within an orientation and the real one replaces it as soon as it is captured - returning
    /// silently instead is what "the clone doesn't know whether the sword is out" looks like.
    /// </remarks>
    public static void SyncSword(IntPtr body, uint wantBone)
    {
        if (wantBone != BONE_HAND && wantBone != BONE_BACK) return;
        try
        {
            Owned? own;
            Attach? rec;
            lock (_gate)
            {
                if (!_owned.TryGetValue(body, out var have) || !have.TryGetValue(SWORD, out own!))
                { SwordWhy("the body owns no sword copy"); return; }
                if (own.Bone == wantBone && own.XfVer == _swordXfVer) return;   // already there: not news
                if (!Plausible(own.Geom)) { SwordWhy("the sword copy has no geom"); return; }
                if (!_byBone.TryGetValue(SWORD, out var bb))
                { SwordWhy("no sword attach has been captured at all"); return; }
                if (!bb.TryGetValue(wantBone, out rec!))
                {
                    uint other = wantBone == BONE_HAND ? BONE_BACK : BONE_HAND;
                    if (!bb.TryGetValue(other, out rec!))
                    { SwordWhy($"no transform captured for bone {wantBone} or {other}"); return; }
                }
            }
            var use = new Attach { Name = SWORD, Geom = rec.Geom, Bone = wantBone, Prim = rec.Prim };
            Array.Copy(rec.Mat, use.Mat, 9);
            Array.Copy(rec.Pos, use.Pos, 3);

            // ⚠ DETACH FROM THE OLD BONE FIRST. "Re-attaching an already-attached geom returns
            // false and does no harm" -- so attaching the sword to the hand while it is still on the
            // back was refused, every time, silently: the draw animation played and the sword stayed
            // in its holster. The JS detaches through slot 123 (body, geom, old bone) and then
            // attaches through slot 122, and records the new bone whatever the attach returns.
            var det = (IntPtr)U32((IntPtr)U32(body) + SLOT_DETACH * 4);
            if (Plausible(det))
                ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint, void>)det)(body, own.Geom, own.Bone);
            bool ok = AttachTo(body, own.Geom, use);
            own.Bone = wantBone;
            own.XfVer = _swordXfVer;
            Win32.Log($"p2 items: their sword is {(wantBone == BONE_HAND ? "drawn" : "sheathed")} -- "
                      + $"moved the body's to bone {wantBone} (attach {(ok ? "ok" : "REFUSED")})");
        }
        catch { }
    }

    /// <summary>A body is retired: forget what it owns. Its duplicates stay attached to IT.</summary>
    /// <remarks>
    /// ⚠ NEVER HAND A RETIRED BODY'S ITEMS TO ANOTHER BODY. A retired body is PARKED, not
    /// destroyed, so its duplicates are still attached to it; re-attaching them to the next body
    /// gives one engine object two owners, and the first one cleaned up frees it under the other --
    /// the double-free assert at 0x00437E56 that took both copies down at 14:46. A new body gets
    /// duplicates of its own. That costs pool space on repeated ninja changes, which the JS warns
    /// about, but exhaustion took several swaps and a double free is immediate.
    /// </remarks>
    public static void Release(IntPtr body)
    {
        lock (_gate)
        {
            // ⚠ KEPT ON RECORD, NOT FORGOTTEN: the parked body still carries these, and the level
            // teardown has to detach them (DetachAll) or the body and the room both free them.
            if (_owned.Remove(body, out var have))
            {
                _retired.Add((body, [.. have.Values]));
                foreach (var o in have.Values) SetHidden(o, true);
            }
            _spare.Clear();
        }
    }

    /// <summary>
    /// A parked body's weapon copies are HIDDEN (the pieces' 0x400 -- what the game itself sets on
    /// the weapons of ninjas you are not playing), and shown again when the body is taken back.
    /// </summary>
    /// <remarks>
    /// ⚠ C01 22:50: a parked body is not drawn or stepped, so the hammer still attached to it stayed
    /// drawn where Futo last stood -- "the hammer spawned in front of them".
    /// </remarks>
    static void SetHidden(Owned o, bool hide)
    {
        try
        {
            if (!Plausible(o.Dup) || !Mem.Readable(o.Dup, 0x44)) return;
            string cls = Rtti.Name(U32(o.Dup));
            if (cls != "ZFFItemWeapon" && cls != "ZFFItem") return;
            var p1 = (IntPtr)U32(o.Dup + 0x3c);
            var p2 = (IntPtr)U32(o.Dup + 0x40);
            // ⚠ THROUGH THE ENGINE'S FLAG CHANGE, NEVER A WRITE (2026-11-24, the 0x42ff89 teardown/level-change
            // crash): the pieces are moving objects (proxy 0x40000000) filed in their rooms' [room+0x120] lists,
            // and a geom carrying a hide bit (0x202c00) must never be in one -- the engine's unfile 0x42fe80
            // int3s at 0x42ff89 when it meets one at the scene teardown. 0x430b70(geom, set, clear) unfiles
            // BEFORE it sets 0x400 and refiles after clearing it (0x430ddc / 0x430f4d). Game thread.
            var pieces = (p1 == p2 ? new[] { p1 } : new[] { p1, p2 }).Where(Plausible).ToArray();
            P2Body.OnGameThread(() =>
            {
                foreach (var p in pieces)
                {
                    if (!Mem.Readable(p + G_CTRL, 4)) continue;
                    uint w = U32(p + G_CTRL);
                    bool hidden = (w & CTRL_VALIDATOR_BAD) != 0;
                    if (hide == hidden) continue;
                    ((delegate* unmanaged[Thiscall]<IntPtr, uint, uint, void>)Mem.Va(0x430b70))(p, hide ? CTRL_VALIDATOR_BAD : 0u, hide ? 0u : CTRL_VALIDATOR_BAD);
                }
            });
        }
        catch { }
    }

    static readonly List<(IntPtr Body, List<Owned> Items)> _retired = [];

    /// <summary>A parked body is driven again: what it carries is its own again.</summary>
    public static void Reclaim(IntPtr body)
    {
        lock (_gate)
        {
            int i = _retired.FindIndex(r => r.Body == body);
            if (i < 0) return;
            var d = new Dictionary<string, Owned>();
            foreach (var o in _retired[i].Items)
                if (o.Name.Length > 0) d[o.Name] = o;
            _owned[body] = d;
            _retired.RemoveAt(i);
            foreach (var o in d.Values) SetHidden(o, false);   // shown at once: a drawn body must not carry 0x400
        }
    }

    /// <summary>
    /// The level is about to be torn down: take every duplicate off every body, live or parked.
    /// </summary>
    /// <remarks>
    /// ⚠ THE QUIT CRASH (2026-11-20, both copies at 18:06). Each duplicate is made with the MAIN
    /// ROOM as its group (so the room owns it) and then attached to a body (so the body holds it
    /// too). Deleting the main room deletes both the body and the duplicate -- and the body's own
    /// teardown reaches the attached duplicate as well: the pool's double-free assert at
    /// 0x437e56 in one copy, a read of a freed member at 0x476ced in the other. Detached here,
    /// while everything is still valid, each duplicate has one owner again: the room.
    /// Called from the teardown hook's entry, on the game's own thread.
    /// </remarks>
    public static int DetachAll(uint bodyVtable)
    {
        List<(IntPtr Body, List<Owned> Items)> all;
        lock (_gate)
        {
            all = [.. _retired];
            foreach (var kv in _owned) all.Add((kv.Key, [.. kv.Value.Values]));
            _retired.Clear(); _owned.Clear(); _spare.Clear();
        }
        int n = 0;
        foreach (var (body, items) in all)
        {
            try
            {
                if (!Plausible(body) || !Mem.Readable(body, 4) || U32(body) != bodyVtable) continue;
                var det = (IntPtr)U32((IntPtr)U32(body) + SLOT_DETACH * 4);
                if (!Plausible(det)) continue;
                foreach (var own in items)
                {
                    if (!Plausible(own.Geom)) continue;
                    ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint, void>)det)(body, own.Geom, own.Bone);
                    n++;
                    // ⚠ THE CLOTH COPY HAS ITS OWN DRAW ENTRY NOW, so it gets the body's teardown
                    // treatment: quitting to the menu died on the 0x437e56 double free on exactly
                    // such a geom (dump 36204, 21:10:59) -- the same crash the bodies had.
                    // ⚠ RELEASED BY THE ENGINE, NOT ZEROED: zeroing the id by hand (what the
                    // bodies get) turned the double free into a HANG on quit (21:16:05) -- the
                    // entry object itself was left behind for the scene delete.
                    foreach (var eg in new[] { own.Geom, own.Child })
                    {
                        if (!Plausible(eg) || !Mem.Readable(eg + 0x58, 2) || *(ushort*)(eg + 0x58) == 0) continue;
                        ushort id = *(ushort*)(eg + 0x58);
                        bool ok = P2Body.ReleaseDrawEntry(eg);
                        Win32.Log($"p2 items: released \"{own.Name}\"'s draw entry {id} through the engine -> {ok}");
                    }
                }
            }
            catch { }
        }
        return n;
    }


    /// <summary>
    /// Every engine geom our item copies hold -- the copy's geom, its cloth piece, a weapon's two
    /// pieces -- live, parked or spare. For the scene teardown's room sweep (P2Body.UnfileFromRoomSets).
    /// </summary>
    public static List<IntPtr> AllGeoms()
    {
        var l = new List<IntPtr>();
        lock (_gate)
        {
            foreach (var o in _owned.Values.SelectMany(d => d.Values).Concat(_retired.SelectMany(r => r.Items)).Concat(_spare.Values))
            {
                l.Add(o.Geom); l.Add(o.Child);
                try
                {
                    if (!Plausible(o.Dup) || !Mem.Readable(o.Dup, 0x44)) continue;
                    string cls = Rtti.Name(U32(o.Dup));
                    if (cls != "ZFFItemWeapon" && cls != "ZFFItem") continue;
                    l.Add((IntPtr)U32(o.Dup + 0x3c)); l.Add((IntPtr)U32(o.Dup + 0x40));
                }
                catch { }
            }
        }
        return l;
    }

    /// <summary>
    /// Which item copy <paramref name="g"/> belongs to ("" if none) -- for CrashGuard's reports.
    /// Never blocks: called from inside an exception on the game thread.
    /// </summary>
    public static string WhoseGeom(IntPtr g)
    {
        if (!Plausible(g) || !Monitor.TryEnter(_gate, 20)) return "";
        try
        {
            foreach (var kv in _owned)
                foreach (var o in kv.Value.Values)
                    if (Match(o, g) is string s) return $"{s} (on body 0x{(nint)kv.Key:x})";
            foreach (var (body, items) in _retired)
                foreach (var o in items)
                    if (Match(o, g) is string s) return $"{s} (on a PARKED body 0x{(nint)body:x})";
            foreach (var o in _spare.Values)
                if (Match(o, g) is string s) return $"{s} (a spare)";
        }
        catch { }
        finally { Monitor.Exit(_gate); }
        return "";

        static string? Match(Owned o, IntPtr g)
        {
            if (g == o.Geom) return $"OUR item copy \"{o.Name}\" (its geom)";
            if (g == o.Child) return $"OUR item copy \"{o.Name}\" (its cloth piece)";
            if (Plausible(o.Dup) && Mem.Readable(o.Dup, 0x44)
                && (g == (IntPtr)U32(o.Dup + 0x3c) || g == (IntPtr)U32(o.Dup + 0x40)))
                return $"OUR item copy \"{o.Name}\" (one of its pieces)";
            return null;
        }
    }

    /// <summary>A body has gone for good: its duplicates become spares.</summary>
    public static void Forget(IntPtr body) => Release(body);

    public static void LevelChanged()
    {
        lock (_gate)
        {
            _mine.Clear(); _byBone.Clear(); _owned.Clear(); _spare.Clear(); _retired.Clear(); _playerSwordBone = 0;
            _foundGeom.Clear(); _missAt.Clear(); _storeWhy.Clear();
            _searchWant.Clear(); _searchGen++;      // a search still running belongs to the old level
        }
    }

    public static string Describe()
    {
        lock (_gate)
            return $"p2 items: {_mine.Count} of the player's item(s) captured"
                 + (_mine.Count > 0 ? " — " + string.Join(", ", _mine.Keys) : "")
                 + $"; {_owned.Count} body(ies) carrying copies, {_spare.Count} spare"
                 + $", player's sword on bone {_playerSwordBone}";
    }

    static bool _saidCloth;
    static readonly HashSet<string> _clothWhy = [];

    static void Why(string reason)
    {
        lock (_gate) if (!_clothWhy.Add(reason)) return;
        Win32.Log("p2 clothcmp: not run — " + reason);
    }

    /// <summary>
    /// Compare the player's cloth geom with the duplicate we made, once.
    /// </summary>
    /// <remarks>
    /// ⚠ THE BODY'S RENDER ENTRY WAS THE WRONG PLACE TO LOOK. The sword is an item too, goes through
    /// the same duplicate-and-attach path, and IS visible -- so what differs is the ITEM, not the
    /// body. Cloth's owner reports ZGROUP/ZCloth: a simulated object rather than a rigid prop on a
    /// bone, so a duplicate of it may need something the sword's never did.
    /// <para>
    /// Nothing is written. This prints the player's cloth geom beside ours so the missing field can
    /// be named instead of guessed -- the same rule that should have been applied before a float at
    /// entry+0x80 got overwritten.
    /// </para>
    /// </remarks>
    public static void CompareCloth()
    {
        if (_saidCloth) return;
        try
        {
            Attach? src = null;
            Owned? dup = null;
            lock (_gate)
            {
                foreach (var kv in _mine)
                    if (kv.Key.StartsWith("Cloth", StringComparison.OrdinalIgnoreCase)) { src = kv.Value; break; }
                if (src is null) { Why("no cloth captured from the player yet"); return; }
                foreach (var body in _owned.Values)
                    if (body.TryGetValue(src.Name, out var o)) { dup = o; break; }
            }
            // ⚠ EVERY BAIL SAYS WHY. This was called every frame and printed nothing, so one of
            // these returns was firing silently -- and that cost a whole round of guessing.
            if (dup is null) { Why($"no body owns a copy of \"{src.Name}\" ({_owned.Count} body(ies) own items)"); return; }
            if (!Plausible(src.Geom)) { Why($"the player's \"{src.Name}\" geom is not plausible (0x{(nint)src.Geom:x})"); return; }
            if (!Plausible(dup.Geom))
            {
                Why($"our \"{src.Name}\" duplicate has no geom (0x{(nint)dup.Geom:x}) -- the duplicate call "
                    + "failed this session, so there is nothing to draw");
                return;
            }

            _saidCloth = true;
            ushort pDraw = Mem.Readable(src.Geom + 0x58, 2) ? *(ushort*)(src.Geom + 0x58) : (ushort)0;
            ushort oDraw = Mem.Readable(dup.Geom + 0x58, 2) ? *(ushort*)(dup.Geom + 0x58) : (ushort)0;
            var pOwner = (IntPtr)U32(src.Geom + G_RESOURCE);
            var oOwner = (IntPtr)U32(dup.Geom + G_RESOURCE);
            Win32.Log($"p2 clothcmp: \"{src.Name}\" player draw={pDraw} owner {Rtti.Name(U32(pOwner))}"
                      + $"  |  ours draw={oDraw} owner {Rtti.Name(U32(oOwner))}"
                      + (oDraw == 0 ? "   <- OURS HAS NO DRAW ENTRY: nothing will ever draw it" : ""));
            var sb = new System.Text.StringBuilder();
            for (int o = 0; o < 0x80; o += 4)
            {
                if (!Mem.Readable(src.Geom + o, 4) || !Mem.Readable(dup.Geom + o, 4)) break;
                uint a = U32(src.Geom + o), b = U32(dup.Geom + o);
                if (a == b) continue;
                sb.Append($"  +0x{o:x2}  player 0x{a:x8}  ours 0x{b:x8}");
                if (o == 0x58) sb.Append("   <- m_lDrawEntryId: 0 here means NOTHING WILL DRAW IT");
                else if (o == 0x3c) sb.Append("   <- m_lControl");
                else if (o == 0x60) sb.Append("   <- owner");
                else if (o == 0x68) sb.Append("   <- prim");
                else if (a < 0x1000 && b < 0x1000) sb.Append("   <- both small ints");
                sb.Append('\n');
            }
            Win32.Log($"p2 clothcmp: \"{src.Name}\" player geom 0x{(nint)src.Geom:x} vs our duplicate "
                      + $"0x{(nint)dup.Geom:x} (it attaches and does not draw):\n{sb}");
        }
        catch { }
    }

    /// <summary>
    /// Re-attach everything this body owns, after its draw entry has been re-granted.
    /// </summary>
    /// <remarks>
    /// ⚠ AN ENTRY RE-GRANT ORPHANS THE ATTACHMENTS. Dropping the draw entry and asking the assigner
    /// for another rebuilds the entry's draw data, and the items attached against the old one are
    /// not carried over -- so the variant change that makes the hat appear, and the per-frame repair
    /// that re-grants a lost entry, both silently un-attach the cloth and the head tie. The JS calls
    /// p2ReattachOwned after every one of those; this is the same thing.
    /// <para>
    /// ⚠ WITH THE TRANSFORM CAPTURED FOR THAT BONE, and an identity basis only as a last resort: an
    /// attach with a zero matrix puts the item at the origin instead of on the bone.
    /// </para>
    /// </remarks>
    public static int Reattach(IntPtr body, string why)
    {
        if (!_on || body == IntPtr.Zero) return 0;
        int n = 0;
        try
        {
            List<(string Name, Owned O)> items;
            lock (_gate)
            {
                if (!_owned.TryGetValue(body, out var have)) return 0;
                items = [.. have.Select(kv => (kv.Key, kv.Value))];
            }

            foreach (var (name, o) in items)
            {
                if (!Plausible(o.Geom)) continue;

                Attach? rec = null;
                lock (_gate)
                    if (_byBone.TryGetValue(name, out var bb)) bb.TryGetValue(o.Bone, out rec);

                var use = new Attach { Name = name, Geom = o.Geom, Bone = o.Bone };
                if (rec is not null)
                {
                    Array.Copy(rec.Mat, use.Mat, 9);
                    Array.Copy(rec.Pos, use.Pos, 3);
                }
                else
                {
                    // identity, so it lands on the bone rather than at the origin
                    use.Mat[0] = use.Mat[4] = use.Mat[8] = 1f;
                }
                if (o.Use is not null && o.Group is not null && o.Use.Bone == o.Bone) use = TieTransform(o);   // a cloth piece's own
                if (AttachTo(body, o.Geom, use)) n++;
            }
            if (n > 0) Win32.Log($"p2 items: {n} item(s) re-attached after {why}");
        }
        catch (Exception e) { Win32.Log("p2 items: " + e.Message); }
        return n;
    }

    static bool _saidNoCloth;
    static bool IsCloth(string name) => name.StartsWith("Cloth", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// dynparent, live and the main-room splice, copied from the player's own cloth geom.
    /// </summary>
    static void RoomTreatment(Attach src, Owned dup)
    {
        try
        {
            if (!Plausible(src.Geom) || !Plausible(dup.Geom)) return;

            // 1. the room-list index, BEFORE the control word (the body's order)
            if (Mem.Readable(src.Geom + 0x5a, 2) && Mem.Readable(dup.Geom + 0x5a, 2))
                *(ushort*)(dup.Geom + 0x5a) = *(ushort*)(src.Geom + 0x5a);

            // 2. the player's control word -- never one carrying the validator's bad bit
            uint want = U32(src.Geom + G_CTRL);
            if ((want & CTRL_VALIDATOR_BAD) == 0 && (want & 0x40000000) != 0) W32(dup.Geom + G_CTRL, want);

            // 3. into the main room's dynamic draw list
            bool spliced = P2Body.SpliceIntoMainRoom(dup.Geom);

            Win32.Log($"p2 items: \"{src.Name}\" room treatment: dynParent "
                      + $"{(Mem.Readable(dup.Geom + 0x5a, 2) ? *(ushort*)(dup.Geom + 0x5a) : 0)}, "
                      + $"control 0x{U32(dup.Geom + G_CTRL):x}, link 0x{U32(dup.Geom + 0x5c):x}, "
                      + $"spliced={spliced} (the player's link reads 0x{U32(src.Geom + 0x5c):x})");
        }
        catch (Exception e) { Win32.Log("p2 items: room treatment threw " + e.Message); }
    }

    /// <summary>Which bone the body's sword duplicate is on, for the status line.</summary>
    public static uint BodySwordBone(IntPtr body)
    {
        lock (_gate)
            return _owned.TryGetValue(body, out var have) && have.TryGetValue(SWORD, out var o) ? o.Bone : 0;
    }

    static readonly HashSet<string> _swordWhy = [];

    static void SwordWhy(string reason)
    {
        lock (_gate) if (!_swordWhy.Add(reason)) return;
        Win32.Log("p2 items: sword not moved — " + reason);
    }

    const uint VT_ZLNKOBJ = 0x77c124;
    const int SLOT_BONE_OF = 124;             // uint __thiscall(owner, attachedGeom) -> bone id
    static long _swordAskedAt;
    static bool _saidSwordAsk;

    /// <summary>
    /// ASK the engine which bone the player's sword is on, every 150 ms.
    /// </summary>
    /// <remarks>
    /// ⚠ DRAWING THE SWORD DOES NOT GO THROUGH THE ATTACH CALL. Her log proved it: every sword
    /// attach captured came as a 31-then-34 pair in the same millisecond at level load, and the
    /// status read `wb=34/34` in all forty samples -- the bone she sends never once said "hand". The
    /// engine moves the sword some other way during play, so a bone learned from attach events is
    /// stuck at whatever the level set up.
    /// <para>
    /// The JS does not listen for it at all; it asks: ZLNKOBJ slot 124 takes the owner and an
    /// attached geom and returns the bone it is on, and it is polled every 150 ms. 31 and 34 are
    /// the only two the engine uses for the sword.
    /// </para>
    /// <para>
    /// ⚠ THE GUARD IS THE PRIM, NOT A VTABLE: a base geom has no vtable (its first word reads as a
    /// float), but every geom has a PrimId at +0x68, and a dangling pointer will not read as a sane
    /// one -- which is all that is needed to keep it out of a native call.
    /// </para>
    /// </remarks>
    public static void SampleSwordBone()
    {
        // ⚠ EVERY FRAME, not every 150 ms: the switch IS the visible moment the sword leaves the
        // back, and a 150 ms sampling grid put the remote copy's switch up to 150 ms late.
        long now = Environment.TickCount64;
        _swordAskedAt = now;
        try
        {
            Attach? sw;
            lock (_gate) _mine.TryGetValue(SWORD, out sw);
            if (sw is null || !Plausible(sw.Geom)) return;
            uint prim = U32(sw.Geom + G_PRIM);
            if (prim == 0 || prim >= 65536) return;            // not a live geom any more

            var pb = P2Body.PlayerBodyPublic();
            if (pb == IntPtr.Zero) return;
            var fn = (IntPtr)U32(Mem.Va(VT_ZLNKOBJ) + SLOT_BONE_OF * 4);
            if (!Plausible(fn)) return;

            uint bone = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint>)fn)(pb, sw.Geom);
            if (bone is BONE_HAND or BONE_BACK)
            {
                if (bone != _playerSwordBone)
                {
                    // where in the draw/sheathe animation the engine switched it: the evidence for
                    // whether the remote switch timing can be trusted
                    var (segAt, segLen) = P2Body.MySegmentTiming();
                    string into = segAt != 0 && now - segAt < 3000
                        ? $", {now - segAt} ms into a {segLen} ms one-shot" : ", no one-shot playing";
                    Win32.Log($"p2 items: the player's sword is on bone {bone} "
                              + (bone == BONE_HAND ? "(the hand)" : "(the back)") + $" -- asked, slot 124{into}");
                }
                _playerSwordBone = bone;
                LearnLiveSword(pb, sw.Geom, bone);
            }
            else if (!_saidSwordAsk)
            {
                _saidSwordAsk = true;
                Win32.Log($"p2 items: slot 124 says the sword is on bone {bone}, which is neither 31 nor 34");
            }
        }
        catch { }
    }

    // ── the sword's LIVE attach transform, read from the player's own attach list ─────────────────

    const int BODY_ATTACHES = 0x9c, AL_COUNT = 0x14, AL_RECS = 0x18, AL_STRIDE = 0x38;
    const uint GEOM_TABLE = 0x883ff8, FN_GEOM_ID = 0x45be30;
    static readonly Dictionary<uint, float[]> _liveSword = [];
    static int _swordXfVer;
    static long _liveSwordAt;

    /// <summary>
    /// Where the engine REALLY keeps the player's sword on this bone, right now.
    /// </summary>
    /// <remarks>
    /// ⚠ THE LOAD-TIME CAPTURE IS NOT THE SHEATHED POSE. The level attaches the sword to 31 and
    /// then to 34 at load, and the 34 record it captured is byte-for-byte the SHEATH's transform;
    /// drawing and sheathing during play never go through the attach call, so whatever the engine
    /// writes then was never seen -- and on the remote body the blade poked out of the holster.
    /// The body's attach list (+0x9c: count +0x14, 0x38-byte records from +0x18 = geom id, bone,
    /// mat9 @+8, pos3 @+0x2c; see 0x46ae00 / 0x46ad00) holds the live one. The layout is trusted
    /// only once the HAND record reads back equal to the captured hand transform.
    /// </remarks>
    static void LearnLiveSword(IntPtr pb, IntPtr swordGeom, uint bone)
    {
        long now = Environment.TickCount64;
        if (now - _liveSwordAt < 100) return;
        _liveSwordAt = now;
        try
        {
            var list = (IntPtr)U32(pb + BODY_ATTACHES);
            if (!Plausible(list)) return;
            uint n = U32(list + AL_COUNT);
            if (n == 0 || n > 12) return;
            var tbl = (IntPtr)U32(Mem.Va(GEOM_TABLE));
            if (!Plausible(tbl)) return;
            uint id = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint>)Mem.Va(FN_GEOM_ID))(tbl, swordGeom);
            IntPtr rec = IntPtr.Zero;
            for (uint i = 0; i < n; i++)
            {
                var at = list + AL_RECS + (int)(i * AL_STRIDE);
                if (Mem.Readable(at, AL_STRIDE) && U32(at) == id && U32(at + 4) == bone) { rec = at; break; }
            }
            if (rec == IntPtr.Zero) return;
            var xf = new float[12];
            for (int i = 0; i < 9; i++) xf[i] = ((float*)(rec + 8))[i];
            for (int i = 0; i < 3; i++) xf[9 + i] = ((float*)(rec + 0x2c))[i];
            foreach (var v in xf) if (!float.IsFinite(v) || MathF.Abs(v) > 1000f) return;

            Attach? captured;
            bool changed;
            lock (_gate)
            {
                if (_liveSword.TryGetValue(bone, out var was) && Same(was, xf)) return;
                _liveSword[bone] = xf;
                _byBone.TryGetValue(SWORD, out var bb);
                captured = bb != null && bb.TryGetValue(bone, out var c) ? c : null;
                changed = captured == null || !Same(xf, [.. captured.Mat, .. captured.Pos]);
            }
            Win32.Log($"p2 items: the player's sword on bone {bone} LIVE: mat [{string.Join(",", xf[..9].Select(v => v.ToString("0.###")))}] "
                      + $"pos [{string.Join(",", xf[9..].Select(v => v.ToString("0.##")))}]"
                      + (captured == null ? " (nothing captured for this bone)"
                         : changed ? $" -- DIFFERS from the captured pos [{string.Join(",", captured.Pos.Select(v => v.ToString("0.##")))}]"
                                   : " -- same as captured"));

            // the layout is proven by the hand: until the live hand record matches the capture,
            // nothing read here is used
            bool proven;
            lock (_gate)
                proven = _liveSword.TryGetValue(BONE_HAND, out var hand) && _byBone.TryGetValue(SWORD, out var b2)
                         && b2.TryGetValue(BONE_HAND, out var ch) && Same(hand, [.. ch.Mat, .. ch.Pos]);
            if (!proven || !changed || bone != BONE_BACK) return;

            lock (_gate)
            {
                var a = new Attach { Name = SWORD, Geom = swordGeom, Bone = bone,
                                     Prim = captured?.Prim ?? U32(swordGeom + G_PRIM),
                                     OwnerModel = captured?.OwnerModel ?? 0 };
                Array.Copy(xf, a.Mat, 9);
                Array.Copy(xf, 9, a.Pos, 0, 3);
                if (!_byBone.TryGetValue(SWORD, out var slots)) _byBone[SWORD] = slots = [];
                slots[bone] = a;
                _swordXfVer++;
                Remember(a);
            }
            Win32.Log($"p2 items: using the LIVE sheathed sword transform for the remote bodies (v{_swordXfVer})");
        }
        catch { }
    }

    static bool Same(float[] a, float[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (MathF.Abs(a[i] - b[i]) > 0.01f) return false;
        return true;
    }

    // ── a READ-ONLY watch on the cloth: what the engine changes, on the player's and on ours ────

    static long _clothWatchAt;
    static int _clothWatchLines;
    static readonly Dictionary<IntPtr, (uint Ctl, uint Parent, uint Draw, uint Link)> _clothWas = [];

    /// <summary>
    /// Log, as it happens, every change the ENGINE makes to the player's cloth geoms and to ours.
    /// </summary>
    /// <remarks>
    /// ⚠ NOTHING IS WRITTEN. The JS is explicit that "the control word is engine bookkeeping (room
    /// lists, draw state), not a set of independent switches to flip from outside" -- and writing
    /// it is what crashed both copies (a cloth spliced into the room list with a self-referential
    /// link). Its prescribed method for exactly this kind of problem is to watch what the engine
    /// itself changes ("that is what to replicate"). The player's cloth is linked into the room's
    /// dynamic draw list and ours is not; this shows WHEN and HOW the engine changes the player's
    /// -- control word, parent, draw/room words, link -- beside the same words on our duplicate.
    /// </para>
    /// </remarks>
    public static void WatchCloth()
    {
        if (_clothWatchLines >= 40) return;
        long now = Environment.TickCount64;
        if (now - _clothWatchAt < 250) return;
        _clothWatchAt = now;
        try
        {
            var geoms = new List<(string Who, IntPtr G)>();
            lock (_gate)
            {
                foreach (var kv in _mine)
                    if (IsCloth(kv.Key) && Plausible(kv.Value.Geom)) geoms.Add(($"player {kv.Key}", kv.Value.Geom));
                foreach (var body in _owned.Values)
                    foreach (var kv in body)
                        if (IsCloth(kv.Key) && Plausible(kv.Value.Geom)) geoms.Add(($"ours   {kv.Key}", kv.Value.Geom));
            }
            foreach (var (who, g) in geoms)
            {
                if (!Mem.Readable(g + 0x3c, 0x24)) continue;
                var now4 = (U32(g + 0x3c), U32(g + 0x50), U32(g + 0x58), U32(g + 0x5c));
                if (_clothWas.TryGetValue(g, out var was) && was == now4) continue;
                _clothWas[g] = now4;
                _clothWatchLines++;
                Win32.Log($"p2 clothwatch: {who,-22} geom 0x{(nint)g:x}  ctl 0x{now4.Item1:x8}  "
                          + $"parent 0x{now4.Item2:x8}  draw/room 0x{now4.Item3:x8}  link 0x{now4.Item4:x8}");
                if (_clothWatchLines >= 40) break;
            }
        }
        catch { }
    }

    // ── the shared store: every attach transform either copy has ever captured ─────────────────

    static IEnumerable<string> have0Names(IntPtr body) =>
        _owned.TryGetValue(body, out var h) ? h.Keys : [];

    /// <summary>One line per item+bone: name|bone|model|m0..m8|p0..p2 (invariant culture), in the
    /// game folder, so both copies read and write the same file.</summary>
    static string StorePath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "p2_items.txt");

    static readonly object _storeGate = new();

    /// <summary>Save a capture so the other copy knows this item's transform.</summary>
    static void Remember(Attach a)
    {
        try
        {
            if (a.OwnerModel == 0) return;
            var c = System.Globalization.CultureInfo.InvariantCulture;
            string line = $"{a.Name}|{a.Bone}|{a.OwnerModel}|"
                          + string.Join(",", a.Mat.Select(v => v.ToString("R", c))) + "|"
                          + string.Join(",", a.Pos.Select(v => v.ToString("R", c)));
            lock (_storeGate)
            {
                var have = File.Exists(StorePath) ? File.ReadAllLines(StorePath).ToList() : [];
                if (have.Contains(line)) return;
                string key = $"{a.Name}|{a.Bone}|";
                have.RemoveAll(l => l.StartsWith(key, StringComparison.Ordinal));
                have.Add(line);
                File.WriteAllLines(StorePath, have);
            }
        }
        catch { }
    }

    /// <summary>The stored records for a model, the first record per name.</summary>
    static List<Attach> Stored(uint model)
    {
        var list = new List<Attach>();
        try
        {
            string[] lines;
            lock (_storeGate) lines = File.Exists(StorePath) ? File.ReadAllLines(StorePath) : [];
            var c = System.Globalization.CultureInfo.InvariantCulture;
            var st = System.Globalization.NumberStyles.Float;
            foreach (var l in lines)
            {
                var f = l.Split('|');
                if (f.Length != 5 || !uint.TryParse(f[1], out var bone) || !uint.TryParse(f[2], out var mdl)) continue;
                if (mdl != model) continue;
                var m = f[3].Split(',');
                var p = f[4].Split(',');
                if (m.Length != 9 || p.Length != 3) continue;
                var a = new Attach { Name = f[0], Bone = bone, OwnerModel = mdl };
                bool ok = true;
                for (int k = 0; k < 9 && ok; k++) ok = float.TryParse(m[k], st, c, out a.Mat[k]);
                for (int k = 0; k < 3 && ok; k++) ok = float.TryParse(p[k], st, c, out a.Pos[k]);
                if (ok && !list.Any(x => x.Name == a.Name)) list.Add(a);
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// Stored items for this model that this copy never captured, each paired with an item object
    /// of that name found in this copy's own memory.
    /// </summary>
    static List<Attach> FromStore(uint model, List<Attach> already, List<string> owned)
    {
        var res = new List<Attach>();
        var stored = Stored(model);
        lock (_gate)
            stored.RemoveAll(a => _mine.ContainsKey(a.Name) || owned.Contains(a.Name)
                                  || already.Any(x => x.Name == a.Name));
        foreach (var a in stored)
        {
            var g = FindItemGeom(a.Name);
            if (g == IntPtr.Zero)
            {
                StoreWhy($"\"{a.Name}\" (model {model}) is known from the shared store, but no item "
                         + "object of that name is in this copy's memory");
                continue;
            }
            a.Geom = g;
            a.Prim = U32(g + G_PRIM);
            res.Add(a);
            Win32.Log($"p2 items: \"{a.Name}\" for model {model}: transform from the shared store, "
                      + $"object found in this copy's memory (geom 0x{(nint)g:x})");
        }
        return res;
    }

    static readonly HashSet<string> _storeWhy = [];

    static void StoreWhy(string why)
    {
        lock (_gate) if (!_storeWhy.Add(why)) return;
        Win32.Log("p2 items: " + why);
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    static extern int ReadProcessMemory(IntPtr proc, IntPtr at, byte* buf, nint len, out nint got);

    /// <summary>
    /// An item geom named <paramref name="name"/>: memory is searched for objects whose vtable is
    /// one of the item classes already captured, and each hit's base geom name is checked.
    /// </summary>
    /// <remarks>
    /// ⚠ CRASH-SAFE READS ONLY. A region can be freed between asking about it and reading it, and an
    /// access violation is not catchable in .NET -- so everything is copied out with
    /// ReadProcessMemory on our own process, which fails with an error instead of faulting.
    /// ⚠ VALIDATED BEFORE IT IS RETURNED: vtable is an item class, the base geom points back at the
    /// object (+0x60), and the geom's name matches. Our own duplicates are never returned.
    /// </remarks>
    static readonly Dictionary<string, IntPtr> _foundGeom = [];
    static readonly Dictionary<string, long> _missAt = [];

    /// <summary>Names waiting for the background search, and whether it is running.</summary>
    static readonly HashSet<string> _searchWant = [];
    static bool _searching;
    static int _searchGen;
    static int _foundGen;

    /// <summary>Bumped whenever the background search finds an item: bodies given before it get a second pass.</summary>
    public static int FoundGen => Volatile.Read(ref _foundGen);

    /// <summary>
    /// A found item geom, or zero -- NEVER searches here. A name not known yet is handed to the
    /// background search (at most once per name per level; a miss is retried after 20 s).
    /// </summary>
    /// <remarks>
    /// ⚠ NOT ON THE GAME THREAD (2026-12-09, C07): each search reads all of memory (~700-850 ms), one per
    /// name, and a ninja switch to a model this copy never wore asked for four -- the game froze ~3 s per
    /// switch once the give moved to the game thread (it froze the drawing before that). One background
    /// pass now looks for every wanted name at once, and <see cref="FoundGen"/> tells the bodies to
    /// take what it found.
    /// </remarks>
    static IntPtr FindItemGeom(string name)
    {
        long now = Environment.TickCount64;
        bool start;
        lock (_gate)
        {
            if (_foundGeom.TryGetValue(name, out var g) && Plausible(g)
                && U32((IntPtr)U32(g + G_RESOURCE) + 0) != 0) return g;
            if (_missAt.TryGetValue(name, out var at) && now - at < 20000) return IntPtr.Zero;
            _searchWant.Add(name);
            start = !_searching;
            if (start) _searching = true;
        }
        if (start)
        {
            try { new Thread(SearchLoop) { IsBackground = true, Name = "p2 item search", Priority = ThreadPriority.BelowNormal }.Start(); }
            catch (Exception e) { lock (_gate) _searching = false; Win32.Log("p2 items: could not start the memory search: " + e.Message); }
        }
        return IntPtr.Zero;
    }

    /// <summary>The background search: every wanted name in one pass, until nothing more is wanted.</summary>
    static void SearchLoop()
    {
        try
        {
            while (true)
            {
                HashSet<string> names;
                int gen;
                lock (_gate)
                {
                    if (_searchWant.Count == 0) { _searching = false; return; }
                    names = [.. _searchWant];
                    _searchWant.Clear();
                    gen = _searchGen;
                }
                long t = Environment.TickCount64;
                var found = SearchItemGeoms(names);
                long ms = Environment.TickCount64 - t;
                bool any = false;
                lock (_gate)
                {
                    if (gen != _searchGen) continue;              // the level changed under it: stale
                    long at = Environment.TickCount64;
                    foreach (var n in names)
                    {
                        if (found.TryGetValue(n, out var g)) { _foundGeom[n] = g; any = true; }
                        else _missAt[n] = at;
                    }
                }
                Win32.Log($"p2 items: searched memory (background) for {names.Count} item(s) in {ms} ms -> "
                          + string.Join(", ", names.Select(n => found.TryGetValue(n, out var g)
                                                                    ? $"\"{n}\" 0x{(nint)g:x}" : $"\"{n}\" not found")));
                if (any) Interlocked.Increment(ref _foundGen);
            }
        }
        catch (Exception e)
        {
            lock (_gate) _searching = false;
            Win32.Log("p2 items: the background memory search threw " + e.Message);
        }
    }

    static Dictionary<string, IntPtr> SearchItemGeoms(HashSet<string> names)
    {
        var res = new Dictionary<string, IntPtr>();
        int maxLen = names.Count == 0 ? 0 : names.Max(n => n.Length);
        try
        {
            var vts = new HashSet<uint>();
            HashSet<IntPtr> ours;
            lock (_gate)
            {
                foreach (var a in _mine.Values)
                {
                    var own = (IntPtr)U32(a.Geom + G_RESOURCE);
                    uint vt = Plausible(own) ? U32(own) : 0;
                    if (vt != 0 && Rtti.Name(vt).Contains("Item", StringComparison.OrdinalIgnoreCase)) vts.Add(vt);
                }
                ours = [.. _owned.Values.SelectMany(d => d.Values).Select(o => o.Geom)
                        .Concat(_retired.SelectMany(r => r.Items).Select(o => o.Geom))];
            }
            if (vts.Count == 0) { StoreWhy("no item class captured yet to search memory by"); return res; }

            var proc = GetCurrentProcess();
            const int CHUNK = 0x10000;
            var buf = new byte[CHUNK + 8];
            var nb = new byte[64];
            fixed (byte* b = buf)
            fixed (byte* n = nb)
            {
                foreach (var (rb, rs) in Scan.Regions())
                {
                    for (int off = 0; off < rs; off += CHUNK)
                    {
                        int len = Math.Min(CHUNK, rs - off);
                        if (ReadProcessMemory(proc, rb + off, b, len, out var got) == 0 || got < 8) continue;
                        for (int k = 0; k + 8 <= (int)got; k += 4)
                        {
                            if (!vts.Contains(*(uint*)(b + k))) continue;
                            var obj = rb + off + k;
                            var geom = (IntPtr)(*(uint*)(b + k + O_GEOM));
                            if (!Plausible(geom) || ours.Contains(geom)) continue;
                            if (ReadProcessMemory(proc, geom + G_RESOURCE, n, 16, out var g2) == 0 || g2 < 16) continue;
                            if (*(uint*)n != (uint)(nint)obj) continue;
                            var np = (IntPtr)(*(uint*)(n + (G_NAME - G_RESOURCE)));
                            if (!Plausible(np) || ReadProcessMemory(proc, np, n, 63, out var g3) == 0) continue;
                            int ln = 0;
                            while (ln < (int)g3 && n[ln] != 0) ln++;
                            if (ln == 0 || ln > maxLen) continue;
                            var nm = new string((sbyte*)n, 0, ln);
                            if (names.Contains(nm) && !res.ContainsKey(nm))
                            {
                                res[nm] = geom;
                                if (res.Count == names.Count) return res;      // all of them: done early
                            }
                        }
                    }
                }
            }
        }
        catch (Exception e) { Win32.Log("p2 items: memory search threw " + e.Message); }
        return res;
    }

    /// <summary>
    /// Show a duplicated weapon whose source was in IS_HIDE, through the engine's own SetState.
    /// </summary>
    /// <remarks>
    /// Retail 0x51f030, read instruction by instruction: <c>cmp edi,[esi+0x50]; je return-1</c>
    /// (no-op on an unchanged state); state 1 -> case 0x51f10b (clears its own animation flags,
    /// no use of the CCom* argument); then <c>call 0x4fb1b0</c>, which is
    /// <c>!(baseGeom.ctrl &amp; 0x400)</c>; state 2 + shown -> slot 21 MakeInactive, any other
    /// state + hidden -> slot 22 MakeActive; then <c>[esi+0x50] = state</c>; <c>ret 8</c>.
    /// ⚠ Called only when slot 99 IS 0x51f030 -- ZGROUP's slot 99 is not a function at all
    /// (0xc51c4000), and a native fault cannot be caught in .NET.
    /// </remarks>
    static bool ShowHiddenWeapon(IntPtr dup, IntPtr dg, string name)
    {
        var fn = U32((IntPtr)U32(dup) + SLOT_SET_STATE * 4);
        if (fn != SET_STATE_WEAPON)
        {
            Win32.Log($"p2 items: \"{name}\" is hidden in its source, but slot 99 is 0x{fn:x}, not "
                      + "ZItemWeapon::SetState -- left to the old treatment");
            return false;
        }
        var set = (delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr, byte>)(IntPtr)fn;
        uint st0 = U32(dup + O_ITEM_STATE), cw0 = U32(dg + G_CTRL);
        byte okHide = set(dup, IS_HIDE, IntPtr.Zero);
        uint cw1 = U32(dg + G_CTRL);
        byte okShow = set(dup, IS_NORMAL, IntPtr.Zero);
        uint st2 = U32(dup + O_ITEM_STATE), cw2 = U32(dg + G_CTRL);
        Win32.Log($"p2 items: \"{name}\" was hidden in its source (IS_HIDE) -- the engine's SetState: "
                  + $"state {st0} ctrl 0x{cw0:x} -> HIDE({okHide}) ctrl 0x{cw1:x} -> NORMAL({okShow}) "
                  + $"state {st2} ctrl 0x{cw2:x}");
        if ((cw2 & CTRL_VALIDATOR_BAD) != 0)
        {
            // the draw-entry walk asserts on 0x400, so never leave it attached with it set
            W32(dg + G_CTRL, cw2 & ~CTRL_VALIDATOR_BAD);
            Win32.Log($"p2 items: \"{name}\" still carried 0x400 after MakeActive -- cleared by hand as before");
        }
        return true;
    }

    /// <summary>Read-only: a group's piece count and its first/last pieces' words.</summary>
    static string Pieces(IntPtr obj)
    {
        try
        {
            ushort n = Mem.Readable(obj + 0x48, 2) ? *(ushort*)(obj + 0x48) : (ushort)0;
            string One(int off)
            {
                var g = (IntPtr)U32(obj + off);
                if (!Plausible(g)) return $"+0x{off:x}=0x{(nint)g:x}";
                return $"+0x{off:x}=0x{(nint)g:x}[ctl 0x{U32(g + G_CTRL):x} prim {U32(g + 0x68)} "
                       + $"draw/dyn 0x{U32(g + 0x58):x} owner 0x{U32(g + 0x60):x} parent 0x{U32(g + 0x50):x}]";
            }
            return $"pieces {n} {One(0x3c)} {One(0x40)} baseCtl 0x{U32((IntPtr)U32(obj + 4) + G_CTRL):x}";
        }
        catch { return "(unreadable)"; }
    }

    /// <summary>Read-only: the fields doc §8 says decide whether an item draws.</summary>
    static string ItemState(IntPtr item, IntPtr geom)
    {
        try
        {
            uint st = U32(item + 0x50), rt = U32(item + 0x54), pt = U32(item + 0xbc);
            uint states = Plausible((IntPtr)pt) ? U32((IntPtr)pt + 0x64) : 0;
            string use = "";
            if (Plausible((IntPtr)states))
            {
                // the state array is read as pointers; the current state's use-geom is the one asked
                uint sp = U32((IntPtr)states + (int)Math.Min(st, 16u) * 4);
                if (Plausible((IntPtr)sp))
                    use = $" state[{st}]->useGeom 0x{U32((IntPtr)sp + 0x4c):x} onlyVisible {(Mem.Readable((IntPtr)sp + 0x50, 1) ? *(byte*)((IntPtr)sp + 0x50) : 0)}";
            }
            ushort draw = Mem.Readable(geom + 0x58, 2) ? *(ushort*)(geom + 0x58) : (ushort)0;
            return $"state {st} rTemplate 0x{rt:x} pTemplate 0x{pt:x} states 0x{states:x}{use} "
                   + $"geomCtl 0x{U32(geom + G_CTRL):x} draw {draw} prim {U32(geom + G_PRIM)}";
        }
        catch { return "(unreadable)"; }
    }
}
