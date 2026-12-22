using MiniNinjas.Overlay.Hooking;
using MiniNinjas.Overlay.Mp;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The command table. Each entry is a name, one line of help, and what it does.
/// </summary>
/// <remarks>
/// The JS console has 51 commands; they come across in batches. The ones here first are the ones
/// that prove the plumbing — that a command can read the game's memory, call into it, and report
/// back — because everything else is a variation on those three.
/// </remarks>
internal static unsafe class Commands
{
    /// <param name="Owner">The mod connection that added it (ModApi); null for the console's own.</param>
    sealed record Cmd(string Name, string Help, Action<string[]> Run, object? Owner = null);

    /// <summary>Scene index for each chapter start. No C05; sub-areas and bosses omitted.</summary>
    internal static readonly Dictionary<string, int> Levels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["menu"] = 1, ["frontend"] = 1, ["c01"] = 2, ["c02"] = 3, ["c03"] = 4, ["c04"] = 6,
        ["c06"] = 7, ["c07"] = 9, ["c08"] = 11, ["c09"] = 12, ["c10"] = 15, ["c11"] = 16,
        ["c12"] = 18, ["c13"] = 19, ["c14"] = 21, ["c15"] = 22,
        // ⚠ EVERY SCENE, by the game's own name (the scene table at 0x8332c4, `_Main.gms` dropped):
        // index = table position + 2. The short names above reach only each chapter's first scene;
        // these also reach the boss chambers and second areas.
        ["c01_ninjavillage"] = 2, ["c02_leavinghome"] = 3, ["c03_earthcastle"] = 4,
        ["c03_bosschamber"] = 5, ["c04_greatrivercanyon"] = 6, ["c06_bridgelake"] = 7,
        ["c06_hauntedforrest"] = 8, ["c07_night_castle"] = 9, ["c07_bosschamber"] = 10,
        ["c08_grassyhills"] = 11, ["c09_floodedvalley"] = 12, ["c09_watercastle"] = 13,
        ["c09_bossfight"] = 14, ["c10_winterrange"] = 15, ["c11_snowcastle"] = 16,
        ["c11_snowcastle_bosschamber"] = 17, ["c12_snowcanyon"] = 18, ["c13_volcanos_shadow"] = 19,
        ["c13_the_big_jump"] = 20, ["c14_final_approach"] = 21, ["c15_firecastle"] = 22,
        ["c15_firecastle_bosschamber"] = 23,
    };

    /// <summary>A level by any spelling: exact, without underscores, or "forest" for the game's "Forrest".</summary>
    internal static bool TryLevel(string name, out int index)
    {
        if (Levels.TryGetValue(name, out index)) return true;
        string Norm(string s) => s.ToLowerInvariant().Replace("_", "").Replace("-", "").Replace("forest", "forrest");
        var want = Norm(name);
        foreach (var kv in Levels)
            if (Norm(kv.Key) == want) { index = kv.Value; return true; }
        return false;
    }

    static readonly List<Cmd> _cmds = [];
    public static int Count => _cmds.Count;

    static void Add(string name, string help, Action<string[]> run) { if (!NotShipped.Contains(name)) _cmds.Add(new Cmd(name, help, run)); }

    /// <summary>
    /// The commands of the items still being tested (the author 2026-12-23): not in a release overlay (<see cref="Options.TestItems"/>) -- not
    /// added, not in show/reset or their usage, not completed.
    /// </summary>
    static readonly HashSet<string> NotShipped = Options.TestItems ? [] :
        new(StringComparer.OrdinalIgnoreCase) { "flaskofstrengthdamage", "flaskofstrengthdammage", "flaskofkirefill", "flaskofironskinarmor", "shadowstepdistance" };

    /// <summary>A usage line without what is not in this build.</summary>
    static string Shipped(string usage) => NotShipped.Count == 0 ? usage : string.Join(" | ", usage.Split(" | ").Where(w => !NotShipped.Contains(w)));

    // ── commands mods add (ModApi) ─────────────────────────────────────────────────────────
    //
    // ⚠ RENDER THREAD ONLY, like everything else that touches _cmds: help, completion and the input
    // line's colouring read it every frame. ModApi queues these through GameApi.Queue.

    /// <summary>
    /// A command a mod adds: <paramref name="run"/> gets the words typed, the name first. Null when it was
    /// added, else why not. A mod never replaces one of the console's own commands, or another mod's.
    /// </summary>
    internal static string? AddFromMod(object owner, string ownerName, string name, string help, Action<string[]> run)
    {
        if (name.Length is 0 or > 32 || !name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.'))
            return "a command name is 1 to 32 letters, digits, _ - or .";
        if (Find(name) is { } had)
            return had.Owner is null ? $"'{name}' is one of the console's own commands"
                 : had.Owner == owner ? $"'{name}' was already added" : $"'{name}' is already another mod's command";
        _cmds.Add(new Cmd(name, (help.Length > 0 ? help + "   " : "") + $"[{ownerName}]", run, owner));
        RememberModName(name);
        return null;
    }

    /// <summary>Take away a mod's commands: one by name, or all of them (it left).</summary>
    internal static int RemoveFromMod(object owner, string? name = null) =>
        _cmds.RemoveAll(c => c.Owner == owner && (name is null || string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Has a mod ever added a command by this name? A saved key bind to one is kept, though the mod only
    /// connects after the binds are loaded (Binds.Register).
    /// </summary>
    internal static bool IsModName(string name) => ModNames().Contains(name);

    static HashSet<string> ModNames() =>
        new(UserSave.Unquote(UserSave.Raw("mod_commands") ?? "\"\"").Split(' ', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);

    static void RememberModName(string name)
    {
        var all = ModNames();
        if (all.Add(name)) UserSave.Set("mod_commands", UserSave.Quote(string.Join(' ', all.Order())));
    }

    static Commands()
    {
        Add("help", "list commands, or `help <name>`", a =>
        {
            if (a.Length > 1)
            {
                var c = Find(a[1]);
                DevConsole.Log(c is null ? $"no command '{a[1]}'" : $"{c.Name} — {c.Help}");
                return;
            }
            DevConsole.Log($"{_cmds.Count} commands:");
            foreach (var c in _cmds.OrderBy(c => c.Name)) DevConsole.Log($"  {c.Name,-12} {c.Help}");
        });

        Add("clear", "empty the scrollback", _ => DevConsole.Clear());

        Add("version", "what this console is", _ =>
        {
            DevConsole.Log("Mini Ninjas dev console — C#, NativeAOT, no Frida.");
            DevConsole.Log($"ninja.exe base 0x{Mem.Base:x}   hooks installed: {Detour.Count}");
        });

        Add("read", "`read <hex addr> [count]` — bytes at a static (0x4xxxxx) address", a =>
        {
            if (a.Length < 2) { DevConsole.Log("usage: read <hex addr> [count]"); return; }
            if (!TryAddr(a[1], out var at)) return;
            int n = a.Length > 2 && int.TryParse(a[2], out var c) ? Math.Clamp(c, 1, 64) : 16;
            if (!Mem.Readable(at, n)) { DevConsole.Log($"0x{at:x} is not readable"); return; }
            var sb = new System.Text.StringBuilder();
            unsafe
            {
                var p = (byte*)at;
                for (int i = 0; i < n; i++) sb.Append(p[i].ToString("x2")).Append(' ');
            }
            DevConsole.Log($"0x{at:x}  {sb}");
        });

        Add("peek", "`peek <hex addr>` — the 32-bit value there", a =>
        {
            if (a.Length < 2) { DevConsole.Log("usage: peek <hex addr>"); return; }
            if (!TryAddr(a[1], out var at)) return;
            if (!Mem.Readable(at, 4)) { DevConsole.Log($"0x{at:x} is not readable"); return; }
            unsafe { DevConsole.Log($"0x{at:x} = {*(int*)at} (0x{*(uint*)at:x8})"); }
        });

        Add("achievement", "`achievement <0-35>` — show a popup, to check the look", a =>
        {
            int ix = a.Length > 1 && int.TryParse(a[1], out var v) ? v : 30;
            AchievementWatch.ShowByIndex(ix);
            DevConsole.Log($"popup {ix}");
        });


        Add("player", "is there a player; `player position show|set <x> <y> <z>|save|goto|marks|forget` (same as `pos`)", a =>
        {
            if (a.Length > 1 && a[1].ToLowerInvariant() is "position" or "pos") { Position.Run(a, 2); return; }
            var pl = GameApi.Player();
            if (pl == IntPtr.Zero) { DevConsole.Log("no player (in a menu?)"); return; }
            DevConsole.Log($"ZFFPlayer at 0x{pl:x}");
            if (GameApi.ReadHealth(out var c, out var m))
                DevConsole.Log($"health {c:0.#} / {m:0.#}");
        });

        Add("heal", "`heal` or `heal full` or `heal <n>` - set current health", a =>
        {
            if (!GameApi.ReadHealth(out var cur, out var max)) { DevConsole.Log("no player"); return; }
            float want = max;
            if (a.Length > 1 && !a[1].Equals("full", StringComparison.OrdinalIgnoreCase)
                && float.TryParse(a[1], out var v)) want = v;
            GameApi.SetHealth(want);
            DevConsole.Log($"health {cur:0.#} -> {want:0.#} (max {max:0.#})");
        });

        Add("maxhealth", "`maxhealth <n>` or `maxhealth show` - the ceiling only", a =>
        {
            if (!GameApi.ReadHealth(out var cur, out var max)) { DevConsole.Log("no player"); return; }
            if (a.Length < 2 || a[1].Equals("show", StringComparison.OrdinalIgnoreCase))
            { DevConsole.Log($"maxhealth {max:0.#} (current {cur:0.#})"); return; }
            if (!float.TryParse(a[1], out var v) || v <= 0) { DevConsole.Log("usage: maxhealth <n>"); return; }
            GameApi.SetMaxHealth(v);
            DevConsole.Log($"maxhealth {max:0.#} -> {v:0.#}");
        });

        Add("checkpoint", "reload the last checkpoint", _ =>
        {
            if (GameApi.Player() == IntPtr.Zero) { DevConsole.Log("no player - not in a level"); return; }
            GameApi.ReloadCheckpoint();
            DevConsole.Log("reloading checkpoint...");
        });

        Add("load", "`load <level>` - menu, c01..c15, or any scene by name (c03_bosschamber, c06_hauntedforrest, ...)", a =>
        {
            if (a.Length < 2)
            {
                DevConsole.Log("usage: load <level>   (Tab lists them)");
                DevConsole.Log("  menu, c01..c15, and every scene by name:");
                foreach (var kv in Levels.Where(k => k.Key.Contains('_')).OrderBy(k => k.Value))
                    DevConsole.Log($"    {kv.Key}");
                return;
            }
            var name = a[1].ToLowerInvariant();
            // a bare number still works, but the name is what the console has always taken
            if (!TryLevel(name, out var ix) && !int.TryParse(name, out ix))
            {
                // a custom level, by its whole name (spaces allowed): what a session can be on,
                // and what the server's samurai copy is told to load
                var custom = string.Join(" ", a[1..]);
                if (GameApi.LoadCustomLevel(custom, out var why))
                {
                    DevConsole.Log($"loading custom level '{custom}'...");
                    DevConsole.ForceClose();
                    return;
                }
                DevConsole.Log($"unknown level '{custom}'  (`load` lists them; custom: {why})");
                return;
            }
            GameApi.LoadLevel(ix);
            DevConsole.Log($"loading {name}...");
            DevConsole.ForceClose();     // as the JS console does: a level change wants input back
        });


        Add("items", "what is in the pouch", _ =>
        {
            if (!Inventory.Get(out var inv, out var _ignored)) { DevConsole.Log("no inventory - load a level first"); return; }
            int n = Inventory.StackCount(inv), shown = 0;
            for (int i = 0; i < n; i++)
            {
                var st = Inventory.Stack(inv, i);
                var (c, mx, ty) = Inventory.Read(st);
                if (c > 0 || ty == 5) { DevConsole.Log($"  {Inventory.Label(ty)}  :  {c}/{mx}"); shown++; }
            }
            DevConsole.Log($"  ({shown} held.  use: set <name|type#|all> <count>)");
        });

        Add("set", "`set all <n>` or `set <item> <n>` - item counts", a =>
        {
            // `set <level> statues <n>` -- a level name first means the level's collection counters
            if (LevelStats.TryRun(a)) return;
            if (a.Length < 3) { DevConsole.Log("usage: set all <n> | set <name> <n> | set type<#> <n> | set <level> statues <n>"); return; }
            if (!Inventory.Get(out var inv, out var player)) { DevConsole.Log("no inventory - load a level first"); return; }
            var tgt = a[1].ToLowerInvariant();
            if (!int.TryParse(a[2], out var val) || val < 0 || val > 9999)
            { DevConsole.Log("bad count: " + a[2]); return; }
            int? want = null;
            if (tgt != "all")
            {
                // the Flask of Strength and the Flask of Speed (two built-in mods): their kind is chosen in each level
                if (FlaskItems.Which(tgt) is var flask && flask >= 0) { FlaskItems.Set(flask, val); return; }
                want = Inventory.Resolve(tgt);
                if (want is null) { DevConsole.Log($"unknown item: {tgt}  (type `set ` + Tab for the list)"); return; }
                if (want == SnowballItem.Type)
                {
                    if (!Options.SnowballsOn) { DevConsole.Log(Options.SnowballsOffText); return; }
                    Tpf.WorldDraw.Want(); SnowballItem.Set(val); return;      // (made when first wanted)
                }
            }
            int n = Inventory.StackCount(inv), changed = 0;
            for (int i = 0; i < n; i++)
            {
                var st = Inventory.Stack(inv, i);
                if ((nint)st <= 0x1000000) continue;
                var (_, mx, ty) = Inventory.Read(st);
                // `all` fills every real slot. ⚠ NOT OURS (the author 12-21: "when you are out of them you get an invisible item with the
                // same supply as the snowball had on the set all command"): snowballs go through SnowballItem.Set below
                bool hit = tgt == "all" ? mx > 0 && ty != SnowballItem.Type && !FlaskItems.IsFlask(ty) : ty == want;
                if (!hit) continue;
                Inventory.Arm(inv, player, st, ty, val, mx);
                changed++;
            }
            // ours are only in the bag once there were some. ("all" is all: the author 2026-12-20)
            if (tgt == "all" && Options.SnowballsOn && (val > 0 || Inventory.Holds(inv, SnowballItem.Type))) { Tpf.WorldDraw.Want(); SnowballItem.Set(Math.Min(val, 99)); }
            if (tgt == "all" && FlaskItems.On && (val > 0 || FlaskItems.Any)) FlaskItems.SetAll(Math.Min(val, 99));
            DevConsole.Log(changed == 0
                ? $"set {tgt} = {val}: no matching slot (you may need to have picked it up once)"
                : $"set {tgt} = {val}  ({changed} stack{(changed == 1 ? "" : "s")} set)");
        });

        const string posHelp = "`pos` shows where you are (Ctrl+C then copies it); `pos set <x> <y> <z>`, `pos save|goto|forget <name>`, `pos marks`";
        Add("pos", posHelp, a => Position.Run(a, 1));
        Add("position", posHelp, a => Position.Run(a, 1));
        Add("tp", "`tp <x> <y> <z>` - teleport there (paste a position from `pos` with Ctrl+V), or `tp <waypoint>`", Position.Teleport);
        Add("teleport", "the same as `tp`", Position.Teleport);
        Add("speedrun", "`speedrun on|off|reset` - level timer: starts when you move, stops at the finish",
            a => Speedrun.Run(a, 1));
        Add("display", "`display speedrun [on|off]` - show the speedrun timer", a =>
        {
            if (a.Length > 1 && a[1].ToLowerInvariant() is "speedrun" or "speedruncounter" or "timer")
            {
                // `display speedrun counter` reads naturally too: skip the word "counter"
                int at = a.Length > 2 && a[2].ToLowerInvariant() is "counter" or "timer" ? 3 : 2;
                Speedrun.Run(a, at);
                return;
            }
            DevConsole.Log("usage: display speedrun [counter] [on|off]");
        });

        Add("headshot", "`headshot <damage>` - your AIMED arrows' damage when the game says the HEAD was hit (normally 50); `debug`, `show`, `reset`",
            a => ArrowDamage.Run(a, headCmd: true));
        Add("bodyshot", "`bodyshot <damage>` - your AIMED arrows' damage to the body (normally 50); `show`, `reset`",
            a => ArrowDamage.Run(a, headCmd: false));
        Add("dartdamage","`dartdamage <damage>` - Suzume's darts; `show`, `reset`",
            a => ArrowDamage.RunDart(a));

        Add("respawn", "`respawn samurais` - bring every samurai on this level back to life at full health (for everyone in a session)",
            a => Mp.EnemyHp.Run(a));
        Add("samurai", "`samurai dump` - write every samurai's AI state (start, goals, tasks, patrol path) to samurai_dump.txt",
            a => { if (a.Length > 1 && a[1].ToLowerInvariant() == "dump") Mp.SamuraiDump.Run(); else DevConsole.Log("usage: samurai dump"); });
        Add("samurais", "`samurais` - the shared samurai health status (how many seen, dead, synced)",
            a => { DevConsole.Log(Mp.EnemyHp.Status()); DevConsole.Log(Mp.EnemyHits.Status()); DevConsole.Log(Mp.SamuraiOrders.Status()); });

        Add("snowpile", "`snowpile` - a snow pile in front of you; Space beside it takes a snowball (3 in each): an item of its own, thrown like a cherry bomb; `clear`, `bright <percent>`, `look <game|own>` (the level's shaders or its own), `show`; `list` (where each one is), `save` (the ones you put down stay in the level, with the Snowballs mod on), `unsave` (takes the saved one nearest to you out)",
            a => SnowPile.Run(a));

        Add("costume", "`costume master|tengu|tengu_winged|tengu_wanderer|villager|<model id>|off` - what the OTHER players see you as (multiplayer)",
            a => Mp.Costume.Run(a));

        Add("doors", "`doors` - the shared doors status (known here, open on the server, replayed)",
            a => { DevConsole.Log(Mp.Doors.Status()); DevConsole.Log(Mp.SlidingDoors.Status()); });

        Add("breakables","`breakables` - the shared barrels/vases status (broken here, known to the server, replayed)",
            a => DevConsole.Log(Mp.Breakables.Status()));

        Add("timescale", "`timescale <n>%` - the whole game faster/slower (100 = normal), `timescale reset`",
            a => Speed.Run(a));

        Add("scroll", "`scroll` lists the spell scrolls; `scroll <name> on|off`, `scroll all on|off`",
            a => Scrolls.Run(a));

        Add("cap", "`cap <item|all> <n>` - raise the stack ceiling", a =>
        {
            if (a.Length < 3) { DevConsole.Log("usage: cap all <n> | cap <name> <n>"); return; }
            if (!Inventory.Get(out var inv, out var _ignored)) { DevConsole.Log("no inventory - load a level first"); return; }
            var tgt = a[1].ToLowerInvariant();
            if (!int.TryParse(a[2], out var val) || val < 1 || val > 9999)
            { DevConsole.Log("bad count: " + a[2]); return; }
            int? want = tgt == "all" ? null : Inventory.Resolve(tgt);
            if (tgt != "all" && want is null) { DevConsole.Log($"unknown item: {tgt}"); return; }
            int n = Inventory.StackCount(inv), changed = 0;
            for (int i = 0; i < n; i++)
            {
                var st = Inventory.Stack(inv, i);
                if ((nint)st <= 0x1000000) continue;
                var (_, mx, ty) = Inventory.Read(st);
                if (tgt != "all" && ty != want) continue;
                if (tgt == "all" && mx <= 0) continue;
                unsafe { *(int*)((nint)st + 4) = val; }
                changed++;
            }
            DevConsole.Log($"cap {tgt} = {val}  ({changed} stack{(changed == 1 ? "" : "s")})");
        });


        Add("stamina", "`stamina drain|recover <%>` / `delay <sec>` / `show` / `off`", a =>
        {
            var sub = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            if (sub is "" or "show") { ShowStamina(); return; }
            if (sub is "off" or "reset" or "default")
            {
                Tuning.Drain = Tuning.Recover = Tuning.Delay = null;
                DevConsole.Log("stamina \u2192 default (drain 100%, recover 100%, delay default)"); return;
            }
            if (sub == "delay")
            {
                var t = a.Length > 2 ? a[2].ToLowerInvariant() : "";
                if (t is "off" or "default") { Tuning.Delay = null; DevConsole.Log("stamina delay \u2192 game default"); return; }
                if (!float.TryParse(t, out var dv) || dv < 0)
                { DevConsole.Log("usage: stamina delay <seconds>   (0 = recover instantly, off = game default)"); return; }
                Tuning.Delay = dv;
                DevConsole.Log($"stamina delay \u2192 {dv}s{(dv == 0 ? "   (instant)" : "")}"); return;
            }
            if (sub is "drain" or "recover" or "recovery")
            {
                var t = a.Length > 2 ? a[2].ToLowerInvariant() : "";
                float v = t is "off" or "default" ? 100 : (float.TryParse(t, out var pv) ? pv : -1);
                if (v < 0) { DevConsole.Log($"usage: stamina {sub} <percent>   (100 = default)"); return; }
                // 100% is "leave it alone", so it stores as null and the watcher stops touching it
                float? set = Math.Abs(v - 100) < 1e-4f ? null : v / 100f;
                if (sub == "drain")
                {
                    Tuning.Drain = set;
                    DevConsole.Log($"stamina drain \u2192 {v}%" + (v == 0 ? "   (infinite sprint)"
                        : v < 100 ? "   (drains slower / lasts longer)" : v > 100 ? "   (drains faster)" : "   (default)"));
                }
                else
                {
                    Tuning.Recover = set;
                    DevConsole.Log($"stamina recover \u2192 {v}%" + (v == 0 ? "   (never recovers)"
                        : v < 100 ? "   (recovers slower)" : v > 100 ? "   (recovers faster)" : "   (default)"));
                }
                return;
            }
            DevConsole.Log("usage: stamina drain <%> | stamina recover <%> | stamina delay <sec> | stamina show | stamina off");
        });

        Add("damagetakenmultiplier", "`damagetakenmultiplier <%>` - 100 normal, 0 invincible", a =>
        {
            var sub = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            if (sub is "" or "show") { ShowDtm(); return; }
            if (sub is "off" or "reset" or "default")
            { Tuning.DamageTaken = null; DevConsole.Log("damage taken multiplier \u2192 100%  (default / normal)"); return; }
            if (!float.TryParse(sub, out var v) || v < 0)
            { DevConsole.Log("usage: damagetakenmultiplier <percent>   (100 = normal, 60 = easy, 150 = hard, 0 = invincible)"); return; }
            Tuning.DamageTaken = Math.Abs(v - 100) < 1e-4f ? null : v / 100f;
            DevConsole.Log($"damage taken multiplier \u2192 {v}%" + (v == 0 ? "   (invincible)"
                : v < 100 ? "   (easier)" : v > 100 ? "   (harder)" : "   (normal)"));
        });

        Add("cherrybombdamage", "`cherrybombdamage <damage>` - set Cherry Bomb base damage; show/reset supported", a =>
        {
            var value = a.Length > 1 ? a[1].ToLowerInvariant() : "show";
            if (value is "show") { DevConsole.Log($"Cherry Bomb damage = {CherryBombDamage.Status}"); return; }
            if (value is "reset" or "off" or "default")
            { CherryBombDamage.Reset(); DevConsole.Log($"Cherry Bomb damage reset to {CherryBombDamage.Status}"); return; }
            if (!float.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var damage)
                || !float.IsFinite(damage) || damage < 0 || damage > 10000)
            { DevConsole.Log("usage: cherrybombdamage <0-10000> | cherrybombdamage show | reset cherrybombdamage"); return; }
            CherryBombDamage.Override = damage;
            DevConsole.Log($"Cherry Bomb base damage = {CherryBombDamage.Status}");
        });

        Add("snowballdammage", "`snowballdammage <damage>` - how much a snowball takes (normal: 20; an ordinary samurai has 50); show/reset supported", SnowballThrow.RunDamage);
        Add("snowballdamage", "the same as `snowballdammage`", SnowballThrow.RunDamage);
        Add("flaskofstrengthdamage", "`flaskofstrengthdamage <percent>` - how much more damage the Flask of Strength gives, blows and shots (normal: 10); show/reset supported", FlaskItems.RunStrength);
        Add("flaskofstrengthdammage", "the same as `flaskofstrengthdamage`", FlaskItems.RunStrength);
        Add("flaskofspeedboost", "`flaskofspeedboost <percent>` - how much faster the Flask of Speed makes you run, attack and aim (normal: 10); show/reset supported", FlaskItems.RunSpeed);
        Add("flaskofkirefill", "`flaskofkirefill <percent>` - how much of the Ki meter the Flask of Ki fills each second while it works (normal: 10); show/reset supported", a => FlaskItems.Run(FlaskItems.Ki, a));
        Add("flaskofironskinarmor", "`flaskofironskinarmor <percent>` - how much less damage you take while the Flask of Iron Skin works (normal: 50); show/reset supported", a => FlaskItems.Run(FlaskItems.Iron, a));
        Add("shadowstepdistance", "`shadowstepdistance <meters>` - how far Shadow Step takes you (normal: 6); show/reset supported", a => FlaskItems.Run(FlaskItems.Step, a));
        Add("snowballstunduration", "`snowballstunduration <seconds>` - how long a snowball makes them dizzy (0 = not at all); show/reset supported", SnowballThrow.RunStun);

        Add("caltropsdamage", "`caltropsdamage <damage>` - set Caltrops packet damage; show/reset supported", a =>
        {
            var value = a.Length > 1 ? a[1].ToLowerInvariant() : "show";
            if (value is "show") { CaltropsDamage.LogStatus(); return; }
            if (value is "reset" or "off" or "default")
            { CaltropsDamage.Reset(); DevConsole.Log("Caltrops damage reset to the game's value"); return; }
            if (!float.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var damage)
                || !float.IsFinite(damage) || damage < 0 || damage > 10000)
            { DevConsole.Log("usage: caltropsdamage <0-10000> | caltropsdamage show | reset caltropsdamage"); return; }
            CaltropsDamage.Override = damage;
            DevConsole.Log($"Caltrops packet damage override = {damage:0.##}");
        });

        Add("timebombdamage", "`timebombdamage <damage>` - set Time Bomb base damage; show/reset supported", a =>
        {
            var value = a.Length > 1 ? a[1].ToLowerInvariant() : "show";
            if (value is "show") { DevConsole.Log(CherryBombDamage.TimeBombTrace); return; }
            if (value is "reset" or "off" or "default")
            { CherryBombDamage.ResetTimeBomb(); DevConsole.Log($"Time Bomb damage reset: {CherryBombDamage.TimeBombTrace}"); return; }
            if (!float.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var damage)
                || !float.IsFinite(damage) || damage < 0 || damage > 10000)
            { DevConsole.Log("usage: timebombdamage <0-10000> | timebombdamage show | reset timebombdamage"); return; }
            CherryBombDamage.TimeBombOverride = damage;
            DevConsole.Log($"Time Bomb base damage override = {CherryBombDamage.TimeBombTrace}");
        });

        Add("hardcoremode", "`hardcoremode enable|disable` - max health 1", a =>
        {
            var h = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            if (h is "enable" or "on" or "1")
            {
                Tuning.Hardcore = true; Tuning.SetMax(1);
                DevConsole.Log("hardcore mode ENABLED  (max health = 1 -- any hit can kill)"); return;
            }
            if (h is "disable" or "off" or "0")
            {
                Tuning.Hardcore = false; Tuning.SetMax(null);
                DevConsole.Log("hardcore mode disabled  (max health back to default)"); return;
            }
            DevConsole.Log($"hardcore mode {(Tuning.Hardcore ? "ON" : "off")}  (usage: hardcoremode enable | disable)");
        });

        // ⚠ THREE SPELLINGS OF ONE SWITCH, deliberately. "enable/disable slowdown" is how it was
        // asked for and how it reads out loud; `slowdown off` is how every other toggle in here
        // works. Making one the real command and the other two wrappers would mean remembering
        // which, so all three run the same code.
        Add("slowdown", "`slowdown off|on|show` - off = no menu pause, no time slow-downs, keeps playing unfocused", a =>
            Slow(a.Length > 1 ? a[1] : "show"));

        Add("disable", "`disable slowdown` - take a slowdown out", a =>
        {
            if (a.Length > 1 && IsSlowdown(a[1])) { Slow("off"); return; }
            DevConsole.Log("usage: disable slowdown   (and `enable slowdown` to put it back)");
        });

        Add("enable", "`enable slowdown` - put the game's slowdowns back", a =>
        {
            if (a.Length > 1 && IsSlowdown(a[1])) { Slow("on"); return; }
            DevConsole.Log("usage: enable slowdown   (and `disable slowdown` to take it out)");
        });

        // ── sessions ────────────────────────────────────────────────────────────────────────
        // The page you click is the game's own menu: Servers on the main menu, with a Refresh
        // entry that writes it again from what is running now. This is the console's own listing.
        Add("servers", "list the sessions on this machine", _ => Servers.List());

        // ⚠ WHAT TO ASK WHEN NO BODY APPEARS. A body is an actor the LEVEL PLACED, so a level
        // with none to spare can never show one however well the session works -- and that is
        // indistinguishable from a bug unless the level can be asked what it built.
        Add("bodies", "what this level can use as a body for another player",
            _ => DevConsole.Log(Mp.MpBodies.Describe()));

        Add("p2", "the second player: what has been captured and how many bodies exist",
            a =>
            {
                if (a.Length > 1 && a[1].ToLowerInvariant() is "swap" or "mirror" or "yaw")
                {
                    // the three orientation switches for the body on a shipped level (the custom
                    // level's were dialled the same way: coop_second_player.md)
                    var sub = a[1].ToLowerInvariant();
                    if (sub == "swap") Mp.P2Body.GroupSwap = !Mp.P2Body.GroupSwap;
                    else if (sub == "mirror") Mp.P2Body.GroupFlip = !Mp.P2Body.GroupFlip;
                    else if (a.Length > 2 && float.TryParse(a[2], System.Globalization.NumberStyles.Float,
                                                            System.Globalization.CultureInfo.InvariantCulture, out var deg))
                        Mp.P2Body.GroupYawDeg = deg;
                    var line = $"other player's facing (vanilla levels): swap {(Mp.P2Body.GroupSwap ? "on" : "off")}, mirror {(Mp.P2Body.GroupFlip ? "on" : "off")}, yaw {Mp.P2Body.GroupYawDeg:0}";
                    DevConsole.Log(line);
                    Win32.Log("p2: " + line);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "nodust")
                {
                    Mp.FootDust.Off = !Mp.FootDust.Off;
                    DevConsole.Log(Mp.FootDust.Off ? "the other player's foot dust is OFF" : "the other player's foot dust is on");
                    Win32.Log("p2: dust off = " + Mp.FootDust.Off);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "underplayer")
                {
                    Mp.P2Body.UnderPlayerParent = !Mp.P2Body.UnderPlayerParent;
                    DevConsole.Log(Mp.P2Body.UnderPlayerParent ? "new bodies' groups are made under the player's group's parent" : "new bodies' groups are made in the main room (old)");
                    Win32.Log("p2: under player parent = " + Mp.P2Body.UnderPlayerParent);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "movenotice")
                {
                    Mp.P2Body.UseMoveNotice = !Mp.P2Body.UseMoveNotice;
                    DevConsole.Log(Mp.P2Body.UseMoveNotice ? "the other player's group gets the engine's move notice every frame" : "move notice off");
                    Win32.Log("p2: move notice = " + Mp.P2Body.UseMoveNotice);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "grouppos")
                {
                    Mp.P2Body.GroupCarriesPos = !Mp.P2Body.GroupCarriesPos;
                    DevConsole.Log(Mp.P2Body.GroupCarriesPos ? "the other player's GROUP carries their position (new)" : "the other player's BODY carries their position (old)");
                    Win32.Log("p2: group carries position = " + Mp.P2Body.GroupCarriesPos);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "wallfx")
                {
                    Mp.RemoteFx.WallFx = !Mp.RemoteFx.WallFx;
                    DevConsole.Log(Mp.RemoteFx.WallFx ? "the other player's weapon hits show their effect (test: this can freeze their model until the next hit)" : "the other player's weapon hits show no effect");
                    Win32.Log("p2: wall fx = " + Mp.RemoteFx.WallFx);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "nofx")
                {
                    Mp.RemoteFx.Off = !Mp.RemoteFx.Off;
                    DevConsole.Log(Mp.RemoteFx.Off ? "the other player's jump-slam explosion is not shown" : "the other player's jump-slam explosion is shown again");
                    Win32.Log("p2: remote fx off = " + Mp.RemoteFx.Off);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "noswitchfx")
                {
                    Mp.P2Body.NoSwitchFx = !Mp.P2Body.NoSwitchFx;
                    DevConsole.Log(Mp.P2Body.NoSwitchFx ? "the other player's ninja switch shows no effect or switch-in animation" : "the other player's ninja switch shows its effect and switch-in animation again");
                    Win32.Log("p2: switch fx off = " + Mp.P2Body.NoSwitchFx);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "nocloth")
                {
                    Mp.P2Items.NoCloth = !Mp.P2Items.NoCloth;
                    DevConsole.Log(Mp.P2Items.NoCloth ? "new bodies get NO cloth or head tie (rejoin or change ninja for it to apply)" : "bodies get their cloth and head tie again");
                    Win32.Log("p2: cloth off = " + Mp.P2Items.NoCloth);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "noitems")
                {
                    Mp.P2Items.Off = !Mp.P2Items.Off;
                    DevConsole.Log(Mp.P2Items.Off ? "new bodies get NO weapons or cloth (rejoin or change ninja for it to apply)" : "bodies get their items again");
                    Win32.Log("p2: items off = " + Mp.P2Items.Off);
                    return;
                }
                if (a.Length > 1 && a[1].ToLowerInvariant() == "park")
                {
                    Mp.P2Body.Parked = !Mp.P2Body.Parked;
                    DevConsole.Log(Mp.P2Body.Parked ? "the other player's body is parked under the level (p2 park again to bring it back)"
                                                    : "the other player's body follows them again");
                    Win32.Log("p2: parked = " + Mp.P2Body.Parked);
                    return;
                }
                DevConsole.Log(Mp.P2Body.Describe());
                DevConsole.Log(Mp.P2Items.Describe());
            });

        Add("tie", "`tie next`, `tie rot x|y|z <deg>`, `tie move x|y|z <units>` (or `reset`) - how the other player's head tie and cloth sit on their bones (live)",
            a => DevConsole.Log(Mp.P2Items.SetTie(string.Join(" ", a.Skip(1)))));

        Add("join", "`join <number>|<port>|<host>:<port>` - join a session", a =>
        {
            if (a.Length < 2) { DevConsole.Log("usage: join <number from `servers`> | join <port> | join <host>:<port>"); return; }
            Servers.Join(a[1], a.Length > 2 ? a[2] : PlayerName());
        });

        Add("leave", "leave the session", _ =>
        {
            if (!MpClient.Running) { DevConsole.Log("not in a session"); return; }
            MpClient.Stop();
            DevConsole.Log("left the session");
        });

        Add("mp", "where this copy is in a session", _ => DevConsole.Log(MpClient.Status()));

        Add("max_fps", "`max_fps <5-1000>` or `reset max_fps`", a =>
        {
            var m = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            if (m is "reset" or "off" or "0") { Tuning.SetFps(0); DevConsole.Log("max_fps reset (uncapped)"); return; }
            if (!int.TryParse(m, out var f)) { DevConsole.Log("usage: max_fps <5-1000>   |   reset max_fps"); return; }
            Tuning.SetFps(f);
            DevConsole.Log($"max_fps = {Tuning.MaxFps}  (frame cap on)");
        });

        Add("restart", "reload the level you are in", _ =>
        {
            int cur = GameApi.CurrentLevel();
            if (cur is < 1 or > 25)
            {
                DevConsole.Log("restart: current level unknown (load a level first, or use \"load <level>\")");
                Win32.Log("console: restart refused - no level known");
                return;
            }
            DevConsole.Log($"restarting level {cur} ...");
            GameApi.LoadLevel(cur);
            DevConsole.ForceClose();
        });

        Add("show", "`show <thing|all>` - the current values", a =>
        {
            var w = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            if (NotShipped.Contains(w)) w = "?";
            switch (w)
            {
                case "stamina": ShowStamina(); return;
                case "damagetakenmultiplier" or "dtm": ShowDtm(); return;
                case "cherrybombdamage": DevConsole.Log($"Cherry Bomb damage = {CherryBombDamage.Status}"); return;
                case "caltropsdamage": CaltropsDamage.LogStatus(); return;
                case "snowballdammage" or "snowballdamage": DevConsole.Log(SnowballThrow.DamageText); return;
                case "snowballstunduration": DevConsole.Log(SnowballThrow.StunText); return;
                case "flaskofstrengthdamage" or "flaskofstrengthdammage": DevConsole.Log(FlaskItems.StrengthText); return;
                case "flaskofspeedboost": DevConsole.Log(FlaskItems.SpeedText); return;
                case "flaskofkirefill": DevConsole.Log(FlaskItems.TextOf(FlaskItems.Ki)); return;
                case "flaskofironskinarmor": DevConsole.Log(FlaskItems.TextOf(FlaskItems.Iron)); return;
                case "shadowstepdistance": DevConsole.Log(FlaskItems.TextOf(FlaskItems.Step)); return;
                case "timebombdamage": DevConsole.Log(CherryBombDamage.TimeBombTrace); return;
                case "health" or "maxhealth": ShowHealth(); return;
                case "hardcoremode" or "hardcore":
                    DevConsole.Log($"hardcore mode = {(Tuning.Hardcore ? "ON" : "off")}"); return;
                case "max_fps" or "maxfps":
                    DevConsole.Log($"max_fps = {FpsText()}"); return;
                case "fov": DevConsole.Log(Camera.FovText()); return;
                case "pov": DevConsole.Log(Camera.PovText()); return;
                case "camera": DevConsole.Log(Camera.CamText()); return;
                case "binds": Binds.List(); return;
                case "shurikenspeed" or "shuriken": ShurikenSpeed.Show(); return;
                case "slowdown" or "slowdowns" or "pause": Slowdown.Show(); return;
                case "mp" or "session" or "servers": DevConsole.Log(MpClient.Status()); return;
                case "" or "all":
                    DevConsole.Log(Camera.FovText()); DevConsole.Log(Camera.PovText());
                    DevConsole.Log(Camera.CamText());
                    ShowStamina(); ShowDtm(); ShowHealth();
                    DevConsole.Log($"Cherry Bomb damage = {CherryBombDamage.Status}");
                    CaltropsDamage.LogStatus();
                    DevConsole.Log(CherryBombDamage.TimeBombTrace);
                    DevConsole.Log(SnowballThrow.DamageText); DevConsole.Log(SnowballThrow.StunText);
                    if (NotShipped.Count == 0) DevConsole.Log(FlaskItems.StrengthText);
                    DevConsole.Log(FlaskItems.SpeedText);
                    if (NotShipped.Count == 0)
                    {
                        DevConsole.Log(FlaskItems.TextOf(FlaskItems.Ki)); DevConsole.Log(FlaskItems.TextOf(FlaskItems.Iron));
                        DevConsole.Log(FlaskItems.TextOf(FlaskItems.Step));
                    }
                    DevConsole.Log($"hardcore mode = {(Tuning.Hardcore ? "ON" : "off")}");
                    DevConsole.Log($"max_fps = {FpsText()}");
                    ShurikenSpeed.Show();
                    Binds.List();
                    return;
                default:
                    DevConsole.Log(Shipped("usage: show fov | pov | camera | stamina | damagetakenmultiplier | cherrybombdamage | caltropsdamage | timebombdamage | snowballdammage | snowballstunduration | flaskofstrengthdamage | flaskofspeedboost | flaskofkirefill | flaskofironskinarmor | shadowstepdistance | maxhealth | hardcoremode | max_fps | shurikenspeed | slowdown | binds | all"));
                    return;
            }
        });

        Add("reset", "`reset <thing|all>` - back to the game's own values", a =>
        {
            var w = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            if (w == "maxfps") w = "max_fps";
            // one action per thing, so `reset all` is just all of them - no second copy of the logic
            var R = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase)
            {
                ["max_fps"] = () => Tuning.SetFps(0),
                ["stamina"] = () => { Tuning.Drain = Tuning.Recover = Tuning.Delay = null; },
                ["damagetakenmultiplier"] = () => Tuning.DamageTaken = null,
                ["cherrybombdamage"] = CherryBombDamage.Reset,
                ["caltropsdamage"] = CaltropsDamage.Reset,
                ["timebombdamage"] = CherryBombDamage.ResetTimeBomb,
                ["snowballdammage"] = SnowballThrow.ResetDamage,
                ["snowballdamage"] = SnowballThrow.ResetDamage,
                ["snowballstunduration"] = SnowballThrow.ResetStun,
                ["flaskofstrengthdamage"] = FlaskItems.ResetStrength,
                ["flaskofstrengthdammage"] = FlaskItems.ResetStrength,
                ["flaskofspeedboost"] = FlaskItems.ResetSpeed,
                ["flaskofkirefill"] = () => FlaskItems.Reset(FlaskItems.Ki),
                ["flaskofironskinarmor"] = () => FlaskItems.Reset(FlaskItems.Iron),
                ["shadowstepdistance"] = () => FlaskItems.Reset(FlaskItems.Step),
                ["maxhealth"] = () => Tuning.SetMax(null),
                ["hardcoremode"] = () => { Tuning.Hardcore = false; Tuning.SetMax(null); },
                ["fov"] = Camera.ResetFov,
                ["pov"] = Camera.ResetPov,
                ["camera"] = Camera.ResetCam,
                ["binds"] = Binds.Clear,
                ["shurikenspeed"] = ShurikenSpeed.Reset,
                ["slowdown"] = Slowdown.Reset,
                ["timescale"] = Speed.Reset,
                ["headshot"] = ArrowDamage.Reset,
                ["bodyshot"] = ArrowDamage.Reset,
                ["dartdamage"] = ArrowDamage.ResetDart,
            };
            foreach (var k in NotShipped) R.Remove(k);
            if (w == "all")
            {
                foreach (var f in R.Values) f();
                DevConsole.Log("all settings reset (fov, pov, camera, max_fps, stamina, damage-taken, bomb damage, snowballs, flasks, max health, hardcore mode, binds, shuriken speed probe)"); return;
            }
            if (R.TryGetValue(w, out var act)) { act(); DevConsole.Log($"{w} reset to default"); return; }
            DevConsole.Log(Shipped("usage: reset fov | pov | camera | max_fps | stamina | damagetakenmultiplier | cherrybombdamage | caltropsdamage | timebombdamage | snowballdammage | snowballstunduration | flaskofstrengthdamage | flaskofspeedboost | flaskofkirefill | flaskofironskinarmor | shadowstepdistance | maxhealth | hardcoremode | binds | shurikenspeed | slowdown | all"));
        });

        Add("shurikenspeed","`<m/s>|start|show|stop|reset` - set or measure shuriken flight speed", a =>
        {
            var sub = a.Length > 1 ? a[1].ToLowerInvariant() : "show";

            // ⚠ THE NUMBER IS CHECKED FIRST. `shurikenspeed 40` is the whole point of the command;
            // falling through to the usage line because the argument was not one of four words is
            // how a working feature reads as broken.
            if (float.TryParse(sub, System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var mps))
            {
                if (mps < 0 || mps > 10000) { DevConsole.Log("shurikenspeed: give 0 to 10000 m/s"); return; }
                if (ShurikenSpeed.Set(mps))
                    DevConsole.Log($"shurikenspeed: your shuriken held at {mps:0.##} m/s "
                                   + "(bosses keep their own; `shurikenspeed reset` to undo)");
                return;
            }

            switch (sub)
            {
                case "start":
                    if (ShurikenSpeed.Start())
                        DevConsole.Log("shurikenspeed: measuring; throw shuriken, then use `shurikenspeed show`");
                    return;
                case "show":
                    ShurikenSpeed.Show();
                    return;
                case "stop":
                    ShurikenSpeed.Stop();
                    return;
                case "reset":
                    ShurikenSpeed.Reset();
                    DevConsole.Log("shurikenspeed: back to the game's own speed");
                    return;
                default:
                    DevConsole.Log("usage: shurikenspeed <m/s> | start | show | stop | reset");
                    return;
            }
        });


        Add("fov", "`fov <5-170>` or `fov +<n>` / `fov -<n>`", a =>
        {
            if (a.Length < 2) { DevConsole.Log("usage: fov <5-170>  |  fov +<n> / fov -<n>  (relative, e.g. in a bind)"); return; }
            // a leading sign means relative, which is what makes `bind pageup hold fov +2` work
            bool rel = a[1][0] is '+' or '-';
            if (!float.TryParse(a[1], out var n))
            { DevConsole.Log("usage: fov <5-170>  |  fov +<n> / fov -<n>  (relative, e.g. in a bind)"); return; }
            if (rel) n += Camera.CurFovDeg();
            n = Math.Clamp(n, 5, 170);
            Camera.SetFovDeg(n);
            DevConsole.Log($"fov = {Math.Round(n * 10) / 10}");
        });

        Add("pov", "`pov <50-5000>` - how far the camera follows", a =>
        {
            if (a.Length < 2) { DevConsole.Log("usage: pov <50-5000>  |  pov +<n> / pov -<n>  (~600 = default, bigger = farther)"); return; }
            bool rel = a[1][0] is '+' or '-';
            if (!float.TryParse(a[1], out var p))
            { DevConsole.Log("usage: pov <50-5000>  |  pov +<n> / pov -<n>  (~600 = default, bigger = farther)"); return; }
            if (rel) p += Camera.CurPov();
            p = Math.Clamp(p, 50, 5000);
            Camera.SetPov(p);
            DevConsole.Log($"pov = {Math.Round(p)}");
        });

        Add("camera", "`camera x<n> y<n> z<n>` - shoulder offset, any subset", a =>
        {
            if (a.Length < 2) { DevConsole.Log("usage: camera x<n> y<n> z<n>  (any subset/order, e.g. camera x10 z600)"); return; }
            var applied = new List<string>();
            for (int i = 1; i < a.Length; i++)
            {
                var tk = a[i].ToLowerInvariant();
                char ax = tk[0];
                if (ax is 'x' or 'y' or 'z' && float.TryParse(tk[1..], out var num))
                { Camera.SetCam(ax, num); applied.Add($"{ax}{num}"); }
                else DevConsole.Log($"bad coordinate: {a[i]} (use x/y/z then a number, e.g. x10)");
            }
            if (applied.Count > 0) DevConsole.Log("camera " + string.Join(" ", applied));
        });

        Add("bind", "`bind <key> <cmd>[; <cmd>][, <cmd>...]`", a =>
        {
            if (a.Length < 2) { Binds.List(); return; }
            if (a.Length < 3)
            {
                DevConsole.Log("usage: bind <key> <cmd> [; <cmd>] [, <cmd> ...]   e.g. bind pageup pov +50   |   bind k slowdown off , slowdown on");
                return;
            }
            var (ok, msg) = Binds.Register(a[1], string.Join(" ", a[2..]));
            DevConsole.Log(msg);
        });

        Add("screenshot", "`screenshot` - a picture of the game in the launcher's screenshots folder (without the console); `bind f12 screenshot` takes one with a key", a =>
        {
            if (a.Length > 1) { DevConsole.Log("usage: screenshot   (and bind <key> screenshot to take them with a key, e.g. bind f12 screenshot)"); return; }
            Screenshot.Want();
        });

        Add("unbind", "`unbind <key>` or `unbind all`", a =>
        {
            var k = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            if (k == "all") { Binds.Clear(); DevConsole.Log("all binds cleared"); return; }
            DevConsole.Log(Binds.Unbind(k) ? $"unbound {k}" : $"no bind on {(k.Length > 0 ? k : "?")}  (type \"bind\" to list)");
        });



        Add("shading", "`shading on|off` - live lighting sliders + presets", a =>
        {
            var w = a.Length > 1 ? a[1].ToLowerInvariant() : "";
            switch (w)
            {
                case "on":
                    Shading.ShadingPanel.Open = true;
                    Shading.ShadingPanel.Apply();
                    DevConsole.Log("shading: ON - arrow keys pick and adjust, or drag a bar with the mouse.");
                    DevConsole.Log("  Specular spread is the one that softens the \"polygon shaped\" highlight.");
                    DevConsole.Log("  " + Shading.ShadingPanel.Status());
                    return;

                case "off":
                    Shading.ShadingPanel.Open = false;
                    Shading.ShadingPanel.Apply();
                    DevConsole.Log("shading: OFF - the game's own values are being played back");
                    return;

                case "reset":
                    Shading.ShadingPanel.Reset();
                    Shading.ShadingPanel.Apply();
                    DevConsole.Log("shading: back to the level defaults");
                    return;

                case "save":
                    if (a.Length < 3) { DevConsole.Log("usage: shading save <name>"); return; }
                    Shading.ShadingPanel.SaveCurrent(string.Join(" ", a[2..]));
                    DevConsole.Log($"shading: saved preset '{string.Join(" ", a[2..])}'");
                    return;

                case "preset":
                    if (a.Length < 3)
                    {
                        DevConsole.Log("presets: Default  " + string.Join("  ", Shading.ShadingPanel.PresetNames));
                        return;
                    }
                    var nm = string.Join(" ", a[2..]);
                    if (!Shading.ShadingPanel.ApplyPreset(nm)) { DevConsole.Log($"no preset '{nm}'"); return; }
                    Shading.ShadingPanel.Open = true;
                    DevConsole.Log($"shading: preset '{nm}' applied");
                    return;

                case "delete":
                    if (a.Length < 3) { DevConsole.Log("usage: shading delete <name>"); return; }
                    var dn = string.Join(" ", a[2..]);
                    DevConsole.Log(Shading.ShadingPanel.Delete(dn) ? $"deleted preset '{dn}'" : $"no preset '{dn}'");
                    return;

                case "" or "show":
                    DevConsole.Log($"shading: {(Shading.ShadingPanel.Open ? "ON" : "off")}  -  {Shading.ShadingPanel.Status()}");
                    foreach (var p in Shading.ShadingPanel.Params)
                    {
                        float v = Shading.ShadingPanel.Get(p.Key);
                        bool def = MathF.Abs(v - p.Def) < 1e-6f;
                        DevConsole.Log($"  {p.Label,-16} {v,7:0.##}{(def ? "   (default)" : "")}   {p.Hint}");
                    }
                    DevConsole.Log("  presets: Default  " + string.Join("  ", Shading.ShadingPanel.PresetNames));
                    return;

                default:
                    // `shading <label> <value>` - set one slider without the panel
                    var hit = Shading.ShadingPanel.Params.FirstOrDefault(p =>
                        p.Key.Equals(w, StringComparison.OrdinalIgnoreCase) ||
                        p.Label.Replace(" ", "").Equals(w.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
                    if (hit is not null && a.Length > 2 && float.TryParse(a[2], out var nv))
                    {
                        Shading.ShadingPanel.SetValue(hit.Key, nv);
                        DevConsole.Log($"{hit.Label} = {Shading.ShadingPanel.Get(hit.Key):0.##}");
                        return;
                    }
                    DevConsole.Log("usage: shading on|off|reset|show | shading <slider> <value>");
                    DevConsole.Log("       shading save <name> | shading preset <name> | shading delete <name>");
                    return;
            }
        });

        Add("tpf", "what the live texture replacement is doing", _ =>
        {
            DevConsole.Log("tpf: " + Tpf.TextureSwap.Status());
            DevConsole.Log("inventory (live): " + Tpf.LiveDraw.Status());
            if (!Tpf.TextureSwap.Installed)
                DevConsole.Log("  (no .tpf mods enabled, or the list was not written at launch)");
        });

        Add("overlay", "what the overlay is doing", _ =>
        {
            DevConsole.Log($"screen {Renderer.ScreenW}x{Renderer.ScreenH}, font ready: {Renderer.FontReady}");
            DevConsole.Log($"frames drawn: {Renderer.Frames}");
        });
    }

    /// <summary>Every command name, for completion.</summary>

    // ── the `show` readouts, shared with each command's own `show` sub ──────────────────────
    static string FpsText() => Tuning.MaxFps == 0 ? "uncapped" : Tuning.MaxFps.ToString();

    static void ShowStamina()
    {
        DevConsole.Log($"stamina drain   = {Tuning.Pct(Tuning.Drain)}");
        DevConsole.Log($"stamina recover = {Tuning.Pct(Tuning.Recover)}");
        DevConsole.Log($"stamina delay = {(Tuning.Delay is null ? "game default" : Tuning.Delay + "s")}");
    }

    static void ShowDtm() =>
        DevConsole.Log("damage taken multiplier = " + (Tuning.DamageTaken is null
            ? "100% (normal)"
            : $"{Math.Round(Tuning.DamageTaken.Value * 100)}%{(Tuning.DamageTaken == 0 ? " (invincible)" : "")}"));

    static void ShowHealth()
    {
        if (!GameApi.ReadHealth(out var cur, out var max))
        {
            DevConsole.Log("health: no player loaded (" +
                (Tuning.MaxOverride is null ? "default max" : $"max override = {Tuning.MaxOverride}") + ")");
            return;
        }
        DevConsole.Log($"health = {cur:F1} / {max:F1}" +
            (Tuning.MaxOverride is null ? "  (default max)" : $"  (max override = {Tuning.MaxOverride})"));
    }

    /// <summary>Anything a person might type for the slowdown switch.</summary>
    static bool IsSlowdown(string w) =>
        w.ToLowerInvariant() is "slowdown" or "slowdowns" or "slow" or "pause" or "menupause";

    /// <summary>
    /// The one place the slowdown switch is driven from, whichever spelling got here.
    /// </summary>
    /// <remarks>
    /// ⚠ `disable slowdown` MEANS `slowdown off`. Reading it the other way round — "disable" being
    /// passed through as the word "off" of a thing called slowdown — is the trap: `slowdown
    /// disable` and `disable slowdown` have to end up in the same state, so both words are mapped
    /// here instead of each command inventing its own sense of on.
    /// </remarks>
    static void Slow(string word)
    {
        switch (word.ToLowerInvariant())
        {
            case "off" or "remove" or "removed" or "disable" or "disabled" or "none" or "0":
                if (Slowdown.Set(true, DevConsole.Log))
                    DevConsole.Log("slowdown REMOVED - the ESC menu no longer freezes the world");
                return;
            case "on" or "keep" or "enable" or "enabled" or "back" or "1" or "reset" or "default":
                if (Slowdown.Set(false, DevConsole.Log))
                    DevConsole.Log("slowdown back on - the game pauses as it ships");
                return;
            case "show" or "status" or "":
                Slowdown.Show();
                return;
            default:
                DevConsole.Log("usage: slowdown off | slowdown on | slowdown show   "
                               + "(`disable slowdown` / `enable slowdown` do the same)");
                return;
        }
    }

    /// <summary>What to call this player in a session: what the launcher said, else the machine.</summary>
    internal static string PlayerName() =>
        Options.PlayerName.Length > 0 ? Options.PlayerName
            : (Environment.GetEnvironmentVariable("USERNAME") ?? "player");

    public static string[] Names => [.. _cmds.Select(c => c.Name).OrderBy(n => n)];

    /// <summary>
    /// The sub-words a command accepts, for completion after the first word.
    /// </summary>
    /// <remarks>Mirrors the JS console's SUBCMDS table so the same things complete.</remarks>
    static readonly Dictionary<string, string[]> _subs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["help"] = [],
        ["reset"] = ["all", "fov", "pov", "camera", "max_fps"],
        ["show"] = ["fov", "pov", "camera", "all"],
        ["achievement"] = [],
        ["load"] = [.. Levels.Keys.OrderBy(k => k)],
        ["set"] = ["all", .. Inventory.Items.Keys.Concat(FlaskItems.Names).OrderBy(k => k), .. Levels.Keys.Where(k => k.StartsWith('c')).OrderBy(k => k)],
        ["cap"] = ["all", .. Inventory.Items.Keys.OrderBy(k => k)],
        ["stamina"] = ["drain", "recover", "delay", "show", "off"],
        ["damagetakenmultiplier"] = ["show", "off"],
        ["cherrybombdamage"] = ["show", "reset"],
        ["caltropsdamage"] = ["show", "reset"],
        ["timebombdamage"] = ["show", "reset"],
        ["snowballdammage"] = ["show", "reset"],
        ["snowballdamage"] = ["show", "reset"],
        ["snowballstunduration"] = ["show", "reset"],
        ["flaskofstrengthdamage"] = ["show", "reset"],
        ["flaskofstrengthdammage"] = ["show", "reset"],
        ["flaskofspeedboost"] = ["show", "reset"],
        ["flaskofkirefill"] = ["show", "reset"],
        ["flaskofironskinarmor"] = ["show", "reset"],
        ["shadowstepdistance"] = ["show", "reset"],
        ["hardcoremode"] = ["enable", "disable"],
        ["max_fps"] = ["reset"],
        ["show"] = ["all", "fov", "pov", "camera", "stamina", "damagetakenmultiplier", "cherrybombdamage", "caltropsdamage", "timebombdamage", "snowballdammage", "snowballstunduration", "flaskofstrengthdamage", "flaskofspeedboost", "flaskofkirefill",
                    "flaskofironskinarmor", "shadowstepdistance", "maxhealth", "hardcoremode", "max_fps", "shurikenspeed", "slowdown", "mp", "binds"],
        ["reset"] = ["all", "fov", "pov", "camera", "max_fps", "stamina", "damagetakenmultiplier", "cherrybombdamage", "caltropsdamage",
                     "timebombdamage", "snowballdammage", "snowballstunduration", "flaskofstrengthdamage", "flaskofspeedboost", "flaskofkirefill", "flaskofironskinarmor", "shadowstepdistance", "maxhealth", "hardcoremode", "binds", "shurikenspeed", "slowdown"],
        ["shurikenspeed"] = ["start", "show", "stop", "reset"],
        ["slowdown"] = ["off", "on", "show"],
        ["join"] = [],
        ["disable"] = ["slowdown"],
        ["enable"] = ["slowdown"],
        ["unbind"] = ["all"],
        ["shading"] = ["on", "off", "reset", "show", "save", "preset", "delete"],
        // bind takes a key then a command, so the second word completes against the command list
        ["bind"] = [],
        ["heal"] = ["full"],
        ["maxhealth"] = ["show"],
        ["scroll"] = ["all", .. Scrolls.All.Select(s => s.Name)],
        // ⚠ inline, not PosWords: static fields initialise in TEXT ORDER and PosWords comes later
        ["pos"] = ["show", "set", "save", "goto", "marks", "forget"],
        ["position"] = ["show", "set", "save", "goto", "marks", "forget"],
        ["player"] = ["position"],
        ["timescale"] = ["reset", "50", "100", "200"],
        ["speedrun"] = ["on", "off", "reset"],
        ["headshot"] = ["show", "reset", "debug", "100", "500"],
        ["bodyshot"] = ["show", "reset", "50", "100"],
        ["dartdamage"] = ["show", "reset", "50", "200"],
        ["display"] = ["speedrun"],
        ["respawn"] = ["samurais"],
        ["snowpile"] = ["list", "save", "unsave", "clear", "bright", "look", "show"],
        ["costume"] = Mp.Costume.Names,
        ["p2"] = ["swap", "mirror", "yaw", "park", "nodust", "noitems", "nocloth", "noswitchfx", "nofx", "wallfx", "grouppos", "movenotice", "underplayer"],
        ["samurai"] = ["dump"],
    };

    static readonly string[] PosWords = ["show", "set", "save", "goto", "marks", "forget"];

    /// <summary>The word after the sub-word, for completion and colouring of a third word.</summary>
    public static string[] ThirdNames(string cmd, string second)
    {
        cmd = cmd.ToLowerInvariant(); second = second.ToLowerInvariant();
        if (cmd == "scroll") return ["on", "off"];
        if (cmd == "set" && TryLevel(second, out _)) return ["statues", "animals", "shrines", "ingredients", "coins", "tengu"];
        if (cmd is "pos" or "position" && second is "goto" or "forget" or "tp") return Position.MarkNames;
        if (cmd == "player" && second is "position" or "pos") return PosWords;
        return [];
    }

    /// <summary>Is this a real command? Used to colour the input line.</summary>
    public static bool Exists(string name) => Find(name) is not null;

    public static string[] SubNames(string cmd)
    {
        if (string.Equals(cmd, "help", StringComparison.OrdinalIgnoreCase)) return Names;
        // `load` completes the CUSTOM levels too -- the ones Mod Studio's Build & Play and the mods
        // put in Scenes\Locations -- not only the shipped list (the author 2026-11-30: "missing auto
        // complete suggestion in game but it did load")
        if (string.Equals(cmd, "load", StringComparison.OrdinalIgnoreCase)) return [.. CustomLevelNames(), .. _subs["load"]];
        if (cmd.ToLowerInvariant() is "tp" or "teleport") return Position.MarkNames;
        return _subs.TryGetValue(cmd, out var v) ? NotShipped.Count == 0 ? v : [.. v.Where(s => !NotShipped.Contains(s))] : [];
    }

    static string[] _customLevels = [];
    static long _customLevelsAt = -1;

    /// <summary>Every level file in a non-shipped Locations folder (re-read at most every 3 s: completion asks every frame).</summary>
    static string[] CustomLevelNames()
    {
        long now = Environment.TickCount64;
        if (_customLevelsAt >= 0 && now - _customLevelsAt < 3000) return _customLevels;
        _customLevelsAt = now;
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? Environment.CurrentDirectory;
            var root = Path.Combine(dir, "Scenes", "Locations");
            var names = new List<string>();
            if (Directory.Exists(root))
                foreach (var d in Directory.GetDirectories(root))
                {
                    var code = Path.GetFileName(d);
                    if (code.Length == 3 && (code[0] is 'C' or 'c') && char.IsDigit(code[1]) && char.IsDigit(code[2])) continue;   // shipped
                    foreach (var z in Directory.GetFiles(d, "*.zip"))
                    {
                        var n = Path.GetFileNameWithoutExtension(z);
                        if (n.Count(char.IsLetterOrDigit) >= 3 && !n.Contains('.')) names.Add(n);
                    }
                }
            _customLevels = [.. names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];
        }
        catch { }
        return _customLevels;
    }

    static Cmd? Find(string name) =>
        _cmds.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Accepts a static 0x4xxxxx address and rebases it, or a raw runtime address.</summary>
    static bool TryAddr(string s, out IntPtr at)
    {
        at = IntPtr.Zero;
        s = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
        if (!uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v))
        { DevConsole.Log("not a hex address"); return false; }
        // the console's RE'd addresses are all written against the 0x400000 image
        at = v is >= 0x400000 and < 0x1000000 ? Mem.Va(v) : (IntPtr)v;
        return true;
    }

    /// <summary>How many commands registered, for the startup log.</summary>
    public static void Announce() => Win32.Log($"console: {_cmds.Count} command(s) registered");

    public static void Run(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        var cmd = Find(parts[0]);
        if (cmd is null) { DevConsole.Log($"unknown command '{parts[0]}' — try 'help'"); return; }
        cmd.Run(parts);
    }
}
