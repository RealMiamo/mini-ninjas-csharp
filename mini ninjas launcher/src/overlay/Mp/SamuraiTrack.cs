namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// A followed samurai's last rows from its authority copy, and where that puts it at a given moment
/// -- the pure part of the placing (no game in it), so hooktest can hold it to a jittery network.
/// </summary>
/// <remarks>
/// ⚠ ROWS ARE TIMED BY WHEN THE AUTHORITY SAMPLED THEM (its "ms", mapped onto our clock by
/// <see cref="Skew"/>), not by when their datagram arrived. Timed by arrival, two rows that came in
/// together were 0-15 ms apart for 100 ms of walking: the samurai shot ahead, then waited -- and the
/// old "carry on along its last velocity" made of that a leap of up to 1500 units a second.
/// </remarks>
internal sealed unsafe class SamuraiTrack
{
    /// <summary>
    /// One row: where (X..Z), facing (Fx, Fz = row 0 of its root rotation, see RootRot), its walk
    /// speed (Spd = m_PreferredSpeed x multiplier, the speed its path follower is asked to walk at;
    /// -1 = not sent) and walk-cycle position (Ph = m_LCMovePhase 0..1 while walking; -1 = not walking).
    /// </summary>
    public struct Smp { public double T; public float X, Y, Z, Fx, Fz, Spd, Ph; }

    public int From, Ms;
    public uint Key;
    public long RecvAt;
    /// <summary>Counts the times the track started over (a new authority, or one silent for FreshMs): the placing eases onto each new one.</summary>
    public int Epoch;
    public readonly List<Smp> S = new(14);
    public const int Keep = 12;
    /// <summary>Rows older than this (ms, by arrival) are not followed; an authority silent this long starts a new track.</summary>
    public const long FreshMs = 1000;
    /// <summary>Past the newest row it is carried on at its pace for at most this long, then held.</summary>
    public const double AheadMaxMs = 120;
    /// <summary>A pace above this is a jump in the authority's own data, not a walk: not carried on.</summary>
    public const float MaxPace = 1500f;

    /// <summary>
    /// A row heard from authority <paramref name="from"/> (t = its sample time on our clock, nowTick =
    /// when it arrived). A different authority, or one silent for FreshMs, starts the track over.
    /// </summary>
    public bool Heard(int from, long nowTick, double t, float x, float y, float z, float fx, float fz, float spd = -1, float ph = -1)
    {
        if (From != from || nowTick - RecvAt >= FreshMs) { S.Clear(); From = from; Epoch++; }
        // no facing in the row (the authority could not read it): the last one stands
        if (fx * fx + fz * fz < 1e-6f || !float.IsFinite(fx) || !float.IsFinite(fz))
        {
            if (S.Count > 0) { fx = S[^1].Fx; fz = S[^1].Fz; } else { fx = 0; fz = 1; }
        }
        if (!Add(t, x, y, z, fx, fz, spd, ph)) return false;
        RecvAt = nowTick;
        return true;
    }

    /// <summary>A row sampled at t (our clock). False = older than the newest one (out of order): dropped.</summary>
    public bool Add(double t, float x, float y, float z, float fx, float fz, float spd = -1, float ph = -1)
    {
        if (!float.IsFinite(spd)) spd = -1;
        if (!float.IsFinite(ph) || ph < 0 || ph > 1) ph = -1;
        var smp = new Smp { T = t, X = x, Y = y, Z = z, Fx = fx, Fz = fz, Spd = spd, Ph = ph };
        if (S.Count > 0 && t <= S[^1].T + 0.5)
        {
            if (t < S[^1].T - 0.5) return false;
            S[^1] = smp;                                         // the same moment again
            return true;
        }
        S.Add(smp);
        while (S.Count > Keep) S.RemoveAt(0);
        return true;
    }

    /// <summary>Where the rows have it at time t: between the two around t, or carried on past the newest (AheadMaxMs at most).</summary>
    public bool SampleAt(double t, out float x, out float y, out float z, out float h)
    {
        int n = S.Count;
        x = y = z = h = 0;
        if (n == 0) return false;
        var last = S[n - 1];
        if (t >= last.T)
        {
            x = last.X; y = last.Y; z = last.Z; h = MathF.Atan2(last.Fx, last.Fz);
            if (Velocity(out float vx, out float vz))
            {
                float ahead = (float)Math.Min(t - last.T, AheadMaxMs) / 1000f;
                x += vx * ahead; z += vz * ahead;
            }
            return true;
        }
        for (int i = n - 1; i > 0; i--)
        {
            var p = S[i - 1];
            if (t < p.T) continue;
            var q = S[i];
            float u = q.T - p.T < 0.5 ? 1f : (float)((t - p.T) / (q.T - p.T));
            x = p.X + (q.X - p.X) * u; y = p.Y + (q.Y - p.Y) * u; z = p.Z + (q.Z - p.Z) * u;
            float ha = MathF.Atan2(p.Fx, p.Fz), dh = MathF.Atan2(q.Fx, q.Fz) - ha;
            while (dh > MathF.PI) dh -= 2f * MathF.PI;
            while (dh < -MathF.PI) dh += 2f * MathF.PI;
            h = ha + dh * u;
            return true;
        }
        x = S[0].X; y = S[0].Y; z = S[0].Z; h = MathF.Atan2(S[0].Fx, S[0].Fz);
        return true;
    }

    /// <summary>
    /// Its walk at time t: the speed of the row at or before t, and the walk-cycle position between
    /// the rows around t (wrapping at 1; carried on past the newest at the last two rows' rate, for
    /// AheadMaxMs at most). ph = -1 where it is not walking.
    /// </summary>
    public bool MotionAt(double t, out float spd, out float ph)
    {
        spd = -1; ph = -1;
        int n = S.Count;
        if (n == 0) return false;
        int i = n - 1;
        while (i > 0 && S[i].T > t) i--;
        var p = S[i];
        spd = p.Spd;
        if (p.Ph < 0) return true;
        if (i < n - 1)
        {
            var q = S[i + 1];
            if (q.Ph < 0 || t < p.T) { ph = p.Ph; return true; }
            double span = q.T - p.T;
            float u = span < 0.5 ? 1f : (float)((t - p.T) / span);
            ph = Wrap01(p.Ph + WrapHalf(q.Ph - p.Ph) * u);
            return true;
        }
        // past the newest: at the rate of the last two rows
        ph = p.Ph;
        if (i > 0 && S[i - 1].Ph >= 0 && t > p.T)
        {
            var o = S[i - 1];
            double span = p.T - o.T;
            if (span > 20)
            {
                double rate = WrapHalf(p.Ph - o.Ph) / span;
                ph = Wrap01((float)(p.Ph + rate * Math.Min(t - p.T, AheadMaxMs)));
            }
        }
        return true;
    }

    /// <summary>A cycle difference brought into (-0.5, 0.5].</summary>
    public static float WrapHalf(float d)
    {
        d -= MathF.Floor(d);
        return d > 0.5f ? d - 1f : d;
    }

    /// <summary>A cycle position brought into [0, 1).</summary>
    public static float Wrap01(float v)
    {
        v -= MathF.Floor(v);
        return v >= 1f ? 0f : v;
    }

    // ── the samurai's turn, in the engine's own form ────────────────────────────────────────

    /// <summary>
    /// The engine's vector-by-node rotation (0x425250, ecx = v, edx = the node's 3x3): its rows are
    /// applied in REVERSE -- out = v0*row2 + v1*row1 + v2*row0. GetActorRootTM (0x430520) builds a
    /// root's world rotation by sending z, y, x through the node and every parent (0x42f0e0): so a
    /// lone node's world rotation is its own 3x3, row for row.
    /// </summary>
    public static void RotateByNode(float* m, float* v)
    {
        float v0 = v[0], v1 = v[1], v2 = v[2];
        v[0] = v2 * m[0] + v1 * m[3] + v0 * m[6];
        v[1] = v2 * m[1] + v1 * m[4] + v0 * m[7];
        v[2] = v2 * m[2] + v1 * m[5] + v0 * m[8];
    }

    /// <summary>
    /// Which way row 2 lies against row 0 in a turn matrix: +1 when row 2 = up x row 0 = (r0.z, 0, -r0.x),
    /// -1 when the opposite, ~0 when the matrix is not an upright turn at all.
    /// </summary>
    public static float SideSign(float* m)
    {
        float l0 = MathF.Sqrt(m[0] * m[0] + m[2] * m[2]), l2 = MathF.Sqrt(m[6] * m[6] + m[8] * m[8]);
        if (!(l0 > 1e-3f) || !(l2 > 1e-3f)) return 0f;
        return (m[6] * m[2] - m[8] * m[0]) / (l0 * l2);
    }

    /// <summary>An upright turn facing (fx, 0, fz) as row 0, up as row 1, and row 2 on side s (SideSign of the samurai's own).</summary>
    public static void YawMatrix(float fx, float fz, float s, float* m)
    {
        float l = MathF.Sqrt(fx * fx + fz * fz);
        if (!(l > 1e-6f)) { fx = 0; fz = 1; l = 1; }
        fx /= l; fz /= l;
        m[0] = fx; m[1] = 0f; m[2] = fz;
        m[3] = 0f; m[4] = 1f; m[5] = 0f;
        m[6] = s * fz; m[7] = 0f; m[8] = -s * fx;
    }

    /// <summary>Its pace over the newest rows at least 60 ms apart (units a second); none above MaxPace.</summary>
    public bool Velocity(out float vx, out float vz)
    {
        vx = vz = 0;
        int n = S.Count;
        if (n < 2) return false;
        var b = S[n - 1];
        for (int i = n - 2; i >= 0; i--)
        {
            double dt = b.T - S[i].T;
            if (dt < 60) continue;
            vx = (float)((b.X - S[i].X) / dt * 1000.0); vz = (float)((b.Z - S[i].Z) / dt * 1000.0);
            float sp = MathF.Sqrt(vx * vx + vz * vz);
            if (!float.IsFinite(sp) || sp > MaxPace) { vx = vz = 0; return false; }
            return true;
        }
        return false;
    }

    /// <summary>
    /// A correction that fades out: where a samurai was DRAWN minus where a new track starts it.
    /// </summary>
    /// <remarks>
    /// ⚠ A NEW AUTHORITY'S ROWS TRAIL THE OLD ONE'S: its copy was showing the samurai PLACE_DELAY
    /// (150 ms) + the network behind, and its own walk carries on from there. Placed straight onto
    /// them, a running samurai jumped back 50-250 units at every handover (and once more where
    /// following began). Eased, it slides there: at most MaxSpeed (and TauMs to fall to a third),
    /// so no frame steps more than ~20 units (at 60 fps) on top of its walk. Further apart than Snap the two
    /// copies simply disagree: that is placed at once (and counted).
    /// </remarks>
    public struct Ease
    {
        public float X, Y, Z;
        double _at;
        public const double TauMs = 150;
        public const float MaxSpeed = 1200f, Snap = 400f;

        public readonly bool Active => X != 0 || Y != 0 || Z != 0;

        /// <summary>Begin with the gap (drawn - new target). False = too far to slide: no ease, placed at once.</summary>
        public bool Start(float dx, float dy, float dz, double nowMs)
        {
            _at = nowMs;
            float d = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (!float.IsFinite(d) || d > Snap) { X = Y = Z = 0; return false; }
            X = dx; Y = dy; Z = dz;
            return true;
        }

        /// <summary>The gap faded to now, added to the target.</summary>
        public void Apply(ref float x, ref float y, ref float z, double nowMs)
        {
            double dt = nowMs - _at;
            _at = nowMs;
            if (!Active) return;
            if (dt > 0)
            {
                float len = MathF.Sqrt(X * X + Y * Y + Z * Z);
                float to = len * (float)Math.Exp(-dt / TauMs);
                to = MathF.Max(to, len - MaxSpeed * (float)(dt / 1000.0));
                if (to < 0.5f) { X = Y = Z = 0; return; }
                float k = to / len;
                X *= k; Y *= k; Z *= k;
            }
            x += X; y += Y; z += Z;
        }
    }

    /// <summary>
    /// What is DRAWN for one followed samurai each frame, from its track's target: the target itself,
    /// except across a jump -- a new track (Epoch), or the target leaping further in one frame than a
    /// samurai runs (the carry-on past the newest row overshooting a turn during a network stall, then
    /// the late rows pulling it back) -- which is eased (Ease) from where it was drawn.
    /// </summary>
    public sealed class Smoother
    {
        public SamuraiTrack.Ease E;
        int _epoch = -1;
        bool _hasRaw, _hasDrawn;
        float _rx, _ry, _rz, _dx, _dy, _dz;
        double _rt;
        /// <summary>A target step above JumpMin + JumpPace x the frame time is a jump, not a run.</summary>
        public const float JumpMin = 15f, JumpPace = 1000f;

        /// <summary>Begin again at the next frame (it is eased in from where it is drawn then).</summary>
        public void Restart() => _epoch = -1;

        /// <summary>
        /// x,y,z: the track's target in, what to draw out. drawn: where it is drawn now, if known
        /// (else where this put it last). Returns 0, or 1 = an ease began, 2 = too far to ease (placed at once).
        /// </summary>
        public int Step(int epoch, double nowMs, bool hasDrawn, float cx, float cy, float cz, ref float x, ref float y, ref float z)
        {
            int r = 0;
            if (!hasDrawn && _hasDrawn) { cx = _dx; cy = _dy; cz = _dz; hasDrawn = true; }
            if (epoch != _epoch)
            {
                _epoch = epoch;
                if (hasDrawn) r = E.Start(cx - x, cy - y, cz - z, nowMs) ? 1 : 2;
            }
            else if (_hasRaw && _hasDrawn)
            {
                float jx = x - _rx, jy = y - _ry, jz = z - _rz;
                float allow = JumpMin + JumpPace * (float)Math.Max(0, (nowMs - _rt) / 1000.0);
                if (jx * jx + jy * jy + jz * jz > allow * allow)
                    r = E.Start(_dx - x, _dy - y, _dz - z, nowMs) ? 1 : 2;
            }
            _hasRaw = true; _rx = x; _ry = y; _rz = z; _rt = nowMs;
            E.Apply(ref x, ref y, ref z, nowMs);
            _hasDrawn = true; _dx = x; _dy = y; _dz = z;
            return r;
        }
    }

    /// <summary>
    /// The authority's clock onto ours: recv - sent, the smallest of the last 32 (the quickest a row
    /// ever came), added to its sample time. A late datagram then keeps its true place in time.
    /// </summary>
    public sealed class Skew
    {
        readonly double[] _d = new double[32];
        int _n, _i;
        public double Map(double sent, double recv)
        {
            _d[_i] = recv - sent; _i = (_i + 1) % _d.Length; if (_n < _d.Length) _n++;
            double m = double.MaxValue;
            for (int k = 0; k < _n; k++) if (_d[k] < m) m = _d[k];
            return sent + m;
        }
    }
}
