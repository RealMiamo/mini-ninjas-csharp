using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// DEV PROBE: which effects the game looks up by NAME, and from where -- to find the jump-slam hit,
/// the weapon swing effects and the like for the other player's body.
/// </summary>
/// <remarks>
/// The ninja switch's sparkle + smoke is the level effect "ChangeCharacter", found through
/// 0x422dc0(resourceMgr, name, &amp;ref) (ZNinjaChangeCharacter's constructor). Logging every name
/// that function is asked for -- once per (name, caller) -- names the rest of them and gives the
/// code that fires each. Left out of release builds (SHIP_BUILD).
/// </remarks>
internal static unsafe class FxProbe
{
    const uint FN_FIND_BY_NAME = 0x422dc0;
    static readonly HashSet<(string, uint)> _seen = [];
    static int _logs;

    public static void Install()
    {
#if !SHIP_BUILD
        try
        {
            bool ok = CtxHook.Attach(Mem.Va(FN_FIND_BY_NAME), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnFind);
            Win32.Log(ok ? "fx probe: logging effect lookups by name (0x422dc0)" : "fx probe: could not hook 0x422dc0");
        }
        catch (Exception e) { Win32.Log("fx probe: " + e.Message); }
        try
        {
            // ZTrailObj::ClassCommand = vtable 0x77d11c slot 69 (proto_vtable): the weapon swing trail
            var cc = (IntPtr)(*(uint*)Mem.Va(VT_TRAIL + 69 * 4));
            bool ok = CtxHook.Attach(cc, (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnTrailCommand);
            Win32.Log(ok ? $"fx probe: logging weapon-trail commands (ZTrailObj::ClassCommand 0x{(nint)cc:x})" : "fx probe: could not hook the trail commands");
        }
        catch (Exception e) { Win32.Log("fx probe trail: " + e.Message); }
        try
        {
            bool ok = CtxHook.Attach(Mem.Va(0x54ffa0), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&OnMatFx);
            Win32.Log(ok ? "fx probe: logging material-effect lookups (0x54ffa0)" : "fx probe: could not hook 0x54ffa0");
        }
        catch (Exception e) { Win32.Log("fx probe matfx: " + e.Message); }
        // (the render-path probes -- 0x470430 / 0x471ba0 / 0x477560 / 0x477650 / 0x477810 -- found the frozen model's
        // root on 2026-11-23 and are no longer installed: they ran inside the renderer every frame)
#endif
    }

    static int _blkLogs, _blkCalls;
    static IntPtr _blkKey;

    static IntPtr PoolGeom(ushort idx)
    {
        if (idx == 0) return IntPtr.Zero;
        var p = (IntPtr)Rd(Mem.Va(0x883ff8));
        if ((nint)p < 0x10000) return IntPtr.Zero;
        p = (IntPtr)Rd(p + 0xc); if ((nint)p < 0x10000) return IntPtr.Zero;
        p = (IntPtr)Rd(p + 0xc); if ((nint)p < 0x10000) return IntPtr.Zero;
        return p + idx * 0x70 - 0x70;
    }

    static ushort PoolIndexOf(IntPtr g)
    {
        var p = (IntPtr)Rd(Mem.Va(0x883ff8));
        if ((nint)p < 0x10000) return 0;
        p = (IntPtr)Rd(p + 0xc); p = (IntPtr)Rd(p + 0xc);
        if ((nint)p < 0x10000 || (nint)g < (nint)p) return 0;
        long d = (nint)g - (nint)p;
        return d % 0x70 == 0 && d / 0x70 < 0xfffe ? (ushort)(d / 0x70 + 1) : (ushort)0;
    }

    static string GeomLine(IntPtr g) =>
        (nint)g < 0x10000 || !Mem.Readable(g, 0x70) ? "-" :
        $"0x{(nint)g:x} {Describe(g)} ctl 0x{Rd(g + 0x3c):x} parent 0x{Rd(g + 0x50):x} {Describe((IntPtr)Rd(g + 0x50))} next#{(ushort)Rd(g + 0x5c)} owner {Describe((IntPtr)Rd(g + 0x60))} pool#{PoolIndexOf(g)}";

    /// <summary>
    /// 0x477560(table, keyObj): the camera's per-key block. It collects the key's child chain (first =
    /// [key+0x40], next = pool index at geom +0x5c). When our body is in it, log the link that leads there.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnBlock(Regs* r)
    {
        try
        {
            if (!P2Body.AnyBody) return;
            if (_blkLogs > 6) return;
            var key = *(IntPtr*)CtxHook.Arg(r, 1);
            if ((nint)key < 0x10000 || !Mem.Readable(key, 0x70)) return;
            if (key != _blkKey) { _blkKey = key; if (_blkCalls++ < 4) Win32.Log($"fx probe: block key {GeomLine(key)}; first child 0x{Rd(key + 0x40):x}"); }
            var prev = IntPtr.Zero;
            var g = (IntPtr)Rd(key + 0x40);
            for (int n = 0; n < 4000 && (nint)g >= 0x10000 && Mem.Readable(g, 0x70); n++)
            {
                if (P2Body.BodyState(g) != 0)
                {
                    _blkLogs++;
                    var grp = P2Body.GroupOfBodyGeom(g);
                    var gg = Plausible(grp) ? (IntPtr)Rd(grp + 4) : IntPtr.Zero;
                    Win32.Log($"fx probe: OUR BODY is child #{n} of block key 0x{(nint)key:x} {Describe(key)}\n"
                              + $"  body : {GeomLine(g)}\n  prev : {GeomLine(prev)}\n  group: {GeomLine(gg)}\n  key  : {GeomLine(key)}\n"
                              + $"  ptr->body: key+0x40 0x{Rd(key + 0x40):x}, prev next# {(prev == IntPtr.Zero ? 0 : (ushort)Rd(prev + 0x5c))} vs body pool# {PoolIndexOf(g)}");
                    return;
                }
                prev = g;
                g = PoolGeom((ushort)Rd(g + 0x5c));
            }
        }
        catch { }
    }

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;

    static long _cdLast;
    static int _cdLogs;

    /// <summary>The cell's STORED block ([cell+0xb0]: count, ?, count2, items at +0x10 stride 0x60, geom at item+0x4c,
    /// baked matrix at item+0): is the player in it, is our body, and where does each baked copy sit vs live?</summary>
    static void DumpCached(IntPtr cell)
    {
        long now = Environment.TickCount64;
        if (_cdLogs > 60 || now - _cdLast < 1000) return;
        var blk = (IntPtr)Rd(cell + 0xb0);
        if (!Plausible(blk) || !Mem.Readable(blk, 0x10)) return;
        uint n0 = Rd(blk), n1 = Rd(blk + 4), n2 = Rd(blk + 8);
        uint tot = n0 + n2;
        if (tot == 0 || tot > 0x800) return;
        var pg = P2Body.PlayerGeomPublic();
        var sb = new System.Text.StringBuilder();
        bool any = false;
        for (uint i = 0; i < tot; i++)
        {
            var it = blk + 0x10 + (int)(i * 0x60);
            if (!Mem.Readable(it, 0x60)) break;
            var g = (IntPtr)Rd(it + 0x4c);
            string who = g == pg && pg != IntPtr.Zero ? "PLAYER" : P2Body.BodyState(g) switch { 1 => "BODY following", 2 => "BODY STUCK", _ => "" };
            if (who.Length == 0) continue;
            any = true;
            var f = (float*)it; var gf = (float*)g;
            sb.Append($"\n  {who} item #{i} 0x{(nint)it:x}: baked {f[9]:0},{f[10]:0},{f[11]:0}  geom local {gf[9]:0},{gf[10]:0},{gf[11]:0}  +0x50 0x{Rd(it + 0x50):x}");
        }
        _cdLast = now; _cdLogs++;
        Win32.Log($"fx probe: cell 0x{(nint)cell:x} USES its stored block 0x{(nint)blk:x} ({n0}/{n1}/{n2} items){(any ? sb.ToString() : " -- neither the player nor a body in it")}");
    }

    static long _srcLast;
    static int _srcLogs;
    static IntPtr _srcBuf;

    /// <summary>
    /// The room bake's three sources (ZRenderEntryRoom ctor -> 0x474250): ranges vt+0x220 ([room+0x118]),
    /// vt+0x21c ([room+0x11c]) and vt+0x224 (each child object of the room root via 0x4fcf90). Which one holds
    /// our body, our group, and the player?
    /// </summary>
    static void SourcesOf(IntPtr room)
    {
        try
        {
            if (Rtti.Name(Rd(room)) != "ZROOM") return;
            if (_srcBuf == IntPtr.Zero) _srcBuf = Mem.Alloc(0x4000 + 16);
            var pg = P2Body.PlayerGeomPublic();
            var body = IntPtr.Zero;
            var sb = new System.Text.StringBuilder($"fx probe: room 0x{(nint)room:x} bake sources:");
            var vt = (IntPtr)Rd(room);
            foreach (var (name, slot) in new[] { ("vt+0x220 [+0x118]", 0x220), ("vt+0x21c [+0x11c]", 0x21c), ("vt+0x224 children", 0x224) })
            {
                // each returns pairs (first, last) of pool geoms; vt+0x220 runs first and its end feeds the next in the ctor,
                // here each is asked alone
                var fn = (IntPtr)Rd(vt + slot);
                var end = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr>)fn)(room, _srcBuf, _srcBuf + 0x4000);
                int pairs = (int)(((nint)end - (nint)_srcBuf) / 8);
                if (pairs < 0 || pairs > 0x800) { sb.Append($"\n  {name}: ? ({pairs})"); continue; }
                int nGeoms = 0; var hits = new System.Text.StringBuilder();
                for (int p = 0; p < pairs; p++)
                {
                    uint a = Rd(_srcBuf + p * 8) & ~7u, b = Rd(_srcBuf + p * 8 + 4) & ~7u;
                    if (b < a) continue;
                    nGeoms += (int)((b - a) / 0x70) + 1;
                    for (uint g = a; g <= b; g += 0x70)
                    {
                        var gp = (IntPtr)g;
                        if (gp == pg) hits.Append($" PLAYER(range {p} 0x{a:x}..0x{b:x})");
                        else if (P2Body.BodyState(gp) != 0) { body = gp; hits.Append($" BODY(range {p} 0x{a:x}..0x{b:x} = pool#{PoolIndexOf((IntPtr)a)}..#{PoolIndexOf((IntPtr)b)})"); }
                        else if (Mem.Readable(gp + 0x6c, 4) && Describe(gp).Contains("P2Group")) hits.Append($" OUR GROUP(range {p})");
                    }
                }
                sb.Append($"\n  {name}: {pairs} ranges, {nGeoms} geoms;{(hits.Length > 0 ? hits.ToString() : " none of ours or the player's")}");
            }
            // the children walk, child by child: which object's range brings our body in?
            var rootG = (IntPtr)Rd(room + 0x3c);
            sb.Append($"\n  room root geom 0x{(nint)rootG:x} {Describe(rootG)}");
            Win32.Log(sb.ToString());
        }
        catch (Exception e) { Win32.Log("fx probe sources: " + e.Message); }
    }

    static long _bkLastA, _bkLastB;
    static IntPtr _pgNow;
    static int _bkLogs;

    /// <summary>A block (count n0, ?, count n2, items at +0x10 stride 0x60, geom at item+0x4c, baked position at
    /// item+0x24): our bodies' items in it, their baked position vs where we want them. Empty if none.</summary>
    static string BodiesIn(IntPtr blk)
    {
        if (!Plausible(blk) || !Mem.Readable(blk, 0x10)) return "";
        uint n0 = Rd(blk), n2 = Rd(blk + 8), tot = n0 + n2;
        if (tot == 0 || tot > 0x800) return "";
        var sb = new System.Text.StringBuilder();
        for (uint i = 0; i < tot; i++)
        {
            var it = blk + 0x10 + (int)(i * 0x60);
            if (!Mem.Readable(it, 0x60)) break;
            var g = (IntPtr)Rd(it + 0x4c);
            int st = P2Body.BodyState(g);
            var f = (float*)(it + 0x24);
            if (st == 0)
            {
                if (g == _pgNow && _pgNow != IntPtr.Zero) sb.Append($"\n    PLAYER item #{i}/{tot} 0x{(nint)it:x}: baked {f[0]:0},{f[1]:0},{f[2]:0}, live {WorldOf(g)}");
                continue;
            }
            sb.Append($"\n    {(st == 2 ? "STUCK" : "following")} body item #{i}/{tot} 0x{(nint)it:x}: baked {f[0]:0},{f[1]:0},{f[2]:0}, want {P2Body.WantOf(g)}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// 0x477810(table, &amp;{cell,..}, ...): a cell's draw. It takes the block on the cell's RENDER ENTRY (+0xb8) if
    /// there is one, else the cell's own (0x477650, [cell+0xb0]). Which holds our body, and how old is its copy?
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnCellDraw(Regs* r)
    {
        try
        {
            if (!P2Body.AnyBody || _bkLogs > 200) return;
            _pgNow = P2Body.PlayerGeomPublic();
            var ap = *(IntPtr*)CtxHook.Arg(r, 4);     // [esp+0x64] after sub esp,0x54 = the 4th argument
            if (!Plausible(ap) || !Mem.Readable(ap, 8)) return;
            var cell = (IntPtr)Rd(ap);
            if (!Plausible(cell) || !Mem.Readable(cell, 0xc0)) return;
            long now = Environment.TickCount64;
            // B: the cell's own stored block
            var blkB = (IntPtr)Rd(cell + 0xb0);
            if (now - _bkLastB > 600)
            {
                string b = BodiesIn(blkB);
                if (b.Length > 0) { _bkLastB = now; _bkLogs++; Win32.Log($"fx probe: cell 0x{(nint)cell:x} own block [+0xb0] 0x{(nint)blkB:x}:{b}"); }
            }
            if (now - _srcLast > 2000 && _srcLogs < 30) { _srcLast = now; _srcLogs++; SourcesOf(cell); }
            // A: the block on the cell geom's render entry
            var cg = (IntPtr)Rd(cell + 4);
            if (!Plausible(cg) || !Mem.Readable(cg + 0x58, 2)) return;
            ushort id = *(ushort*)(cg + 0x58);
            if (id == 0) return;
            var rend = ((delegate* unmanaged[Cdecl]<IntPtr>)Mem.Va(0x463b60))();
            if (!Plausible(rend) || !Mem.Readable(rend + 0x34cd8 + id * 4, 4)) return;
            var ent = (IntPtr)Rd(rend + 0x34cd8 + id * 4);
            if (!Plausible(ent) || !Mem.Readable(ent + 0xb8, 4)) return;
            var blkA = (IntPtr)Rd(ent + 0xb8);
            if (now - _bkLastA > 600)
            {
                string a = BodiesIn(blkA);
                if (a.Length > 0) { _bkLastA = now; _bkLogs++; Win32.Log($"fx probe: cell 0x{(nint)cell:x} {Describe(cell)} geom {Describe(cg)} ENTRY {Rtti.Name(Rd(ent))} 0x{(nint)ent:x} +0xb8 block 0x{(nint)blkA:x} ({Rd(blkA)}/{Rd(blkA + 4)}/{Rd(blkA + 8)}) USED INSTEAD:{a}"); }
            }
        }
        catch { }
    }

    static IntPtr _wBuf;

    /// <summary>The geom's own local position (+0x24) and the world position 0x430520 builds from it and its parents.</summary>
    static string WorldOf(IntPtr g)
    {
        try
        {
            if ((nint)g < 0x10000 || !Mem.Readable(g, 0x70)) return "-";
            if (_wBuf == IntPtr.Zero) _wBuf = Mem.Alloc(0x40);
            ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, void>)Mem.Va(0x430520))(g, _wBuf, _wBuf + 0x24);
            var l = (float*)(g + 0x24); var w = (float*)(_wBuf + 0x24);
            return $"local {l[0]:0},{l[1]:0},{l[2]:0} world(0x430520) {w[0]:0},{w[1]:0},{w[2]:0}";
        }
        catch { return "?"; }
    }

    static IntPtr _rbBuf;
    static int _rbLogs, _rbPlain;
    static long _rbLast;

    /// <summary>
    /// 0x477650(table, cell, flag): a cell's CACHED static block ([cell+0xb0]). On a rebuild, ask the cell's own
    /// pool-range walker 0x50b9c0 what it holds, and whether the player's geom or one of our bodies is in it.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnRoomBlock(Regs* r)
    {
        try
        {
            if (!P2Body.AnyBody) return;
            if (_rbLogs > 200) return;
            long now = Environment.TickCount64;
            if (now - _rbLast < 700) return;
            var cell = *(IntPtr*)CtxHook.Arg(r, 1);
            if (!Plausible(cell) || !Mem.Readable(cell, 0x130)) return;
            if (Rd(cell + 0xb0) != 0) { DumpCached(cell); return; }
            if (_rbBuf == IntPtr.Zero) _rbBuf = Mem.Alloc(0x2000 + 16);
            var end = ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr, IntPtr, IntPtr>)Mem.Va(0x50b9c0))(cell, _rbBuf, _rbBuf + 0x2000);
            int n = (int)(((nint)end - (nint)_rbBuf) / 4);
            if (n < 0 || n > 0x800) return;
            var pg = P2Body.PlayerGeomPublic();
            int pAt = -1; var bodies = new System.Text.StringBuilder();
            for (int i = 0; i < n; i++)
            {
                var g = (IntPtr)Rd(_rbBuf + i * 4);
                if (g == pg) pAt = i;
                else if (P2Body.BodyState(g) != 0) bodies.Append($"\n  OUR BODY at #{i}: {GeomLine(g)}\n    {WorldOf(g)}; want {P2Body.WantOf(g)}");
            }
            if (bodies.Length == 0 && _rbPlain++ >= 3) return;
            _rbLogs++; _rbLast = now;
            uint first = n > 0 ? Rd(_rbBuf) : 0, last = n > 0 ? Rd(_rbBuf + (n - 1) * 4) : 0;
            Win32.Log($"fx probe: cell 0x{(nint)cell:x} {Describe(cell)} rebuilds its static block: {n} geoms, pool 0x{first:x}..0x{last:x} (#{PoolIndexOf((IntPtr)first)}..#{PoolIndexOf((IntPtr)last)}); "
                      + $"player {WorldOf(pg)}; player geom 0x{(nint)pg:x} pool#{PoolIndexOf(pg)} {(pAt >= 0 ? $"IN at #{pAt}" : "not in it")} ctl 0x{Rd(pg + 0x3c):x} (skip bits 0x{Rd(pg + 0x3c) & 0x202c00:x}) owner {Describe((IntPtr)Rd(pg + 0x60))} 0x{Rd(pg + 0x60):x} +0x64 0x{Rd(pg + 0x64):x}; main room 0x{(nint)P2Body.MainRoomPublic():x}{bodies}");
        }
        catch { }
    }

    static int _xfPlayer, _xfHealthy, _xfStuck;
    static readonly HashSet<string> _bSeen = [];
    static int _bLogs;

    /// <summary>
    /// 0x470430 (the frame builder): which LIST (and so which camera call site) carries the player's and our
    /// bodies' items, and whether each item is fresh (on the stack) or cached (on the heap).
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnBuilder(Regs* r)
    {
        try
        {
            if (!P2Body.AnyBody) return;
            if (_bLogs > 60) return;
            uint ret = *(uint*)CtxHook.Arg(r, 0);
            var pg = P2Body.PlayerGeomPublic();
            for (int n = 1; n <= 6; n++)
            {
                var list = *(IntPtr*)CtxHook.Arg(r, n);
                if ((nint)list < 0x10000 || !Mem.Readable(list + 0x5884, 4)) continue;
                int count = *(int*)(list + 0x5884);
                if (count <= 0 || count > 0x800 || !Mem.Readable(list + 0x3004, count * 4)) continue;
                for (int i = 0; i < count; i++)
                {
                    var item = (IntPtr)(*(uint*)(list + 0x3004 + i * 4));
                    if ((nint)item < 0x10000 || !Mem.Readable(item + 0x4c, 4)) continue;
                    var g = (IntPtr)(*(uint*)(item + 0x4c));
                    if ((nint)g < 0x10000) continue;
                    string who = pg != IntPtr.Zero && g == pg ? "PLAYER" : P2Body.BodyState(g) switch { 1 => "BODY following", 2 => "BODY STUCK", _ => "" };
                    if (who.Length == 0) continue;
                    bool stack = (uint)(nint)item < 0x02000000;      // the game's stacks sit low; heap items high
                    string key = $"{who}|{ret:x}|{n}|{(stack ? "stack" : "heap")}";
                    lock (_bSeen) if (!_bSeen.Add(key)) continue;
                    _bLogs++;
                    Win32.Log($"fx probe: {who}: builder called from 0x{ret:x}, list = arg {n} 0x{(nint)list:x} ({count} items), item #{i} 0x{(nint)item:x} ({(stack ? "FRESH, stack" : "CACHED, heap")})");
                }
            }
        }
        catch { }
    }

    /// <summary>0x471ba0(entry, item): the builder copies the ITEM's cached matrix into the entry -- dump the item.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnEntryXf(Regs* r)
    {
        try
        {
            if (!P2Body.AnyBody) return;
            var entry = (IntPtr)r->Ecx;
            var item = *(IntPtr*)CtxHook.Arg(r, 1);
            if ((nint)entry < 0x10000 || (nint)item < 0x10000 || !Mem.Readable(entry + 0xa4, 4) || !Mem.Readable(item, 0x80)) return;
            var g = (IntPtr)(*(uint*)(entry + 0xa4));
            if ((nint)g < 0x10000) return;                  // (a 0 here matched a 0 player geom: bogus dumps)
            string who;
            var pgx = P2Body.PlayerGeomPublic();
            if (pgx != IntPtr.Zero && g == pgx) { if (_xfPlayer++ != 0) return; who = "PLAYER"; }
            else
            {
                int st = P2Body.BodyState(g);
                if (st == 0) return;
                if (st == 1) { if (_xfHealthy++ != 0) return; who = "BODY (following)"; }
                else { if (_xfStuck++ != 0) return; who = "BODY (STUCK)"; }
            }
            var sb = new System.Text.StringBuilder($"fx probe: {who} entry 0x{(nint)entry:x} geom 0x{(nint)g:x} item 0x{(nint)item:x}; caller 0x{*(uint*)CtxHook.Arg(r, 0):x}\n  item:");
            for (int o = 0; o < 0x80; o += 4) { if (o % 0x20 == 0) sb.Append($"\n   +0x{o:x2}"); sb.Append($" {*(uint*)(item + o):x8}"); }
            Win32.Log(sb.ToString());
        }
        catch { }
    }

    static readonly HashSet<(uint, uint, uint)> _matSeen = [];
    static int _matLogs;

    /// <summary>0x54ffa0(mgr, type, material, entry): the material-effect table (slam cloud, weapon hits...).</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnMatFx(Regs* r)
    {
        try
        {
            if (_matLogs > 200) return;
            uint ret = *(uint*)CtxHook.Arg(r, 0);
            uint type = *(uint*)CtxHook.Arg(r, 1), mat = *(uint*)CtxHook.Arg(r, 2), entry = *(uint*)CtxHook.Arg(r, 3);
            lock (_matSeen) if (!_matSeen.Add((type, entry, ret))) return;
            _matLogs++;
            Win32.Log($"fx probe: material effect type {type} material {mat} entry {entry} from 0x{ret:x}");
        }
        catch { }
    }

    const uint VT_TRAIL = 0x77d11c;
    static readonly HashSet<(uint, uint)> _trailSeen = [];
    static int _trailLogs;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnTrailCommand(Regs* r)
    {
        try
        {
            if (_trailLogs > 120) return;
            uint ret = *(uint*)CtxHook.Arg(r, 0);
            uint cmd = *(uint*)CtxHook.Arg(r, 1) & 0xffff;
            var self = (IntPtr)r->Ecx;
            lock (_trailSeen) if (!_trailSeen.Add((cmd, ret))) return;
            _trailLogs++;
            Win32.Log($"fx probe: trail 0x{(nint)self:x} {Describe(self)} got command {cmd} from 0x{ret:x}; parent {Describe((IntPtr)Rd(self + 0x50))}");
        }
        catch { }
    }

    static uint Rd(IntPtr a) => Mem.Readable(a, 4) ? *(uint*)a : 0u;

    /// <summary>"Class \"name\"" of an object or geom (RTTI at +0, name at +0x6c).</summary>
    public static string Describe(IntPtr g)
    {
        try
        {
            if ((nint)g < 0x10000 || !Mem.Readable(g, 0x70)) return "-";
            uint vt = *(uint*)g;
            string cls = vt > 0x700000 && vt < 0x900000 ? Rtti.Name(vt) : "";
            string name = "";
            uint np = *(uint*)(g + 0x6c);
            if (np > 0x10000 && np < 0x7ff00000 && Mem.Readable((IntPtr)np, 2))
            {
                var b = (byte*)np; int n = 0;
                while (n < 48 && b[n] >= 0x20 && b[n] < 0x7f) n++;
                if (n > 0) name = new string((sbyte*)b, 0, n);
            }
            return $"{cls} \"{name}\"";
        }
        catch { return "?"; }
    }

    /// <summary>An effect object's state, for comparing the engine's own fire with our replay.</summary>
    public static string FxState(IntPtr fx)
    {
        try
        {
            if ((nint)fx < 0x10000 || !Mem.Readable(fx, 4)) return "-";
            var g = fx;
            string cls = Rtti.Name(*(uint*)fx);
            // an object holds its base geom at +0x0c on some classes; report both if it looks like a geom
            var f = (float*)g;
            return $"{cls} ctl 0x{Rd(g + 0x3c):x} pos {f[9]:0},{f[10]:0},{f[11]:0} +0x58 0x{Rd(g + 0x58):x} parent {Describe((IntPtr)Rd(g + 0x50))}";
        }
        catch { return "?"; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnFind(Regs* r)
    {
        try
        {
            if (_logs > 300) return;
            uint ret = *(uint*)CtxHook.Arg(r, 0);
            var np = *(IntPtr*)CtxHook.Arg(r, 1);
            if ((nint)np < 0x10000 || !Mem.Readable(np, 2)) return;
            var b = (byte*)np; int n = 0;
            while (n < 80 && Mem.Readable(np + n, 1) && b[n] >= 0x20 && b[n] < 0x7f) n++;
            if (n == 0) return;
            string name = new((sbyte*)b, 0, n);
            lock (_seen) if (!_seen.Add((name, ret))) return;
            _logs++;
            Win32.Log($"fx probe: \"{name}\" looked up from 0x{ret:x}");
        }
        catch { }
    }
}
