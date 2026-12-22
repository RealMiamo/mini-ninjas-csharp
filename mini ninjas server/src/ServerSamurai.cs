// The server's own samurai brain: idle guards, squad patrols, and -- step 2 -- noticing, chasing,
// engaging and giving up, so every samurai is in the same place on every screen.
//
// The author (2026-11-22): "all samurai states owned by the server, without having to run a third game ...
// i want the server to make the samurai act like a normal samurai". (2026-11-24): "positions
// everywhere". No player is the host and no game runs here: the copies report each level's STRIPPED
// samurai data once (squads, members, idle spot and facing, a patrol squad's waypoint route), the
// server runs them, and every copy is told the same ORDERS. A copy passes an order to its samurai as
// the game's own move order, so the samurai walks/runs with its own animation and pathfinding --
// moving them from outside crashed the game three times; ordering them never did.
//
// The FIGHT itself: once a samurai reaches its target, the TARGET PLAYER'S copy gives it back its own
// game AI (blocking, attacks, hits and damage need the real thing, and the damage lands on that
// player anyway), and that copy reports where the samurai is ("spos"); the server passes that on, and
// every other copy's samurai follow it there. Who is noticed, who is chased, by whom, and when a
// samurai gives up are all decided HERE.
//
// Reversed from the game (the dumps of C01 / C07, 2026-11-22): a patrol belongs to the SQUAD
// (CPPScript::ZSquad +0xd0 = ZPatrolBehaviourGoal), its route is a REFTAB of level waypoint objects
// visited in order, at walking pace, soldiers not kept in step. An idle soldier stands at its
// ZIdleGoal spot facing its direction. A squad fights together: one member noticing wakes the squad.

using System.Text.Json.Nodes;

namespace MiniNinjas.Mp;

public sealed class SamuraiWorld
{
    /// <summary>Walking pace, units a second (patrols and walking back).</summary>
    public const double WalkSpeed = 150;
    /// <summary>Running pace (chasing).</summary>
    public const double RunSpeed = 420;
    /// <summary>How long a patrol squad stands at a waypoint before going on.</summary>
    public const double WaypointPause = 1.0;
    /// <summary>Soldiers are spread around the point they walk to, this far apart.</summary>
    public const double Spacing = 90;

    /// <summary>A player this close is noticed from any side; out to NoticeFar only in front.</summary>
    /// <remarks>
    /// ⚠ THIS IS THE SERVER'S OWN GUESS, and it cannot see walls, so it stays short. The game's samurai
    /// see 2000 ahead (its settings +0x164): the copies report what a samurai's own eyes have ("esee",
    /// <see cref="Sees"/>), and that is noticing too, however far.
    /// </remarks>
    public const double NoticeNear = 350, NoticeFar = 1000, NoticeHalfAngleCos = 0.5;   // 60 degrees each side
    /// <summary>A copy's "this samurai sees my player" counts for this long (it is said ten times a second).</summary>
    public const double EyesFresh = 0.5;
    /// <summary>Close enough to fight: the target's copy takes the samurai over.</summary>
    public const double EngageRange = 300;
    /// <summary>
    /// ⚠ A FIGHT IS STICKY. Further than this from its target for DisengageAfter seconds, a fighting
    /// samurai chases again. It was 650 at once: a ninja's roll or jump crossed it every few seconds,
    /// and each flip took the samurai's own AI away and gave it back -- the samurai that "can't figure
    /// out which player they want to attack" (the author, 2026-11-24). While it fights, the target's copy
    /// runs its own AI, and that AI chases a player who steps back by itself.
    /// </summary>
    public const double DisengageRange = 1200, DisengageAfter = 2;
    /// <summary>A chasing samurai turns to another player this much closer than its target, at most this often.</summary>
    public const double RetargetCloser = 400, RetargetNear = 550, RetargetEvery = 3;
    /// <summary>A samurai this close to the player with fewer samurai on them may be moved over to them.</summary>
    public const double RebalanceNear = 1200;
    /// <summary>
    /// A target further than this for LoseAfter seconds is given up. (It was 2200, with noticing at 1000
    /// at most; a samurai that notices at 2000 by its own eyes would have given up almost at once.)
    /// </summary>
    public const double LoseRange = 3200, LoseAfter = 4;
    /// <summary>
    /// A samurai that has run this far from WHERE ITS CHASE BEGAN gives up (it would chase across the map).
    /// </summary>
    /// <remarks>
    /// ⚠ FROM WHERE THE CHASE BEGAN, NOT ITS POST: a patrol's "post" is where it spawned (the start of
    /// its route), and a squad that noticed a player 4000 along its route gave up the moment it moved
    /// -- C08's patrol gave up 4 s into the chase, one samurai after another (the author 2026-12-09: "their
    /// behaviour is much more passive").
    /// </remarks>
    public const double LeashRange = 4000;
    /// <summary>
    /// Walking back after giving up ends here at the latest (seconds): at home, or this long after it
    /// set off (the walk's own time x ReturnSlack, at least ReturnMin, at most ReturnMax).
    /// </summary>
    /// <remarks>
    /// ⚠ A SAMURAI STUCK "GOING BACK" IS DEAF: it noticed nobody, and every copy had its own senses
    /// off -- C08's patrol (the GAME walks it: nothing took it to its post) went back for the rest of
    /// the session and the players killed all five without a fight (2026-12-09 15:07-15:09).
    /// </remarks>
    public const double ReturnMin = 6, ReturnMax = 40, ReturnSlack = 1.5;
    /// <summary>Walking back, it notices players again once it is this much of the leash from where its chase began.</summary>
    public const double RenoticeLeash = 0.6;
    /// <summary>A position report older than this is not trusted; the server's own reckoning is used.</summary>
    public const double ReportFresh = 1.0;

    public enum Mode { Post, Chase, Engage, Return }

    public sealed class Member
    {
        public long Id, Prim;
        public double X, Y, Z, Dx, Dz;          // idle spot and facing (the post)
        // the server's picture of it
        public Mode Mode = Mode.Post;
        public int Target;                      // player id it is after (Chase / Engage)
        public double Px, Py, Pz, Fx, Fz = 1;   // where it is reckoned to be, and its facing
        public double ReportAt;                 // when Px.. last came from its authority copy
        public double FarSince;                 // the target has been beyond LoseRange since then
        public double OutSince;                 // fighting, the target has been beyond DisengageRange since then
        public double TargetAt;                 // when it took its current target
        public double Ax, Ay, Az;               // where its chase began (the leash is from here)
        public bool Anchored;                   // Ax.. are set (it has chased since it was last at its post)
        public double ReturnBy;                 // walking back: at its post by then, or it is at peace anyway
        public Dictionary<int, double>? SeenBy; // player -> when its own eyes last had them (their copy says so)
        public bool Dead;
        public long Squad;
    }

    public sealed class Squad
    {
        public long Id;
        public List<Member> Members = new();
        public List<(double X, double Y, double Z)> Route = new();
        public bool EndAsIdle;
        public int MoveSet;
        /// <summary>
        /// Its own behaviour is the GAME's on the copies (a patrol whose route could not be read): the
        /// server only notices for it and runs its chases; walking back is to where the chase began.
        /// </summary>
        public bool GameRuns;
        // the patrol's state, run here
        public int Target = -1;
        public double LeaveAt;                  // when it sets off for the next waypoint
        public double ArriveAt;                 // when it is reckoned to be at the current one
        public double Px, Py, Pz;               // where the squad is reckoned to be
        public bool Patrolling => Route.Count >= 2;
        // ⚠ ITS AUTHORITY: the copy that runs (and reports) its samurai while nobody is being chased --
        // the player NEAREST the squad, not the lowest player number. A copy whose player is far away
        // does not move its samurai's drawn position at all (ZActor::UpdatePosition 0x518320 returns
        // at once for an actor off its screen and further than [0x7717f0] from its camera) while its
        // pathfinder walks on, so it reported a samurai frozen in place, then a jump when it came into
        // view -- the other copy showed that as samurai teleporting (the author 2026-12-08).
        public int Auth, AuthWant;
        public double AuthWantSince;
    }

    public readonly int Level;
    public readonly Dictionary<long, Squad> Squads = new();
    readonly Dictionary<long, Member> _members = new();
    /// <summary>
    /// The current order per samurai. kind 0 = stand at (x,y,z) facing (dx,dz); 1 = walk to (x,y,z);
    /// 2 = chase player `target` (its copy runs at it; the others follow the samurai, (sx,sy,sz));
    /// 3 = engage player `target` (its copy's own AI fights; the others follow (sx,sy,sz)).
    /// </summary>
    /// <para>Auth = the player whose copy runs this samurai and reports where it is (orders v3).</para>
    public readonly Dictionary<long, (int Seq, int Kind, double X, double Y, double Z, double Dx, double Dz, int Target, double Sx, double Sy, double Sz, int Auth)> Orders = new();
    private int _seq;
    private double _lastStep;
    public bool Changed;
    /// <summary>The players the last step saw on this level (sent with the orders: the copies log it).</summary>
    public List<int> SeenPlayers = new();
    /// <summary>The players the last step had as HIDDEN (their copy says so: "hid": 1 in "pos").</summary>
    public List<int> HiddenPlayers = new();
    /// <summary>How often a hidden player would have been noticed / picked, had they not been hidden.</summary>
    public int HiddenUnseen, HiddenNotPicked;
    private static readonly HashSet<int> NoneHidden = new();
    public int Notices, GiveUps, Rebalances, AuthSwitches;
    /// <summary>Squads woken by a samurai's own eyes ("esee"), and by the server's own reckoning.</summary>
    public int WokenByEyes, WokenByRange;
    /// <summary>Why it gave up: its target far for a while, the leash, its target gone; and walks back ended by time.</summary>
    public int GiveUpsLost, GiveUpsLeash, GiveUpsGone, ReturnTimeouts, Renotices;
    /// <summary>A squad's authority moves to a player this much nearer to it, once that has held this long.</summary>
    public const double AuthSwitchCloser = 500, AuthSwitchAfter = 1.5;

    /// <summary>
    /// The player whose copy runs this samurai: its target's while it is after someone (that copy runs
    /// the fight), else its squad's authority (the nearest player). 0 = none picked yet.
    /// </summary>
    public int AuthOf(Member m)
    {
        if (m.Mode is Mode.Chase or Mode.Engage) return m.Target;
        return Squads.TryGetValue(m.Squad, out var sq) ? sq.Auth : 0;
    }

    /// <summary>The squad's authority: the player nearest its living samurai, held unless another is much nearer for a while.</summary>
    private void PickAuthority(Squad sq, List<(int Pid, double X, double Y, double Z)> players, double now)
    {
        if (players.Count == 0) return;
        double cx = 0, cz = 0; int n = 0;
        foreach (var m in sq.Members) if (!m.Dead) { cx += m.Px; cz += m.Pz; n++; }
        if (n == 0) return;
        cx /= n; cz /= n;
        double D(int pid) { foreach (var p in players) if (p.Pid == pid) return Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Z - cz) * (p.Z - cz)); return double.MaxValue; }
        int nearest = players.OrderBy(p => (p.X - cx) * (p.X - cx) + (p.Z - cz) * (p.Z - cz)).First().Pid;
        if (sq.Auth == 0 || !players.Any(p => p.Pid == sq.Auth))
        {
            if (sq.Auth != 0) AuthSwitches++;
            sq.Auth = nearest; sq.AuthWant = 0;
            return;
        }
        if (nearest == sq.Auth || D(sq.Auth) - D(nearest) < AuthSwitchCloser) { sq.AuthWant = 0; return; }
        if (sq.AuthWant != nearest) { sq.AuthWant = nearest; sq.AuthWantSince = now; return; }
        if (now - sq.AuthWantSince < AuthSwitchAfter) return;
        sq.Auth = nearest; sq.AuthWant = 0;
        AuthSwitches++;
    }

    /// <summary>An order whose authority changed is sent again (a new seq) with the new one.</summary>
    private void SyncAuth(Squad sq)
    {
        foreach (var m in sq.Members)
        {
            if (m.Dead || !Orders.TryGetValue(m.Id, out var o)) continue;
            int a = AuthOf(m);
            if (o.Auth == a) continue;
            Orders[m.Id] = (++_seq, o.Kind, o.X, o.Y, o.Z, o.Dx, o.Dz, o.Target, o.Sx, o.Sy, o.Sz, a);
            Changed = true;
        }
    }

    public SamuraiWorld(int level) => Level = level;

    /// <summary>One squad, as a copy reported it. The first report of a squad is kept.</summary>
    public bool Add(JsonObject msg)
    {
        var sid = (long)(msg["sq"]?.GetValue<double>() ?? 0);
        if (sid == 0 || Squads.ContainsKey(sid)) return false;
        var sq = new Squad { Id = sid };
        if (msg["m"] is JsonArray m)
        {
            var v = m.Select(n => n?.GetValue<double>() ?? double.NaN).ToList();
            for (int i = 0; i + 6 < v.Count; i += 7)
            {
                var mem = new Member { Id = (long)v[i], Prim = (long)v[i + 1], X = v[i + 2], Y = v[i + 3], Z = v[i + 4], Dx = v[i + 5], Dz = v[i + 6], Squad = sid };
                mem.Px = mem.X; mem.Py = mem.Y; mem.Pz = mem.Z; mem.Fx = mem.Dx; mem.Fz = mem.Dz;
                if (_members.ContainsKey(mem.Id)) continue;              // already in another squad
                sq.Members.Add(mem);
            }
        }
        if (msg["r"] is JsonArray r)
        {
            var v = r.Select(n => n?.GetValue<double>() ?? double.NaN).ToList();
            for (int i = 0; i + 2 < v.Count; i += 3)
                if (double.IsFinite(v[i]) && double.IsFinite(v[i + 1]) && double.IsFinite(v[i + 2]))
                    sq.Route.Add((v[i], v[i + 1], v[i + 2]));
        }
        if (msg["p"] is JsonArray p && p.Count >= 2)
        {
            sq.EndAsIdle = (p[0]?.GetValue<double>() ?? 0) != 0;
            sq.MoveSet = (int)(p[1]?.GetValue<double>() ?? 0);
        }
        sq.GameRuns = (msg["g"]?.GetValue<double>() ?? 0) != 0;
        if (sq.Members.Count == 0) return false;
        Squads[sid] = sq;
        foreach (var mem in sq.Members) _members[mem.Id] = mem;
        var lead = sq.Members[0];
        sq.Px = lead.X; sq.Py = lead.Y; sq.Pz = lead.Z;
        foreach (var mem in sq.Members)
            if (!sq.Patrolling) Order(mem, 0, mem.X, mem.Y, mem.Z, mem.Dx, mem.Dz);
        return true;
    }

    /// <summary>
    /// A copy's report for samurai it is the authority for: [id, x, y, z, ...] (width 4), or with
    /// "v": 2 [id, x, y, z, fx, fz, moveSet, clipKey, frame, rate, ...] (width 10).
    /// </summary>
    /// <returns>The rows that were accepted (the authority's), to be passed on to the other copies.</returns>
    public List<double> Report(int fromPid, int lowestPid, List<double> v, double now, int width = 4)
    {
        var ok = new List<double>();
        if (width < 4) width = 4;
        for (int i = 0; i + width - 1 < v.Count; i += width)
        {
            if (!_members.TryGetValue((long)v[i], out var m) || m.Dead) continue;
            if (!double.IsFinite(v[i + 1]) || !double.IsFinite(v[i + 2]) || !double.IsFinite(v[i + 3])) continue;
            // the samurai's authority: its target's copy while it is after someone, else the player
            // nearest its squad (the lowest player only until the first step has picked one)
            int a = AuthOf(m);
            bool auth = a != 0 ? fromPid == a : fromPid == lowestPid;
            if (!auth) continue;
            double dx = v[i + 1] - m.Px, dz = v[i + 3] - m.Pz;
            if (width >= 6 && double.IsFinite(v[i + 4]) && double.IsFinite(v[i + 5]) && v[i + 4] * v[i + 4] + v[i + 5] * v[i + 5] > 1e-4)
            {
                double l = Math.Sqrt(v[i + 4] * v[i + 4] + v[i + 5] * v[i + 5]); m.Fx = v[i + 4] / l; m.Fz = v[i + 5] / l;
            }
            else if (dx * dx + dz * dz > 1) { double l = Math.Sqrt(dx * dx + dz * dz); m.Fx = dx / l; m.Fz = dz / l; }
            m.Px = v[i + 1]; m.Py = v[i + 2]; m.Pz = v[i + 3];
            m.ReportAt = now;
            for (int k = 0; k < width; k++) ok.Add(v[i + k]);
        }
        return ok;
    }

    /// <summary>
    /// Samurai at peace whose own eyes have this player, as the player's copy says ("esee"): the game's
    /// own range, cone, walls and grass. Any copy may say it, about its own player only.
    /// </summary>
    public void Sees(int pid, IEnumerable<double> ids, double now)
    {
        if (HiddenPlayers.Contains(pid)) return;        // said of a hidden ninja: not seen, now or a moment later
        foreach (var v in ids)
            if (double.IsFinite(v) && _members.TryGetValue((long)v, out var m) && !m.Dead)
                (m.SeenBy ??= new())[pid] = now;
    }

    /// <summary>A samurai's health reached zero (the shared table): it is no one's to run any more.</summary>
    public void MarkDead(long id)
    {
        if (!_members.TryGetValue(id, out var m) || m.Dead) return;
        m.Dead = true;
        if (Orders.Remove(id)) Changed = true;
    }

    private void Order(Member m, int kind, double x, double y, double z, double dx, double dz, int target = 0)
    {
        if (m.Dead) return;
        int auth = AuthOf(m);
        // ⚠ WHERE IT IS (Sx..) MATTERS ONLY TO A CHASE / FIGHT (the copies that are not its target
        // run it there when no position is coming in). For a stand or walk order it made a NEW order
        // every 30 units the samurai walked, and the authority copy re-gave the same walk each time.
        if (Orders.TryGetValue(m.Id, out var o) && o.Kind == kind && o.Target == target && o.Auth == auth
            && Math.Abs(o.X - x) < 1 && Math.Abs(o.Y - y) < 1 && Math.Abs(o.Z - z) < 1
            && (kind < 2 || (Math.Abs(o.Sx - m.Px) < 30 && Math.Abs(o.Sz - m.Pz) < 30))) return;
        Orders[m.Id] = (++_seq, kind, x, y, z, dx, dz, target, m.Px, m.Py, m.Pz, auth);
        Changed = true;
    }

    /// <summary>Run every samurai: patrols, noticing, chasing, engaging, giving up.</summary>
    /// <param name="players">The players on THIS level: (pid, x, y, z).</param>
    /// <param name="hidden">
    /// The players whose ninja is HIDDEN (in grass, camouflaged, on a balance rope). ⚠ A hidden ninja
    /// is never a NEW target -- not noticed, not split onto, not switched or rebalanced to (the author
    /// 2026-12-09: "when a ninja is hidden and the samurais havent seem it then dont make the samurais
    /// target it"). A samurai already after a ninja who hides has seen them: it keeps them.
    /// </param>
    public void Step(double now, List<(int Pid, double X, double Y, double Z)> players, ISet<int>? hidden = null)
    {
        double dt = _lastStep == 0 ? 0.1 : Math.Clamp(now - _lastStep, 0, 0.5);
        _lastStep = now;
        var hid = hidden ?? NoneHidden;
        var byPid = players.ToDictionary(p => p.Pid);
        SeenPlayers = players.Select(p => p.Pid).OrderBy(p => p).ToList();
        HiddenPlayers = players.Where(p => hid.Contains(p.Pid)).Select(p => p.Pid).OrderBy(p => p).ToList();
        var visible = players.Where(p => !hid.Contains(p.Pid)).ToList();
        // how many samurai are already on each player: targets are spread evenly (the author's choice)
        var load = players.ToDictionary(p => p.Pid, _ => 0);
        foreach (var m in _members.Values)
            if (!m.Dead && m.Mode is Mode.Chase or Mode.Engage && load.ContainsKey(m.Target)) load[m.Target]++;

        foreach (var sq in Squads.Values)
        {
            PickAuthority(sq, players, now);
            // ── noticing: one member seeing a player wakes the whole squad ──
            int spotted = 0;
            foreach (var m in sq.Members)
            {
                if (m.Dead || !CanNotice(m)) continue;
                int who = ByEyes(m, visible, now);
                bool eyes = who != 0;
                if (!eyes) who = Notice(m, visible);
                if (who == 0 && HiddenPlayers.Count > 0 && Notice(m, players) != 0) HiddenUnseen++;
                if (who != 0) { spotted = who; if (eyes) WokenByEyes++; else WokenByRange++; break; }
            }
            if (spotted != 0)
                foreach (var m in sq.Members)
                {
                    if (m.Dead || m.Mode is Mode.Chase or Mode.Engage || !CanNotice(m)) continue;
                    // a samurai walking back keeps where its last chase began (its leash): one at its post starts a new one
                    if (m.Mode == Mode.Return) Renotices++;
                    else { m.Ax = m.Px; m.Ay = m.Py; m.Az = m.Pz; m.Anchored = true; }
                    // ⚠ SPLIT EVENLY (the author 2026-11-24: "they dont attack split between the players"): the
                    // player in reach with the FEWEST samurai on them; the noticed one wins a tie. It was
                    // "only if another has two fewer", which gave 4 to the noticed player and 2 to the other.
                    int t = spotted;
                    // seen from far off, a player a little further than the seen one is in reach too
                    double reach = Math.Max(NoticeFar * 1.5, Dist(m, byPid[spotted]) + 500);
                    foreach (var p in players)
                        if (p.Pid != t && Dist(m, p) < reach && load.GetValueOrDefault(p.Pid) < load.GetValueOrDefault(t))
                        {
                            if (hid.Contains(p.Pid)) { HiddenNotPicked++; continue; }   // not seen: not split onto
                            t = p.Pid;
                        }
                    m.Mode = Mode.Chase; m.Target = t; m.FarSince = 0; m.OutSince = 0; m.TargetAt = now;
                    load[t] = load.GetValueOrDefault(t) + 1;
                    Notices++;
                }

            foreach (var m in sq.Members)
            {
                if (m.Dead) continue;
                switch (m.Mode)
                {
                    case Mode.Chase:
                    case Mode.Engage:
                    {
                        if (!byPid.TryGetValue(m.Target, out var p)) { GiveUp(sq, m, now, 2); break; }
                        double d = Dist(m, p);
                        // ⚠ ITS TARGET IS SUDDENLY FAR (died and started over at the level's start, or ran
                        // off): another player close by is fought instead of walking home -- giving up
                        // with an enemy at its feet was the "go aggro then regret it" The author saw
                        if (d > NoticeFar)
                        {
                            int best = 0; double bestD = NoticeFar;
                            foreach (var q in visible)
                            {
                                if (q.Pid == m.Target) continue;
                                double dq = Dist(m, q);
                                if (dq < bestD && Math.Abs(q.Y - m.Py) < 400) { best = q.Pid; bestD = dq; }
                            }
                            if (best != 0)
                            {
                                load[m.Target] = Math.Max(0, load.GetValueOrDefault(m.Target) - 1);
                                m.Target = best; m.TargetAt = now; m.FarSince = 0; m.OutSince = 0;
                                load[best] = load.GetValueOrDefault(best) + 1;
                                p = byPid[best]; d = bestD;
                                if (m.Mode == Mode.Engage && d > EngageRange) m.Mode = Mode.Chase;
                            }
                        }
                        if (d > LoseRange) { if (m.FarSince == 0) m.FarSince = now; else if (now - m.FarSince > LoseAfter) { GiveUp(sq, m, now, 0); break; } }
                        else m.FarSince = 0;
                        if (DistAnchor(m) > LeashRange) { GiveUp(sq, m, now, 1); break; }
                        // reckon it on, if its authority has gone quiet
                        if (now - m.ReportAt > ReportFresh && m.Mode == Mode.Chase) Advance(m, p.X, p.Y, p.Z, RunSpeed, dt, EngageRange * 0.8);
                        // chasing: the player standing much nearer is the one it goes for (not while fighting)
                        if (m.Mode == Mode.Chase && now - m.TargetAt > RetargetEvery)
                            foreach (var q in visible)
                            {
                                if (q.Pid == m.Target) continue;
                                double dq = Dist(m, q);
                                if (dq < RetargetNear && dq < d - RetargetCloser)
                                {
                                    load[m.Target] = Math.Max(0, load.GetValueOrDefault(m.Target) - 1);
                                    m.Target = q.Pid; m.TargetAt = now; p = q; d = dq;
                                    load[q.Pid] = load.GetValueOrDefault(q.Pid) + 1;
                                    break;
                                }
                            }
                        if (m.Mode == Mode.Chase && d < EngageRange) { m.Mode = Mode.Engage; m.OutSince = 0; }
                        else if (m.Mode == Mode.Engage)
                        {
                            if (d <= DisengageRange) m.OutSince = 0;
                            else if (m.OutSince == 0) m.OutSince = now;
                            else if (now - m.OutSince > DisengageAfter) { m.Mode = Mode.Chase; m.OutSince = 0; }
                        }
                        double fx = p.X - m.Px, fz = p.Z - m.Pz, fl = Math.Sqrt(fx * fx + fz * fz);
                        if (fl > 1e-3) { fx /= fl; fz /= fl; } else { fx = m.Fx; fz = m.Fz; }
                        Order(m, m.Mode == Mode.Chase ? 2 : 3, p.X, p.Y, p.Z, fx, fz, m.Target);
                        break;
                    }
                    case Mode.Return:
                    {
                        var (hx, hy, hz) = Home(sq, m);
                        if (now - m.ReportAt > ReportFresh) Advance(m, hx, hy, hz, WalkSpeed, dt, 0);
                        bool home = Math.Abs(m.Px - hx) + Math.Abs(m.Pz - hz) < 120;
                        // ⚠ NEVER BACK FOREVER: a samurai nothing walks home (its squad is the game's, or
                        // its path is blocked) is at peace once its time is up -- noticing again from there
                        if (home || now >= m.ReturnBy)
                        {
                            if (!home) ReturnTimeouts++;
                            m.Mode = Mode.Post; m.Target = 0; m.Anchored = false;
                        }
                        else Order(m, 1, hx, hy, hz, m.Dx, m.Dz);
                        break;
                    }
                }
            }

            // ── ⚠ REBALANCE (the author 2026-11-24: "they dont attack distributed between the players like we
            // talked about"): the targets were only split when a squad woke, so a squad that woke next
            // to one player stayed on that player -- and later all switched to the other together.
            // Now, while one player has 2+ more samurai on them than another player who is close to
            // some of them, one of those samurai (the nearest to the lighter player) goes over --
            // one every RetargetEvery seconds at most per samurai, so it settles evenly.
            if (players.Count >= 2 && visible.Count >= 1)
            {
                var heavy = players.OrderByDescending(p => load.GetValueOrDefault(p.Pid)).First();
                var light = visible.OrderBy(p => load.GetValueOrDefault(p.Pid)).First();     // never onto a hidden ninja
                if (heavy.Pid != light.Pid && load.GetValueOrDefault(heavy.Pid) - load.GetValueOrDefault(light.Pid) >= 2)
                {
                    Member? pick = null; double best = RebalanceNear;
                    foreach (var m in sq.Members)
                    {
                        if (m.Dead || m.Target != heavy.Pid || m.Mode is not (Mode.Chase or Mode.Engage) || now - m.TargetAt < RetargetEvery) continue;
                        double dq = Dist(m, light);
                        if (dq < best && Math.Abs(light.Y - m.Py) < 400) { best = dq; pick = m; }
                    }
                    if (pick != null)
                    {
                        load[heavy.Pid] = load.GetValueOrDefault(heavy.Pid) - 1;
                        load[light.Pid] = load.GetValueOrDefault(light.Pid) + 1;
                        pick.Target = light.Pid; pick.TargetAt = now; pick.FarSince = 0; pick.OutSince = 0;
                        pick.Mode = best < EngageRange ? Mode.Engage : Mode.Chase;
                        Rebalances++;
                    }
                }
            }

            // ── at their posts: stand, or patrol (only while the whole squad is at peace) ──
            if (sq.Members.Any(x => !x.Dead && x.Mode != Mode.Post)) continue;
            if (!sq.Patrolling)
            {
                foreach (var m in sq.Members) if (!m.Dead) Order(m, 0, m.X, m.Y, m.Z, m.Dx, m.Dz);
                continue;
            }
            StepPatrol(sq, now);
        }
        // a samurai whose authority changed (its squad's nearest player, or the end of a chase) is re-sent
        foreach (var sq in Squads.Values) SyncAuth(sq);
    }

    /// <summary>The nearest player this samurai's own eyes have, as their copies say, or 0.</summary>
    private static int ByEyes(Member m, List<(int Pid, double X, double Y, double Z)> players, double now)
    {
        if (m.SeenBy == null) return 0;
        int best = 0; double bestD = LoseRange;                        // further off is an old position
        foreach (var p in players)
            if (m.SeenBy.TryGetValue(p.Pid, out var at) && now - at < EyesFresh && Dist(m, p) is var d && d < bestD) { best = p.Pid; bestD = d; }
        return best;
    }

    /// <summary>The player this samurai notices now by the server's own reckoning, or 0.</summary>
    private static int Notice(Member m, List<(int Pid, double X, double Y, double Z)> players)
    {
        int best = 0; double bestD = double.MaxValue;
        foreach (var p in players)
        {
            double dx = p.X - m.Px, dz = p.Z - m.Pz, dy = Math.Abs(p.Y - m.Py);
            if (dy > 400) continue;                                    // another floor
            double d = Math.Sqrt(dx * dx + dz * dz);
            bool seen = d < NoticeNear;
            if (!seen && d < NoticeFar && d > 1e-3)
            {
                double fl = Math.Sqrt(m.Fx * m.Fx + m.Fz * m.Fz);
                double cos = fl < 1e-3 ? 1 : (dx * m.Fx + dz * m.Fz) / (d * fl);
                seen = cos >= NoticeHalfAngleCos;
            }
            if (seen && d < bestD) { best = p.Pid; bestD = d; }
        }
        return best;
    }

    /// <param name="why">0 its target far for a while, 1 the leash, 2 its target gone from the level.</param>
    private void GiveUp(Squad sq, Member m, double now, int why)
    {
        if (m.Mode == Mode.Return) return;
        m.Mode = Mode.Return; m.Target = 0; m.FarSince = 0; m.OutSince = 0;
        GiveUps++;
        if (why == 0) GiveUpsLost++; else if (why == 1) GiveUpsLeash++; else GiveUpsGone++;
        var (hx, _, hz) = Home(sq, m);
        double walk = Math.Sqrt((m.Px - hx) * (m.Px - hx) + (m.Pz - hz) * (m.Pz - hz)) / WalkSpeed;
        m.ReturnBy = now + Math.Clamp(walk * ReturnSlack, ReturnMin, ReturnMax);
    }

    /// <summary>At its post, or walking back and well inside the leash of its last chase.</summary>
    private static bool CanNotice(Member m) =>
        m.Mode == Mode.Post || (m.Mode == Mode.Return && DistAnchor(m) < LeashRange * RenoticeLeash);

    /// <summary>
    /// Where a samurai goes back to: its idle spot, or its squad's current waypoint; for a squad the
    /// game runs, where its chase began (its route is the game's: that spot is on it).
    /// </summary>
    private static (double, double, double) Home(Squad sq, Member m)
    {
        if (sq.GameRuns && m.Anchored) return (m.Ax, m.Ay, m.Az);
        if (!sq.Patrolling || sq.Target < 0) return (m.X, m.Y, m.Z);
        var w = sq.Route[sq.Target];
        return (w.X, w.Y, w.Z);
    }

    /// <summary>Move the server's reckoning of a samurai toward a point (no report is coming in).</summary>
    private static void Advance(Member m, double x, double y, double z, double speed, double dt, double stopShort)
    {
        double dx = x - m.Px, dz = z - m.Pz, d = Math.Sqrt(dx * dx + dz * dz);
        if (d <= stopShort + 1) return;
        double step = Math.Min(speed * dt, d - stopShort);
        m.Px += dx / d * step; m.Pz += dz / d * step; m.Py += (y - m.Py) * Math.Min(1, step / Math.Max(d, 1));
        m.Fx = dx / d; m.Fz = dz / d;
    }

    private void StepPatrol(Squad sq, double now)
    {
        if (sq.Target < 0)
        {
            sq.Target = Enumerable.Range(0, sq.Route.Count).OrderBy(i => Dist(sq.Px, sq.Py, sq.Pz, sq.Route[i])).First();
            Send(sq, now);
            return;
        }
        // the reckoned walk, for noticing from the right place
        double frac = sq.ArriveAt > sq.LeaveAt - WaypointPause - 0.01 ? 1 : 0;
        if (now < sq.LeaveAt)
        {
            var to = sq.Route[sq.Target];
            foreach (var m in sq.Members)
                if (!m.Dead && now - m.ReportAt > ReportFresh) Advance(m, to.X, to.Y, to.Z, WalkSpeed, 0.1, 0);
            return;
        }
        var at = sq.Route[sq.Target];
        sq.Px = at.X; sq.Py = at.Y; sq.Pz = at.Z;
        sq.Target = (sq.Target + 1) % sq.Route.Count;
        Send(sq, now);
        _ = frac;
    }

    private void Send(Squad sq, double now)
    {
        var to = sq.Route[sq.Target];
        double d = Dist(sq.Px, sq.Py, sq.Pz, to);
        sq.ArriveAt = now + d / WalkSpeed;
        sq.LeaveAt = sq.ArriveAt + WaypointPause;
        double fx = to.X - sq.Px, fz = to.Z - sq.Pz, fl = Math.Sqrt(fx * fx + fz * fz);
        if (fl < 1e-3) { fx = 0; fz = 1; } else { fx /= fl; fz /= fl; }
        double sx = -fz, sz = fx;
        int n = sq.Members.Count;
        for (int i = 0; i < n; i++)
        {
            var m = sq.Members[i];
            m.Fx = fx; m.Fz = fz;
            double off = (i - (n - 1) / 2.0) * Spacing;
            Order(m, 1, to.X + sx * off, to.Y, to.Z + sz * off, fx, fz);
        }
    }

    private static double Dist(double x, double y, double z, (double X, double Y, double Z) p) =>
        Math.Sqrt((x - p.X) * (x - p.X) + (y - p.Y) * (y - p.Y) + (z - p.Z) * (z - p.Z));
    private static double Dist(Member m, (int Pid, double X, double Y, double Z) p) =>
        Math.Sqrt((m.Px - p.X) * (m.Px - p.X) + (m.Pz - p.Z) * (m.Pz - p.Z));
    /// <summary>How far it is from where its chase began (its post, if it has not chased since).</summary>
    private static double DistAnchor(Member m)
    {
        double ax = m.Anchored ? m.Ax : m.X, az = m.Anchored ? m.Az : m.Z;
        return Math.Sqrt((m.Px - ax) * (m.Px - ax) + (m.Pz - az) * (m.Pz - az));
    }

    /// <summary>Every order, as "eord" v3 packets of at most 12 samurai: [id, seq, kind, x, y, z, dx, dz, target, sx, sy, sz, auth].</summary>
    public List<JsonObject> OrderPackets()
    {
        var list = new List<JsonObject>();
        var rows = Orders.ToList();
        // ⚠ 12 ROWS A PACKET: a row is up to ~80 bytes of JSON, and 40 made a 1432-byte packet on a
        // 22-samurai level -- over the 1200 datagram limit, so it was never sent and no copy got an order
        const int perPacket = 12;
        for (int at = 0; at == 0 || at < rows.Count; at += perPacket)
        {
            var o = new JsonArray();
            foreach (var (id, v) in rows.Skip(at).Take(perPacket))
            {
                o.Add((JsonNode)id); o.Add((JsonNode)v.Seq); o.Add((JsonNode)v.Kind);
                o.Add((JsonNode)Math.Round(v.X, 1)); o.Add((JsonNode)Math.Round(v.Y, 1)); o.Add((JsonNode)Math.Round(v.Z, 1));
                o.Add((JsonNode)Math.Round(v.Dx, 3)); o.Add((JsonNode)Math.Round(v.Dz, 3));
                o.Add((JsonNode)v.Target);
                o.Add((JsonNode)Math.Round(v.Sx, 1)); o.Add((JsonNode)Math.Round(v.Sy, 1)); o.Add((JsonNode)Math.Round(v.Sz, 1));
                o.Add((JsonNode)v.Auth);
            }
            var pl = new JsonArray();
            foreach (var pid in SeenPlayers) pl.Add((JsonNode)pid);
            list.Add(new JsonObject { ["t"] = "eord", ["lvl"] = Level, ["o"] = o, ["v"] = 3, ["pl"] = pl, ["see"] = 1 });
            if (rows.Count == 0) break;
        }
        return list;
    }

    public string Describe() =>
        $"level {Level}: {Squads.Count} squad(s), {_members.Count} samurai " +
        $"({_members.Values.Count(m => m.Mode == Mode.Chase)} chasing, {_members.Values.Count(m => m.Mode == Mode.Engage)} fighting, " +
        $"{_members.Values.Count(m => m.Mode == Mode.Return)} going back, {_members.Values.Count(m => m.Dead)} dead), " +
        $"{Squads.Values.Count(s => s.Patrolling)} patrolling, {Squads.Values.Count(s => s.GameRuns)} run by the game; noticed {Notices} ({Renotices} while going back; squads woken by their own eyes {WokenByEyes}x, by the server's reckoning {WokenByRange}x), " +
        $"gave up {GiveUps} (target far {GiveUpsLost}, leash {GiveUpsLeash}, target gone {GiveUpsGone}), back by time {ReturnTimeouts}, rebalanced {Rebalances}; on players: " +
        string.Join(", ", _members.Values.Where(m => !m.Dead && m.Mode is Mode.Chase or Mode.Engage).GroupBy(m => m.Target).OrderBy(g => g.Key).Select(g => $"p{g.Key} x{g.Count()}")) +
        $"; run by: " + string.Join(", ", _members.Values.Where(m => !m.Dead).GroupBy(AuthOf).OrderBy(g => g.Key).Select(g => $"p{g.Key} x{g.Count()}")) +
        $" (authority moved {AuthSwitches}x)" +
        (HiddenPlayers.Count > 0 || HiddenUnseen + HiddenNotPicked > 0
            ? $"; hidden now: [{string.Join(", ", HiddenPlayers.Select(p => $"p{p}"))}] (unseen while hidden {HiddenUnseen}x, not split onto {HiddenNotPicked}x)" : "");
}
