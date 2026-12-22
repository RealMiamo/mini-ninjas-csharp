using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MiniNinjas.Overlay.Console;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// Every samurai on the level has ONE health, held by the server: a hit in either copy is a hit
/// in both, and `respawn samurais` brings them all back.
/// </summary>
/// <remarks>
/// ⚠ WHO IS WHO ACROSS COPIES: the actor's base geom's POOL ID (0x45be30 on the geom table
/// [0x883ff8], the id the attach list keys on). Both copies load the same level files in the same
/// order, so a level-authored actor gets the same id in both; the model id (geom +0x68) travels
/// with it and a mismatch is refused, so a drifted id can never hurt the wrong samurai.
/// <para>
/// ⚠ HEALTH ONLY GOES DOWN, and the SERVER keeps the lowest any copy reported (per level, per
/// "epoch"). A copy reports an actor when ITS OWN copy of that actor lost health -- whoever hit
/// it -- and applies the server's value whenever its own is higher: SetHitpoints (ZFFActor slot
/// 385), and at zero Die (slot 351) if the engine did not already kill it. A respawn starts a new
/// epoch: the server forgets the level's table, and every copy runs Resurrect (slot 353) and
/// refills to GetMaxHitpoints (slot 388). Reports from an older epoch are ignored, so a hit in
/// flight cannot kill a freshly respawned samurai.
/// </para>
/// <para>
/// Actors are found where every character body steps: slot 160 (P2Body's step watch), vtable
/// 0x78adf4. Slots are the prototype PDB's, which match retail 415/415 for this class.
/// </para>
/// </remarks>
internal static unsafe class EnemyHp
{
    const uint VT_ZFFACTOR = 0x78adf4, CUR_LEVEL = 0x9deb1c, GEOM_TABLE = 0x883ff8, FN_GEOM_ID = 0x45be30;
    const int SLOT_IS_DEAD = 220, SLOT_DIE = 351, SLOT_RESURRECT = 353,
              SLOT_SET_HP = 385, SLOT_GET_HP = 386, SLOT_GET_MAX_HP = 388;
    const int GEOM = 0x4, GEOM_BACKLINK = 0x60, GEOM_PRIM = 0x68;
    const int MAX_ACTORS = 512;

    sealed class Act
    {
        public uint Id, Prim; public float LastHp = float.NaN; public bool Said, Hidden;
        /// <summary>First seen, or last back at full health (a checkpoint was loaded): the session's table is simply its state.</summary>
        public long Born = Environment.TickCount64;
        /// <summary>Since when the server has it lower / higher than it is here (0 = it does not).</summary>
        public long LowAt, HighAt;
    }

    // game thread only
    static readonly Dictionary<IntPtr, Act> _acts = [];
    static int _lvl = int.MinValue;
    static long _nextTick;

    // shared with the network thread
    static readonly object _gate = new();
    static readonly Dictionary<uint, (uint Prim, float Hp)> _server = [];
    static int _serverLvl = int.MinValue, _ep, _wantEp = -1;
    static bool _localRespawn, _adopt = true, _gotTable;
    static long _levelAt, _askedAt;
    static int _applied, _reported, _killed;

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    /// <summary>A character body just stepped: keep it if it is a ZFFActor.</summary>
    public static void See(IntPtr actor)
    {
        try
        {
            if (!Plausible(actor) || *(uint*)actor != VT_ZFFACTOR) return;
            if (_acts.Count >= MAX_ACTORS || _acts.ContainsKey(actor)) return;
            _acts[actor] = new Act();
        }
        catch { }
    }

    /// <summary>The actors seen this level that have an id, for EnemySync. (Game thread.)</summary>
    internal static List<(IntPtr A, uint Id, uint Prim)> Known()
    {
        var l = new List<(IntPtr, uint, uint)>();
        foreach (var (a, act) in _acts)
            if (act.Id != 0 && Live(a)) l.Add((a, act.Id, act.Prim));
        return l;
    }

    internal static bool LivePublic(IntPtr a) => Live(a);
    internal static bool IsDeadPublic(IntPtr a) { try { return IsDead(a); } catch { return true; } }
    internal static IntPtr ScriptOfPublic(IntPtr a) => ScriptOf(a);

    // ── for EnemyHits (the hits themselves) ────────────────────────────────────────────────────
    internal static bool Replaying { set => _replaying = value; }
    internal static float HpPublic(IntPtr a) => GetHp(a);
    /// <summary>Its health now; the drop up to here is the hits' to tell (not "ehp"'s).</summary>
    internal static float TakeHit(IntPtr a)
    {
        float hp = GetHp(a);
        if (_acts.TryGetValue(a, out var act) && float.IsFinite(hp)) act.LastHp = hp;
        return hp;
    }
    /// <summary>The server has this samurai at this health.</summary>
    internal static void ServerSaid(uint id, uint prim, float hp)
    {
        if (hp < 0f) return;
        lock (_gate) if (!_server.TryGetValue(id, out var had) || hp < had.Hp) _server[id] = (prim, hp);
    }
    /// <summary>Flash and health only, as a copy that just shows it plays a hit.</summary>
    internal static void HitHere(IntPtr a, float dmg, int type)
    {
        if (Replay(a, dmg, flash: true, type: type) || !(dmg > 0f)) return;
        // no soldier script (a boss): the flash only, its health is set by Settle
        foreach (int o in (int[])[0x740, 0x748, 0x74c])
        {
            if (!Mem.Readable(a + o, 4)) continue;
            var s = (IntPtr)(*(uint*)(a + o));
            if (Plausible(s)) { Flash(a, s); return; }
        }
    }
    /// <summary>After another player's hit: exactly the server's health (the engine may take more or less). Its health now.</summary>
    internal static float Settle(IntPtr a, float target)
    {
        float after = GetHp(a);
        if (after > target + 0.01f)
        {
            if (target > 0f || !Replay(a, after, flash: false)) SetHp(a, target);       // dead there: dead here
        }
        else if (after < target - 0.01f && after > 0f && !IsDead(a)) SetHp(a, target);
        return TakeHit(a);
    }
    static (uint, uint) Ident(IntPtr a) =>
        Live(a) && _acts.TryGetValue(a, out var act) && Identify(a, act) ? (act.Id, act.Prim) : (0u, 0u);
    static IntPtr Find(uint id, uint prim)
    {
        foreach (var (a, act) in _acts) if (act.Id == id) return act.Prim == prim && Live(a) ? a : IntPtr.Zero;
        return IntPtr.Zero;
    }
    internal static int LevelPublic => _lvl;
    internal static long LevelAt => _levelAt;
    internal static bool HiddenPublic(IntPtr a) => _acts.TryGetValue(a, out var act) && act.Hidden;

    static bool Live(IntPtr a)
    {
        if (!Plausible(a) || !Mem.Readable(a, GEOM + 4)) return false;
        try
        {
            if (*(uint*)a != VT_ZFFACTOR) return false;
            var g = (IntPtr)(*(uint*)(a + GEOM));
            if (!Plausible(g) || !Mem.Readable(g + GEOM_BACKLINK, 12)) return false;
            return *(uint*)(g + GEOM_BACKLINK) == (uint)(nint)a;
        }
        catch { return false; }
    }

    static IntPtr Slot(IntPtr a, int slot)
    {
        var vt = (IntPtr)(*(uint*)a);
        var fn = (IntPtr)(*(uint*)(vt + slot * 4));
        return Plausible(fn) ? fn : IntPtr.Zero;
    }

    static float GetHp(IntPtr a) => ((delegate* unmanaged[Thiscall]<IntPtr, float>)Slot(a, SLOT_GET_HP))(a);
    static float GetMax(IntPtr a) => ((delegate* unmanaged[Thiscall]<IntPtr, float>)Slot(a, SLOT_GET_MAX_HP))(a);
    static bool IsDead(IntPtr a) => ((delegate* unmanaged[Thiscall]<IntPtr, byte>)Slot(a, SLOT_IS_DEAD))(a) != 0;
    static bool _settingHp;
    static void SetHp(IntPtr a, float v)
    {
        _settingHp = true;
        try { ((delegate* unmanaged[Thiscall]<IntPtr, float, void>)Slot(a, SLOT_SET_HP))(a, v); }
        finally { _settingHp = false; }
    }
    static void Die(IntPtr a) => ((delegate* unmanaged[Thiscall]<IntPtr, void>)Slot(a, SLOT_DIE))(a);
    static void Resurrect(IntPtr a) => ((delegate* unmanaged[Thiscall]<IntPtr, void>)Slot(a, SLOT_RESURRECT))(a);

    static int _rushLog;
    static void Rush(IntPtr a)
    {
        try
        {
            var sc = ScriptOf(a);
            if (sc == IntPtr.Zero || !Mem.Readable(sc + 0x100, 4)) return;
            var task = (IntPtr)(*(uint*)(sc + 0x100));
            if (!Plausible(task) || !Mem.Readable(task, 0x14)) return;
            string cls = Rtti.Name(*(uint*)task);
            if (!cls.Contains("ZActorDie")) { if (_rushLog++ < 3) Win32.Log($"enemy hp: script+0x100 is '{cls}', not ZActorDie -- not rushed"); return; }
            var fn = (IntPtr)(*(uint*)((IntPtr)(*(uint*)task) + 5 * 4));
            ((delegate* unmanaged[Thiscall]<IntPtr, int, void>)fn)(task, 1);
            // and its die info's m_bInstantKill (ZActorDie +0x14 m_Info, +4): no death animation
            if (Mem.Readable(task + 0x18, 1)) *(byte*)(task + 0x18) = 1;
            // and no orbs: they were collected when it really died (m_Info.iOrbToDrop, +0x14 +0xc)
            if (Mem.Readable(task + 0x20, 4)) *(int*)(task + 0x20) = 0;
            if (_rushLog++ < 3) Win32.Log($"enemy hp: skipped the death of actor 0x{(nint)a:x} AFTER the kill (task 0x{(nint)task:x}, "
                                          + $"state {*(int*)(task + 8)}, rushed={*(byte*)(task + 0x10)}, instant={*(byte*)(task + 0x18)})");
        }
        catch { }
    }

    const int SLOT_SET_VISIBLE = 364;
    static readonly Dictionary<IntPtr, long> _unhide = [];
    static int _hideLog;
    const int SLOT_IS_VISIBLE = 363;
    static bool IsVisible(IntPtr a)
    {
        try { return ((delegate* unmanaged[Thiscall]<IntPtr, byte>)Slot(a, SLOT_IS_VISIBLE))(a) != 0; } catch { return true; }
    }
    static void SetVisible(IntPtr a, bool on)
    {
        try { ((delegate* unmanaged[Thiscall]<IntPtr, int, void>)Slot(a, SLOT_SET_VISIBLE))(a, on ? 1 : 0); } catch { }
    }

    static int Level() => Mem.Readable(Mem.Va(CUR_LEVEL), 4) ? *(int*)Mem.Va(CUR_LEVEL) : -1;

    static bool Identify(IntPtr a, Act act)
    {
        if (act.Id != 0) return true;
        var tbl = (IntPtr)(*(uint*)Mem.Va(GEOM_TABLE));
        var g = (IntPtr)(*(uint*)(a + GEOM));
        if (!Plausible(tbl) || !Plausible(g)) return false;
        act.Id = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint>)Mem.Va(FN_GEOM_ID))(tbl, g);
        act.Prim = *(uint*)(g + GEOM_PRIM);
        return act.Id != 0;
    }

    /// <summary>On the player's engine step: report, apply, respawn.</summary>
    public static void Tick()
    {
        long now = Environment.TickCount64;
        // ⚠ THE HITS EVERY FRAME: one waiting for the 100 ms round is a flash and a flinch that come late
        if (_lvl == Level()) try { EnemyHits.Tick(_lvl, _ep, Ident, Find); } catch { }
        if (now < _nextTick) return;
        _nextTick = now + (_gotTable ? 100 : 0);     // every frame until the table is here
        try
        {
            int lvl = Level();
            if (lvl != _lvl)
            {
                // a new level: new actors, new ids
                _acts.Clear();
                _unhide.Clear();
                EnemyHits.Reset();
                _lvl = lvl;
                lock (_gate) { _server.Clear(); _serverLvl = lvl; _ep = 0; _wantEp = -1; _adopt = true; _gotTable = false; }
                _levelAt = Environment.TickCount64;
                _askedAt = 0;
                return;
            }

            // ask for the table at once, and again every 300 ms until it has come
            bool have;
            lock (_gate) have = _gotTable;
            if (!have && MpClient.InSession && Environment.TickCount64 - _askedAt > 300)
            {
                _askedAt = Environment.TickCount64;
                MpClient.AskEnemyTable(lvl);
            }

            bool respawn; int ep;
            Dictionary<uint, (uint Prim, float Hp)> srv;
            lock (_gate)
            {
                respawn = _localRespawn || _wantEp > _ep;
                if (_wantEp > _ep) _ep = _wantEp;
                _localRespawn = false;
                ep = _ep;
                srv = _serverLvl == lvl ? new(_server) : [];
            }
            if (respawn) RespawnAll();

            foreach (var (ha, until) in _unhide.ToList())
                if (Environment.TickCount64 >= until)
                {
                    _unhide.Remove(ha);
                    if (Live(ha)) SetVisible(ha, true);
                    if (_acts.TryGetValue(ha, out var hid)) hid.Hidden = false;
                }

            // ⚠ A JOINING COPY HIDES EVERY SAMURAI UNTIL THE SESSION'S TABLE ARRIVES (up to 4 s):
            // the table came ~2 s after joining, and a samurai already dead was seen alive meanwhile
            bool waiting;
            lock (_gate) waiting = !_gotTable;
            bool hideAll = MpClient.InSession && MpClient.PeerCount > 0 && waiting
                           && Environment.TickCount64 - _levelAt < 4000;
            foreach (var (a, act) in _acts)
                if (hideAll && !act.Hidden && Live(a))
                {
                    SetVisible(a, false);
                    act.Hidden = true;
                    _unhide[a] = long.MaxValue;          // shown again once the table says it lives
                    if (_hideLog++ < 2)
                        Win32.Log($"enemy hp: hid actor 0x{(nint)a:x} until the session's table arrives; visible now = {IsVisible(a)}");
                }
            if (!hideAll)
                foreach (var (ha, until) in _unhide.ToList())
                    if (until == long.MaxValue)
                    {
                        // the table is here (or it took too long): living ones come back now,
                        // ones it says are dead stay hidden while the engine frees the animal
                        bool dead = _acts.TryGetValue(ha, out var ac) && srv.TryGetValue(ac.Id, out var sv) && sv.Hp <= 0f;
                        _unhide[ha] = Environment.TickCount64 + (dead ? 5000 : 0);
                    }

            var report = new List<(uint Id, uint Prim, float Hp)>();
            foreach (var (a, act) in _acts.ToList())
            {
                if (!Live(a)) { _acts.Remove(a); continue; }
                if (!Identify(a, act)) continue;
                float hp = GetHp(a);
                if (!float.IsFinite(hp)) continue;
                if (float.IsNaN(act.LastHp)) act.LastHp = hp;
                if (hp < act.LastHp - 0.01f) report.Add((act.Id, act.Prim, MathF.Max(0f, hp)));
                else if (hp > act.LastHp + 1f) act.Born = now;                  // healed: a checkpoint was loaded
                act.LastHp = hp;
                bool fresh = now - act.Born < 3000 || now - _levelAt < 6000;

                // ⚠ NEVER ON ONE ALREADY DEAD HERE: a defeated samurai's health can come back up
                // while the engine finishes with it (it frees an animal), and "killing" it again
                // fought the engine -- seen once at 15:46:33 from this copy's OWN report.
                if (srv.TryGetValue(act.Id, out var s) && hp > s.Hp + 0.01f && !IsDead(a))
                {
                    if (s.Prim != act.Prim)
                    {
                        if (!act.Said)
                        {
                            act.Said = true;
                            Win32.Log($"enemy hp: actor id {act.Id} is model {act.Prim} here but {s.Prim} on the server -- not applied");
                        }
                        continue;
                    }
                    // ⚠ THE HIT ITSELF IS ON ITS WAY ("ehits", a moment before or after the table): it is
                    // played as the hit it was. Only one that never came is made up for here.
                    if (EnemyHits.On && !fresh)
                    {
                        if (act.LowAt == 0) act.LowAt = now;
                        if (now - act.LowAt < 300) continue;
                    }
                    // just joined / just loaded: that is simply its health, nobody is hitting it now
                    if (fresh && s.Hp > 0f) { SetHp(a, s.Hp); act.LastHp = GetHp(a); _applied++; continue; }
                    // ⚠ DEAD BEFORE WE EVER SAW IT HURT (it died before this player joined): it must
                    // not be seen dying -- hidden while the engine kills it and frees the animal.
                    // ⚠ ONLY THEN: one blow that kills it from full health looks the same in the numbers,
                    // and the samurai the other player cut down just vanished here (2026-12-16 15:26:12)
                    float maxHp = GetMax(a);
                    if (fresh && s.Hp <= 0f && float.IsFinite(maxHp) && hp >= maxHp - 0.01f)
                    {
                        if (!act.Hidden) SetVisible(a, false);
                        act.Hidden = true;
                        _unhide[a] = Environment.TickCount64 + 5000;
                        // ⚠ SKIP ITS DEATH: hiding did not stop the death being drawn, and rushing the
                        // death task BEFORE the kill did nothing (17:50 -- the kill starts the task
                        // afresh). So it is done right after the kill, below.
                        Win32.Log($"enemy hp: actor {act.Id} was already dead in the session -- hidden while it becomes an animal (visible = {IsVisible(a)})");
                    }
                    // the engine's own damage first: the hit reaction, and at zero the real death
                    bool skipDeath = s.Hp <= 0f && act.Hidden;
                    bool replayed = Replay(a, hp - s.Hp, flash: !skipDeath);
                    if (skipDeath) Rush(a);
                    float after = GetHp(a);
                    if (after > s.Hp + 0.01f)
                    {
                        // the engine took less (a block, hit-stun, a multiplier): make up the rest
                        if (!replayed) SetHp(a, MathF.Max(s.Hp, 0f));
                        else if (s.Hp > 0f) SetHp(a, s.Hp);
                    }
                    if (s.Hp <= 0f)
                    {
                        _killed++;
                        if (_killed <= 5) Win32.Log($"enemy hp: actor {act.Id} (model {act.Prim}) killed -- the other player got it"
                                                    + (replayed ? $" (as a real hit: hp {hp:0.#} -> {after:0.#})" : " (no hit captured yet: health set)"));
                    }
                    else if (_applied < 5)
                        Win32.Log($"enemy hp: actor {act.Id} hit by the other player: {hp:0.#} -> {s.Hp:0.#}"
                                  + (replayed ? $" (as a real hit, engine took it to {after:0.#})" : " (no hit captured yet: health set, no reaction)"));
                    act.LastHp = GetHp(a);
                    act.LowAt = 0;
                    _applied++;
                    continue;
                }
                act.LowAt = 0;
                // ⚠ LOWER HERE THAN ON THE SERVER (our hit never got there): told as plain health, as before
                if (EnemyHits.On && srv.TryGetValue(act.Id, out var sh) && sh.Prim == act.Prim && hp < sh.Hp - 0.01f && !EnemyHits.Waiting(act.Id))
                {
                    if (act.HighAt == 0) act.HighAt = now;
                    else if (now - act.HighAt > 1000) { act.HighAt = 0; report.Add((act.Id, act.Prim, MathF.Max(0f, hp))); }
                }
                else act.HighAt = 0;
            }

            if (report.Count > 0 && MpClient.InSession)
            {
                _reported += report.Count;
                MpClient.SendEnemyHp(lvl, ep, report);
                lock (_gate)
                    foreach (var r in report)
                        if (!_server.TryGetValue(r.Id, out var had) || r.Hp < had.Hp) _server[r.Id] = (r.Prim, r.Hp);
            }
        }
        catch { }
    }

    // ── the other player's hit, as a REAL hit: the samurai SCRIPT's damage handler ─────────────
    //
    // ⚠ NOT ZFFActor::OnDamageInfo (0x5ab4d0): it never fires in retail. The trace (16:06, the author)
    // showed every hit lowering health from 0x6e0cf0 -- CPPScript::ZSoldier's damage handler, slot
    // 38 of every samurai script class (ZSoldier 0x7b5ebc, ZSamurai 0x7bba14, ZSnowbossSamurai
    // 0x7b0a44), reached from OnCommand (slot 1). thiscall(script, SDamageInfo&): script+0x40 is the
    // actor (m_pBaseThis), +0x119 m_bInvulnerable, +0x140 m_pLastDamageOwner; it resolves the
    // attacker REF at info+0 (0x4f8f60), and sets health = GetHitpoints - info+0x28. The script
    // is ZFFActor+0x73c m_pSoldierScript. So the engine itself plays the reaction, the death and
    // the animal. A ref is an object's geom pool id (GetRef 0x4f8f40), so a hit is built with OUR
    // player as the attacker when none has been captured yet.
    const int SCRIPT_OF_ACTOR = 0x73c, SCRIPT_ACTOR = 0x40, SLOT_SCRIPT_DAMAGE = 38;
    /// <summary>
    /// ⚠ THE RED FLASH IS NOT PART OF THE SCRIPT'S HANDLER: ZFFActor::OnDamageInfo (0x5ab4d0) starts it
    /// just before it hands the hit to the script -- ActivateDamageFlash(1, 0, 0), slot 88 -- and only
    /// while the script's switch +0xc2 is on. A replayed hit goes straight to the script, so it has to
    /// ask for the flash itself (the author 2026-12-16: "they do the get hit animations but not the red").
    /// </summary>
    const int SLOT_DAMAGE_FLASH = 88;
    public const int SCRIPT_FLASHES = 0xc2;
    const uint FN_SCRIPT_DAMAGE = 0x6e0cf0, FN_GET_REF = 0x4f8f40;
    const int INFO_SIZE = 0x40, INFO_TYPE = 8, INFO_DAMAGE = 0x28;
    static readonly IntPtr _tmpl = Marshal.AllocHGlobal(INFO_SIZE), _buf = Marshal.AllocHGlobal(INFO_SIZE);
    static bool _haveTmpl, _replaying, _tmplIsPlayer;
    static int _tmplLog, _replayLog, _flashes;

    public static void Install()
    {
        try
        {
            bool ok = CtxHook.Attach(Mem.Va(FN_SCRIPT_DAMAGE), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnScriptDamage);
            // ⚠ THE SAME ANIMAL IN EVERY COPY: the freed animal is a RANDOM pick from the
            // samurai's die-effect list (0x617bd0: count = list vt+0x14, index = (int)(rand * count)
            // at 0x617c10, list vt+0x34(index) at 0x617c18). Each copy rolled its own. The index is
            // replaced by (the samurai's shared id) mod count, so every copy picks the same one.
            bool d1 = CtxHook.Attach(Mem.Va(FN_DIE_EFFECT_LOOKUP), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnDieEffectLookup);
            bool d2 = CtxHook.Attach(Mem.Va(AT_ANIMAL_INDEX), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnAnimalIndex);
            Win32.Log($"enemy hp: same animal in every copy: lookup {d1}, index {d2}");
            Win32.Log(ok ? $"enemy hp: watching the samurai script's damage handler 0x{FN_SCRIPT_DAMAGE:x}"
                         : "enemy hp: could NOT watch the samurai damage handler -- hits are built from scratch");
        }
        catch (Exception e) { Win32.Log("enemy hp: " + e.Message); }
    }

    /// <summary>A samurai is being hit here: keep a copy of the hit (ours preferred) to replay.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnScriptDamage(Regs* r)
    {
        try
        {
            if (_replaying) return;
            var info = *(IntPtr*)CtxHook.Arg(r, 1);
            if (!Plausible(info) || !Mem.Readable(info, INFO_SIZE)) return;
            float dmg = *(float*)(info + INFO_DAMAGE);
            if (!float.IsFinite(dmg) || dmg <= 0f) return;
            uint attRef = *(uint*)info;
            var att = attRef == 0 ? IntPtr.Zero : ((delegate* unmanaged[Cdecl]<uint, IntPtr>)Mem.Va(0x4f8f60))(attRef);
            var pb = P2Body.PlayerBodyPublic();
            bool mine = pb != IntPtr.Zero && (att == pb || att == (IntPtr)(*(uint*)(pb + GEOM)));
            if (_tmplIsPlayer && !mine) return;
            Buffer.MemoryCopy((void*)info, (void*)_tmpl, INFO_SIZE, INFO_SIZE);
            _haveTmpl = true;
            _tmplIsPlayer |= mine;
            if (_tmplLog < 4)
            {
                _tmplLog++;
                var w = (uint*)info;
                Win32.Log($"enemy hp: captured a hit on a samurai ({(mine ? "OURS" : $"attacker 0x{(nint)att:x}, player 0x{(nint)pb:x}")}): "
                          + $"type {w[2]}, damage {dmg:0.#}, words " + string.Join(" ", Enumerable.Range(0, INFO_SIZE / 4).Select(i => w[i].ToString("x"))));
            }
        }
        catch { }
    }

    const uint FN_DIE_EFFECT_LOOKUP = 0x66d310, AT_ANIMAL_INDEX = 0x617c15;
    static IntPtr _dying;
    static int _animalLog;

    /// <summary>0x66d310(gameData, actor, &amp;info): which samurai is about to be freed.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnDieEffectLookup(Regs* r)
    {
        try { _dying = *(IntPtr*)CtxHook.Arg(r, 1); } catch { _dying = IntPtr.Zero; }
    }

    /// <summary>At 0x617c15 eax is the random animal index and [esp+0xc] the list's size.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnAnimalIndex(Regs* r)
    {
        try
        {
            var a = _dying;
            _dying = IntPtr.Zero;
            if (!Plausible(a) || !Mem.Readable(a, 8) || *(uint*)a != VT_ZFFACTOR) return;
            var esp = (IntPtr)(r->EspAtSave + 4);
            int count = *(int*)(esp + 0xc);
            if (count <= 1 || count > 64) return;
            var tbl = (IntPtr)(*(uint*)Mem.Va(GEOM_TABLE));
            var g = (IntPtr)(*(uint*)(a + GEOM));
            if (!Plausible(tbl) || !Plausible(g)) return;
            uint id = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, uint>)Mem.Va(FN_GEOM_ID))(tbl, g);
            if (id == 0) return;
            int was = (int)r->Eax;
            r->Eax = (uint)(id % (uint)count);
            if (_animalLog++ < 6) Win32.Log($"enemy hp: samurai {id} becomes animal {r->Eax} of {count} (the dice said {was})");
        }
        catch { }
    }

    static IntPtr ScriptOf(IntPtr a)
    {
        if (!Mem.Readable(a + SCRIPT_OF_ACTOR, 4)) return IntPtr.Zero;
        var s = (IntPtr)(*(uint*)(a + SCRIPT_OF_ACTOR));
        if (!Plausible(s) || !Mem.Readable(s, SCRIPT_ACTOR + 4)) return IntPtr.Zero;
        return *(uint*)(s + SCRIPT_ACTOR) == (uint)(nint)a ? s : IntPtr.Zero;   // its own back-pointer
    }

    /// <summary>The red flash of a hit, as the game starts it (0.2 s, fades by itself).</summary>
    internal static void Flash(IntPtr a, IntPtr script)
    {
        try
        {
            if (!Mem.Readable(script + SCRIPT_FLASHES, 1) || *(byte*)(script + SCRIPT_FLASHES) == 0) return;
            var fn = (IntPtr)(*(uint*)((IntPtr)(*(uint*)a) + SLOT_DAMAGE_FLASH * 4));
            if (!Plausible(fn)) return;
            ((delegate* unmanaged[Thiscall]<IntPtr, float, float, float, void>)fn)(a, 1f, 0f, 0f);
            if (_flashes++ < 3) Win32.Log($"enemy hp: red flash on actor 0x{(nint)a:x} for the other player's hit");
        }
        catch { }
    }

    /// <summary>Hit this actor for <paramref name="dmg"/> through its own script, as a real hit.</summary>
    /// <param name="flash">The red flash too: not for one that was dead before we joined (it is hidden).</param>
    /// <param name="type">What kind of hit (it decides how it dies), or -1 for the last one seen here.</param>
    static bool Replay(IntPtr a, float dmg, bool flash = true, int type = -1)
    {
        if (!(dmg > 0f)) return false;
        try
        {
            var script = ScriptOf(a);
            if (script == IntPtr.Zero) return false;
            var fn = (IntPtr)(*(uint*)((IntPtr)(*(uint*)script) + SLOT_SCRIPT_DAMAGE * 4));
            if (!Plausible(fn)) return false;
            if (_haveTmpl) Buffer.MemoryCopy((void*)_tmpl, (void*)_buf, INFO_SIZE, INFO_SIZE);
            else
            {
                // nobody hit anything here yet: our player as the attacker, everything else zero
                new Span<byte>((void*)_buf, INFO_SIZE).Clear();
                var pb = P2Body.PlayerBodyPublic();
                if (pb != IntPtr.Zero) *(uint*)_buf = ((delegate* unmanaged[Thiscall]<IntPtr, uint>)Mem.Va(FN_GET_REF))(pb);
                *(uint*)(_buf + INFO_TYPE) = 1;
            }
            *(float*)(_buf + INFO_DAMAGE) = dmg;
            if (type >= 0) *(int*)(_buf + INFO_TYPE) = type;
            if (flash) Flash(a, script);
            _replaying = true;
            try { ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, void>)fn)(script, _buf); }
            finally { _replaying = false; }
            if (_replayLog < 6)
            {
                _replayLog++;
                Win32.Log($"enemy hp: replayed a {dmg:0.#} hit through script 0x{(nint)script:x} (fn 0x{(nint)fn:x}, "
                          + (_haveTmpl ? "captured hit" : "built hit") + ")");
            }
            return true;
        }
        catch { _replaying = false; return false; }
    }

    static void RespawnAll()
    {
        int back = 0, filled = 0;
        foreach (var (a, act) in _acts.ToList())
        {
            if (!Live(a)) continue;
            try
            {
                if (IsDead(a)) { Resurrect(a); back++; }
                float max = GetMax(a);
                if (float.IsFinite(max) && max > 0f) { SetHp(a, max); filled++; }
                act.LastHp = GetHp(a);
            }
            catch { }
        }
        lock (_gate) _server.Clear();
        EnemyHits.Reset();
        Win32.Log($"enemy hp: respawn -- {back} brought back, {filled} refilled (epoch {_ep})");
        DevConsole.Log($"samurais respawned: {back} brought back to life, {filled} at full health");
    }

    // ── from the network thread ────────────────────────────────────────────────────────────────

    /// <summary>The hits players landed: "ehits" {lvl, ep, h:[by, n, id, prim, type, dx, dy, dz, drop, hp, ...]}.</summary>
    public static void FromServerHits(int lvl, int ep, double[]? h)
    {
        if (h == null) return;
        lock (_gate) if (lvl != _serverLvl || ep != _ep) return;        // another level, or before a respawn
        EnemyHits.FromServer(h);
    }

    /// <summary>The server's table for a level: "ehps" {lvl, ep, e:[id,prim,hp,...]}.</summary>
    /// <param name="hits">This server takes the hits themselves too ("ehit").</param>
    public static void FromServer(int lvl, int ep, float[]? e, bool hits = false)
    {
        EnemyHits.ServerTakesHits(hits);
        lock (_gate)
        {
            if (lvl != _serverLvl) return;
            _gotTable = true;
            // just arrived on this level: the session's epoch is simply where it is, not a respawn
            if (_adopt) { _adopt = false; if (ep > _ep) _ep = ep; }
            if (ep > _ep) { _wantEp = Math.Max(_wantEp, ep); return; }   // a respawn we missed: do it first
            if (ep < _ep || e == null) return;
            for (int i = 0; i + 2 < e.Length; i += 3)
            {
                uint id = (uint)e[i];
                var v = ((uint)e[i + 1], e[i + 2]);
                if (!_server.TryGetValue(id, out var had) || v.Item2 < had.Hp) _server[id] = v;
            }
        }
    }

    /// <summary>The server started a new epoch for a level: everyone respawns.</summary>
    public static void ServerRespawn(int lvl, int ep)
    {
        lock (_gate)
        {
            if (lvl != _serverLvl || ep <= _ep) return;
            _adopt = false;
            _wantEp = Math.Max(_wantEp, ep);
        }
    }

    // ── the console ──────────────────────────────────────────────────────────────────────────

    public static void Run(string[] a)
    {
        string what = a.Length > 1 ? a[1].ToLowerInvariant() : "";
        if (what is not ("samurais" or "samurai" or "enemies"))
        {
            DevConsole.Log("usage: respawn samurais");
            return;
        }
        if (MpClient.InSession)
        {
            MpClient.SendEnemyRespawn(_lvl);
            DevConsole.Log("asking the server to respawn every samurai on this level, for everyone");
        }
        else
        {
            lock (_gate) _localRespawn = true;
            DevConsole.Log("respawning every samurai on this level");
        }
    }

    public static string Status()
    {
        int dead = 0;
        foreach (var a in _acts.Keys) try { if (Live(a) && IsDead(a)) dead++; } catch { }
        int known; lock (_gate) known = _server.Count;
        return $"enemy hp: {_acts.Count} actor(s) seen on level {_lvl}, {dead} dead; server knows {known}, epoch {_ep}; "
             + $"reported {_reported}, applied {_applied}, killed {_killed}";
    }
}
