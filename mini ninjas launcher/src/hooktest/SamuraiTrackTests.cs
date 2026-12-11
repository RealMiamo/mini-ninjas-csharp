using MiniNinjas.Overlay.Mp;

/// <summary>
/// The followed-samurai placing held to a bad network, without the game: an authority copy samples
/// a samurai walking / turning / running ten times a second on ITS clock, the datagrams arrive late,
/// bunched, out of order or not at all, and this copy draws it at 60 fps the way PlaceFrame does
/// (SamuraiTrack.Heard + SampleAt 150 ms back + Ease on a new track).
/// </summary>
/// <remarks>
/// ⚠ WHAT "TELEPORTING" IS, IN NUMBERS: a step of more than 40 units between two drawn frames (the
/// in-game "samurai placing:" line counts the same thing). A run at 600 units a second is 10 a frame.
/// </remarks>
static unsafe class SamuraiTrackTests
{
    public static int Fail { get; private set; }

    static void Is(bool ok, string what)
    {
        if (!ok) Fail++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
    }

    const double Delay = 150;          // SamuraiOrders.PLACE_DELAY_MS

    /// <summary>The samurai's true path (time in seconds): walks, turns, stands, runs, doubles back.</summary>
    static (float X, float Z, float H) Truth(double s)
    {
        // 0-3 s: walk +x at 300/s; 3-4 s: a quarter circle r=200 at 300/s; 4-5 s: stand;
        // 5-8 s: run at 600/s along -z then a sharp reverse at 6.5 s
        const float r = 200f;
        if (s < 0) s = 0;
        if (s < 3) return ((float)(300 * s), 0, MathF.PI / 2);
        float x0 = 900, z0 = 0;
        double arc = Math.PI / 2 * r / 300.0;             // ~1.047 s for a quarter
        if (s < 3 + arc)
        {
            double a = (s - 3) * 300 / r;                     // angle turned
            return (x0 + r * (float)Math.Sin(a), z0 + r * (float)(1 - Math.Cos(a)), MathF.PI / 2 - (float)a);
        }
        float x1 = x0 + r, z1 = z0 + r;
        double t1 = 3 + arc;
        if (s < t1 + 1) return (x1, z1, 0);
        double u = s - (t1 + 1);
        if (u < 1.5) return (x1, z1 + 600 * (float)u, 0);
        double w = u - 1.5;
        return (x1, z1 + 900 - 600 * (float)w, MathF.PI);
    }

    sealed class Net
    {
        public double BaseMs, JitterMs, LossP, BurstP, BurstMs, ReorderP;
        public double StallEveryS, StallMs;       // wifi: everything held for StallMs once every StallEveryS
    }

    sealed record Run(float MaxStep, int Over40, float MeanErr, float MaxErr, int Rows, int Dropped, int Frames, float MaxStepAfterHandover, int Eases);

    /// <summary>
    /// One session: the authority (clock offset offA, then from handoverS on authority B with its own
    /// offset and lagging lagMs behind A) -> network -> us. byArrival = the old way (rows timed by
    /// when they came).
    /// </summary>
    static Run Simulate(int seed, Net net, double fps, bool byArrival = false, double handoverS = -1, double lagMs = 0, double seconds = 9)
    {
        var rng = new Random(seed);
        double offA = 7_000_000.123 + seed * 1000, offB = -3_456_789.5;       // their clocks minus ours
        var tr = new SamuraiTrack();
        var skews = new Dictionary<int, SamuraiTrack.Skew>();
        var inflight = new List<(double Arrive, int From, double SentTheirs, float X, float Z, float Fx, float Fz)>();
        // the authority's frames (60 fps with jitter) and its ten-a-second report
        double tA = 0, nextReport = 0, stallUntil = -1, nextStall = net.StallEveryS > 0 ? net.StallEveryS * 1000 : double.MaxValue;
        while (tA < seconds * 1000)
        {
            tA += 1000.0 / 60 + (rng.NextDouble() - 0.5) * 4;
            if (tA < nextReport) continue;
            nextReport = tA + 90;
            bool b = handoverS >= 0 && tA >= handoverS * 1000;
            // the position the game holds was set in its last update: up to a frame old
            double stale = rng.NextDouble() * 16.7;
            double at = tA - stale - (b ? lagMs : 0);
            var (x, z, h) = Truth(at / 1000);
            double sentTheirs = tA + (b ? offB : offA);
            if (rng.NextDouble() < net.LossP) continue;
            double lat = net.BaseMs + rng.NextDouble() * net.JitterMs;
            if (rng.NextDouble() < net.BurstP) lat += net.BurstMs * rng.NextDouble();
            double arrive = tA + lat;
            if (tA >= nextStall) { stallUntil = tA + net.StallMs; nextStall += net.StallEveryS * 1000; }
            if (arrive < stallUntil) arrive = stallUntil + rng.NextDouble() * 3;
            if (rng.NextDouble() < net.ReorderP) arrive += 40;
            inflight.Add((arrive, b ? 2 : 1, sentTheirs, x, z, MathF.Sin(h), MathF.Cos(h)));
        }
        inflight.Sort((p, q) => p.Arrive.CompareTo(q.Arrive));

        int k = 0, dropped = 0, frames = 0, over = 0;
        float maxStep = 0, maxErr = 0, maxAfter = 0;
        double sumErr = 0; int nErr = 0;
        bool has = false; float px = 0, pz = 0;
        var sm = new SamuraiTrack.Smoother();
        int eases = 0;
        double now = 0;
        while (now < seconds * 1000)
        {
            now += 1000.0 / fps + (rng.NextDouble() - 0.5) * 3;
            for (; k < inflight.Count && inflight[k].Arrive <= now; k++)
            {
                var m = inflight[k];
                double t = m.Arrive;
                if (!byArrival)
                {
                    if (!skews.TryGetValue(m.From, out var sk)) skews[m.From] = sk = new SamuraiTrack.Skew();
                    t = sk.Map(m.SentTheirs, m.Arrive);
                }
                if (!tr.Heard(m.From, (long)m.Arrive, t, m.X, 0, m.Z, m.Fx, m.Fz)) dropped++;
            }
            if (tr.S.Count == 0 || (long)now - tr.RecvAt >= SamuraiTrack.FreshMs) continue;
            double rt = now - Delay;
            if (!tr.SampleAt(rt, out float x, out _, out float z, out _)) continue;
            float y0 = 0;
            if (!byArrival && sm.Step(tr.Epoch, now, has, px, 0, pz, ref x, ref y0, ref z) != 0) eases++;
            frames++;
            if (has)
            {
                float st = MathF.Sqrt((x - px) * (x - px) + (z - pz) * (z - pz));
                if (st > maxStep) maxStep = st;
                if (st > 40) over++;
                if (handoverS >= 0 && now >= handoverS * 1000 && now < handoverS * 1000 + 1500 && st > maxAfter) maxAfter = st;
            }
            has = true; px = x; pz = z;
            // error against where it truly was rt minus the quickest the network ever was
            // (skipped around a handover, where trailing the new authority is the point)
            if (handoverS < 0 || now < handoverS * 1000 || now > handoverS * 1000 + 1500)
            {
                var tru = Truth((rt - net.BaseMs - (handoverS >= 0 && now > handoverS * 1000 ? lagMs : 0)) / 1000);
                float e = MathF.Sqrt((x - tru.X) * (x - tru.X) + (z - tru.Z) * (z - tru.Z));
                if (now > 1000) { sumErr += e; nErr++; if (e > maxErr) maxErr = e; }
            }
        }
        return new Run(maxStep, over, nErr > 0 ? (float)(sumErr / nErr) : 0, maxErr, inflight.Count, dropped, frames, maxAfter, eases);
    }

    static string Fmt(Run r) =>
        $"biggest step {r.MaxStep:0.0}, steps over 40 = {r.Over40}, error mean {r.MeanErr:0.0} max {r.MaxErr:0.0} ({r.Rows} rows, {r.Dropped} dropped, {r.Frames} frames, {r.Eases} eased)";

    public static void All()
    {
        Console.WriteLine("samurai track (the followed-samurai placing, held to a bad network):");
        Basics();
        Network();
        Handover();
        Walk();
        Turn();
        Wire();
    }

    static void Basics()
    {
        var t = new SamuraiTrack();
        Is(!t.SampleAt(0, out _, out _, out _, out _), "no rows: nothing to place");
        t.Heard(1, 0, 1000, 0, 0, 0, 0, 1);
        t.Heard(1, 100, 1100, 30, 0, 0, 0, 1);
        Is(t.Epoch == 1, $"the first row starts track 1 (epoch {t.Epoch})");
        Is(!t.Heard(1, 110, 1050, 999, 0, 0, 0, 1), "an older row (out of order) is dropped");
        Is(t.S.Count == 2 && t.S[^1].X == 30, "and changes nothing");
        Is(t.Heard(1, 115, 1100.2, 31, 0, 0, 0, 1) && t.S.Count == 2 && t.S[^1].X == 31, "the same moment again replaces the row");
        t.SampleAt(1050, out float x, out _, out _, out _);
        Is(MathF.Abs(x - 31f * 50f / 100.2f) < 0.01f, $"half way between two rows is half way (x {x}, want {31f * 50f / 100.2f:0.###})");
        t.SampleAt(500, out x, out _, out _, out _);
        Is(x == 0, "before the first row: the first row");

        // carried on past the newest, at its pace, for 120 ms at most
        var c = new SamuraiTrack();
        for (int i = 0; i <= 5; i++) c.Heard(1, i * 100, i * 100, i * 30, 0, 0, 0, 1);    // 300 a second
        c.SampleAt(500 + 60, out x, out _, out _, out _);
        Is(MathF.Abs(x - 168) < 0.5f, $"60 ms past the newest: carried on at 300/s (x {x}, want 168)");
        c.SampleAt(500 + 1000, out x, out _, out _, out _);
        Is(MathF.Abs(x - 186) < 0.5f, $"a second past the newest: held after 120 ms (x {x}, want 186)");

        // a jump in the authority's own data is not carried on
        var j = new SamuraiTrack();
        j.Heard(1, 0, 0, 0, 0, 0, 0, 1);
        j.Heard(1, 100, 100, 1000, 0, 0, 0, 1);
        Is(!j.Velocity(out _, out _), "a 10000/s pace is no pace");
        j.SampleAt(200, out x, out _, out _, out _);
        Is(x == 1000, $"so past it, it is held where it landed (x {x})");

        // heading through +-180 turns the short way
        var hd = new SamuraiTrack();
        float a1 = 170 * MathF.PI / 180, a2 = -170 * MathF.PI / 180;
        hd.Heard(1, 0, 0, 0, 0, 0, MathF.Sin(a1), MathF.Cos(a1));
        hd.Heard(1, 100, 100, 1, 0, 0, MathF.Sin(a2), MathF.Cos(a2));
        hd.SampleAt(50, out _, out _, out _, out float h);
        float deg = h * 180 / MathF.PI; while (deg < 0) deg += 360;
        Is(MathF.Abs(deg - 180) < 0.5f, $"170 -> -170 passes 180, not 0 (got {deg:0.0})");

        // a new authority / a silent one starts over
        int e = c.Epoch;
        c.Heard(2, 600, 600, 0, 0, 0, 0, 1);
        Is(c.Epoch == e + 1 && c.S.Count == 1, "another authority: a new track");
        c.Heard(2, 600 + SamuraiTrack.FreshMs, 1600, 0, 0, 0, 0, 1);
        Is(c.Epoch == e + 2, "silent for FreshMs: a new track");

        // the clock map: offset learned, a late datagram keeps its true time
        var sk = new SamuraiTrack.Skew();
        double off = 5_000_000;
        sk.Map(off + 0, 30);
        sk.Map(off + 100, 135);
        double late = sk.Map(off + 200, 290);         // 90 ms on the way
        Is(MathF.Abs((float)(late - 230)) < 0.01f, $"a datagram 60 ms late is timed when it was sampled (+ the quickest trip): {late:0.0}, want 230");

        // the ease: slides, never more than MaxSpeed, gone in about half a second
        var es = new SamuraiTrack.Ease();
        Is(es.Start(240, 0, 0, 0), "a 240-unit gap is eased");
        float px = 0, py = 0, pz = 0, first = 0, worst = 0, last = 240;
        es.Apply(ref px, ref py, ref pz, 0);
        Is(px == 240, "the first frame is drawn where it was");
        for (int f = 1; f <= 60; f++)
        {
            float qx = 0, qy = 0, qz = 0;
            es.Apply(ref qx, ref qy, ref qz, f * 1000.0 / 60);
            float st = last - qx;
            if (f == 1) first = st;
            worst = MathF.Max(worst, st);
            last = qx;
            if (f == 36) Is(qx < 5, $"600 ms on, it is all but there (gap {qx:0.0})");
        }
        Is(worst <= 20.01f && first > 0, $"no frame of the ease steps more than 20 (worst {worst:0.0})");
        Is(!es.Active, "and then it is over");
        Is(!new SamuraiTrack.Ease().Start(500, 0, 0, 0), "a 500-unit gap is not eased (the copies disagree: placed at once)");
    }

    static void Network()
    {
        var clean = new Net { BaseMs = 30, JitterMs = 10 };
        var jitter = new Net { BaseMs = 20, JitterMs = 60, LossP = 0.03, BurstP = 0.05, BurstMs = 120, ReorderP = 0.05 };
        var wifi = new Net { BaseMs = 25, JitterMs = 30, LossP = 0.02, StallEveryS = 1.3, StallMs = 200 };
        var bad = new Net { BaseMs = 80, JitterMs = 100, LossP = 0.08, BurstP = 0.1, BurstMs = 150, ReorderP = 0.1, StallEveryS = 2.1, StallMs = 300 };

        // ⚠ THE MAX ERROR IS THE TEST PATH'S OWN DOING: an instant reversal at 600/s (no samurai turns
        // like that) cut short by the interpolation, or overshot by the 120 ms carry-on when a stall
        // hides it. What the player sees is the drawn step; the mean says it stays on the path.
        foreach (var (name, net, maxErrOk) in new[] { ("clean", clean, 40f), ("jittery", jitter, 80f), ("wifi stalls", wifi, 160f), ("bad", bad, 160f) })
        {
            Run worst = Simulate(1, net, 60);
            for (int seed = 2; seed <= 12; seed++)
            {
                var r = Simulate(seed, net, 60);
                worst = worst with
                {
                    MaxStep = Math.Max(r.MaxStep, worst.MaxStep), Over40 = r.Over40 + worst.Over40,
                    MeanErr = Math.Max(r.MeanErr, worst.MeanErr), MaxErr = Math.Max(r.MaxErr, worst.MaxErr),
                    Rows = r.Rows + worst.Rows, Dropped = r.Dropped + worst.Dropped, Frames = r.Frames + worst.Frames, Eases = r.Eases + worst.Eases,
                };
            }
            Console.WriteLine($"    {name,-12} 60 fps, 12 runs (worst of each): {Fmt(worst)}");
            Is(worst.Over40 == 0, $"{name}: no drawn step over 40 units");
            Is(worst.MeanErr < 12, $"{name}: on its authority's path (mean error {worst.MeanErr:0.0} < 12)");
            Is(worst.MaxErr < maxErrOk, $"{name}: never far off it (max error {worst.MaxErr:0.0} < {maxErrOk})");
        }
        var slow = Simulate(3, jitter, 30);
        Console.WriteLine($"    jittery      30 fps: {Fmt(slow)}");
        Is(slow.Over40 == 0, "30 fps: no drawn step over 40 units");

        // the old way -- rows timed by when they arrived -- on the same jittery network, for the record
        var old = Simulate(1, jitter, 60, byArrival: true);
        var nw = Simulate(1, jitter, 60);
        Console.WriteLine($"    by ARRIVAL (old) jittery: {Fmt(old)}");
        Is(old.MaxStep > nw.MaxStep, $"timed by the authority's clock is smoother than by arrival ({nw.MaxStep:0.0} vs {old.MaxStep:0.0})");
    }

    static void Handover()
    {
        // authority A hands over to B, whose copy trails it by 150 ms + the network (+ its own clock)
        var net = new Net { BaseMs = 30, JitterMs = 20, LossP = 0.02 };
        float worst = 0; int over = 0;
        foreach (double at in new[] { 1.5, 4.5, 5.6, 6.6 })       // walking, standing, running, turning back
        for (int seed = 1; seed <= 6; seed++)
        {
            var r = Simulate(seed, net, 60, handoverS: at, lagMs: 200);
            worst = MathF.Max(worst, r.MaxStepAfterHandover);
            over += r.Over40;
        }
        Console.WriteLine($"    handover to a copy 200 ms behind: biggest step after it {worst:0.0}, steps over 40 = {over}");
        Is(over == 0, "a handover is not a jump (no drawn step over 40)");
    }

    static void Walk()
    {
        // the walk speed and the walk cycle as the authority had them, at the moment shown
        var t = new SamuraiTrack();
        t.Heard(1, 0, 1000, 0, 0, 0, 0, 1, 100.4f, 0.90f);
        t.Heard(1, 100, 1100, 10, 0, 0, 0, 1, 100.4f, 0.10f);     // wrapped past 1
        t.Heard(1, 200, 1200, 20, 0, 0, 0, 1, 315.7f, 0.30f);
        t.MotionAt(1050, out float spd, out float ph);
        Is(MathF.Abs(spd - 100.4f) < 0.01f, $"the speed of the row at or before the moment (got {spd})");
        Is(MathF.Abs(ph - 0.0f) < 0.011f || MathF.Abs(ph - 1.0f) < 0.011f, $"0.90 -> 0.10 half way is 0.00, the short way round (got {ph:0.000})");
        t.MotionAt(1150, out spd, out ph);
        Is(MathF.Abs(spd - 100.4f) < 0.01f && MathF.Abs(ph - 0.20f) < 0.011f, $"then 0.20 at walk speed (got {ph:0.000}, {spd})");
        t.MotionAt(1250, out spd, out ph);
        Is(MathF.Abs(spd - 315.7f) < 0.01f && MathF.Abs(ph - 0.40f) < 0.011f, $"past the newest: carried on at the last rate (got {ph:0.000}, want 0.40)");
        t.MotionAt(5000, out _, out ph);
        Is(MathF.Abs(ph - 0.54f) < 0.011f, $"but for 120 ms at most (got {ph:0.000}, want 0.54)");
        var st = new SamuraiTrack();
        st.Heard(1, 0, 0, 0, 0, 0, 0, 1, 100, -1);
        st.Heard(1, 100, 100, 0, 0, 0, 0, 1, 100, 0.5f);
        st.MotionAt(50, out _, out ph);
        Is(ph < 0, "not walking in the row before: no walk cycle to match");
        var bad = new SamuraiTrack();
        bad.Heard(1, 0, 0, 0, 0, 0, 0, 1, float.NaN, 7f);
        bad.MotionAt(0, out spd, out ph);
        Is(spd < 0 && ph < 0, "a speed that is not a number and a phase outside 0..1 are not passed on");
        Is(SamuraiTrack.WrapHalf(0.95f) < -0.04f && SamuraiTrack.WrapHalf(0.95f) > -0.06f && SamuraiTrack.Wrap01(-0.25f) == 0.75f, "cycle wrapping");
        var keep = new SamuraiTrack();
        keep.Heard(1, 0, 0, 0, 0, 0, 0.6f, 0.8f);
        keep.Heard(1, 100, 100, 0, 0, 0, 0, 0);
        Is(keep.S[^1].Fx == 0.6f && keep.S[^1].Fz == 0.8f, "a row with no facing keeps the last one");
    }

    static void Turn()
    {
        // the engine's own vector-by-node rotation, against its GetActorRootTM: a lone node's world turn is its 3x3 row for row
        float* m = stackalloc float[9] { 0.6f, 0, 0.8f, 0, 1, 0, 0.8f, 0, -0.6f };
        float* v = stackalloc float[3] { 0, 0, 1 };
        SamuraiTrack.RotateByNode(m, v);
        Is(v[0] == 0.6f && v[1] == 0 && v[2] == 0.8f, "z through a node is its row 0");
        v[0] = 1; v[1] = 0; v[2] = 0;
        SamuraiTrack.RotateByNode(m, v);
        Is(v[0] == 0.8f && v[2] == -0.6f, "x through a node is its row 2");
        Is(SamuraiTrack.SideSign(m) > 0.99f, $"row 2 = up x row 0 reads as side +1 (got {SamuraiTrack.SideSign(m):0.00})");
        float* k = stackalloc float[9] { 0, 0, 1, 0, 1, 0, 1, 0, 0 };
        Is(SamuraiTrack.SideSign(k) > 0.99f, "0 0 1|0 1 0|1 0 0 (the engine's turn for facing +z, 0x433fc0) reads as side +1");
        float* mi = stackalloc float[9] { 0, 0, 1, 0, 1, 0, -1, 0, 0 };
        Is(SamuraiTrack.SideSign(mi) < -0.99f, "its mirror reads as side -1");
        float* y = stackalloc float[9];
        bool all = true;
        for (int i = 0; i < 36; i++)
        {
            float h = i * 10f * MathF.PI / 180f;
            foreach (float side in new[] { 1f, -1f })
            {
                SamuraiTrack.YawMatrix(MathF.Sin(h), MathF.Cos(h), side, y);
                float back = MathF.Atan2(y[0], y[2]);
                float dh = MathF.Abs(SamuraiTrack.WrapHalf((back - h) / (2f * MathF.PI)));
                float r0 = y[0] * y[0] + y[2] * y[2], r2 = y[6] * y[6] + y[8] * y[8], dot = y[0] * y[6] + y[2] * y[8];
                if (dh > 1e-4f || MathF.Abs(r0 - 1) > 1e-4f || MathF.Abs(r2 - 1) > 1e-4f || MathF.Abs(dot) > 1e-4f || y[4] != 1
                    || MathF.Sign(SamuraiTrack.SideSign(y)) != side) all = false;
            }
        }
        Is(all, "a heading built into a turn reads back as the same heading, upright, orthonormal, on the side asked for (72 cases)");
    }

    static void Wire()
    {
        // what the server writes (ServerCore "spos" relay; System.Text.Json, rows rounded to 2 places)
        const string sfol = """
            {"t":"sfol","lvl":11,"pid":2,"s":[7397,-1125.5,1073,2193.25,0.71,-0,0,123456,0.5,1,7398,-1,2,3,1E-05,1,1,9,0,1],"ms":523456789.1}
            """;
        Is(Json.Num(sfol, "ms") is double ms && Math.Abs(ms - 523456789.1) < 0.01, "sfol: the authority's ms reads back");
        Is(Json.Int(sfol, "pid") == 2 && Json.Int(sfol, "lvl") == 11, "sfol: pid and level (\"s\" did not match \"ms\")");
        var s = Json.Doubles(sfol, "s");
        Is(s != null && s.Length == 20 && s[0] == 7397 && s[3] == 2193.25 && s[10] == 7398 && Math.Abs(s[14] - 1e-5) < 1e-9 && s[5] == 0,
           $"sfol: 2 rows of 10, -0 and 1E-05 read (got {s?.Length} numbers)");
        const string noMs = """{"t":"sfol","lvl":11,"pid":2,"s":[1,2,3,4,0,1,0,0,0,1]}""";
        Is(Json.Num(noMs, "ms") is null, "an old server's sfol has no ms: rows timed by arrival");

        const string eord = """
            {"t":"eord","lvl":11,"o":[7397,41,2,-1125.5,1073,2193.25,0,1,3,-1100,1070,2180,3,7398,42,0,10,20,30,0,1,0,0,0,0,1],"v":3,"pl":[1,3]}
            """;
        var o = Json.Doubles(eord, "o");
        Is(Json.Int(eord, "v", 1) == 3 && o != null && o.Length == 26, "eord v3: 2 rows of 13");
        Is(o != null && o[12] == 3 && o[25] == 1, "eord v3: the authority is the 13th field");
    }
}
