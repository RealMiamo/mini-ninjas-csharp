namespace MiniNinjas.Launcher;

/// <summary>One achievement: who it is, and how far this save has got with it.</summary>
public sealed record Achv(
    int Index, string Enum, string Title, string Tier, string Desc, string Glyph,
    bool Earned, int Have, int Need);

/// <summary>One of the profile's save slots.</summary>
public sealed record SaveSlot(int Index, string Name, bool Empty, DateTime? Played, int Earned);

/// <summary>
/// Reads the console achievement table out of the player profile.
/// </summary>
/// <remarks>
/// The PC build carries the console trophy set intact, it just has no UI for it: the exe holds all
/// 36 <c>EAchievement</c> name constants and <c>Achievements::ZAchievements</c> (360 bytes) keeps
/// both the earned flags and the per-achievement progress counters. 36 is the PS3 list exactly —
/// 21 bronze, 9 silver, 5 gold and the platinum.
/// <para>
/// ⚠ THE ENUM ORDER IS THE REVERSE OF THE EXE'S STRING ORDER. The name constants sit in one
/// contiguous run at 0x3aa234..0x3aa430, but the linker pooled them back-to-front, so reading them
/// in address order mismaps every flag. Reversed is not a guess: five of the progress counters
/// cross-check their own flag (15 trees shaken ↔ Tree Hugger earned, 12/12 ingredients ↔ Botanist
/// earned, 24/25 temples ↔ Sightseeing NOT earned, 21/25 Futo levels ↔ Stop! Futo Time! NOT earned,
/// 29 stealth kills ↔ Now You See Me NOT earned), and all five agree only this way round.
/// </para>
/// </remarks>
public static class Achievements
{
    // ── The table ─────────────────────────────────────────────────────────────────────────────
    // Index is the EAchievement value, i.e. the abAchievementStatus byte. Internal name first
    // because it is what the exe and the level files say; Title is what the console UI showed,
    // and the two differ in one place: eCHYMIST shipped as "Botanist".
    private static readonly (string En, string Title, string Tier, string Desc, string Glyph)[] Defs =
    [
        ("ePLATINUM",           "Platinum",                      "platinum", "Unlock every other achievement",                        "star"),
        ("eOFFYOUGO",           "Off You Go",                    "bronze",   "Complete basic training",                               "scroll"),
        ("eFOUNDFUTO",          "Found Futo",                    "bronze",   "Find Futo",                                             "ninja"),
        ("eFREEDSUZUME",        "Found Suzume",                  "bronze",   "Find and free Suzume",                                  "ninja"),
        ("eFREEDSHUN",          "Found Shun",                    "bronze",   "Find and free Shun",                                    "ninja"),
        ("eFREEDKUNOICHI",      "Found Kunoichi",                "bronze",   "Find and free Kunoichi",                                "ninja"),
        ("eFREEDTORA",          "Found Tora",                    "bronze",   "Find and free Tora",                                    "ninja"),
        ("eLOSTANDFOUND",       "Lost and Found",                "silver",   "Retrieve all five missing ninja",                       "ninja"),
        ("eOFFTHERICHTERSCALE", "Off the Richter Scale",         "bronze",   "Defeat the boss Lumbering Fool",                        "boss"),
        ("eSMELLYOULATER",      "Smell You Later",               "bronze",   "Defeat the boss Windy Pants",                           "boss"),
        ("eTRIPPEDANDFELL",     "Tripped and Fell",              "silver",   "Defeat the boss Timid Swimmer",                         "boss"),
        ("eCRASHLANDING",       "Crash Landing",                 "silver",   "Defeat the boss Screeching Owl",                        "boss"),
        ("eRESTOREBALANCE",     "Restore Balance",               "silver",   "Defeat the Evil Samurai Warlord",                       "boss"),
        ("eANIMALFRIEND",       "Animal Friend",                 "gold",     "Free all caged animals",                                "paw"),
        ("eTREEHUGGER",         "Tree Hugger",                   "bronze",   "Shake 15 trees",                                        "leaf"),
        ("eSAGEOFPHILOSOPHY",   "Sage of Philosophy",            "silver",   "Reach the level cap",                                   "scroll"),
        ("eAVALANCHE",          "Avalanche",                     "bronze",   "Defeat an enemy as a snowball",                         "paw"),
        ("eSMOOTHSAILING",      "Smooth Sailing",                "bronze",   "Raft the Great River Canyon without a mishap",          "wave"),
        ("eLITTLENINJA",        "Little Ninja",                  "gold",     "Complete the game on easy or medium",                   "star"),
        ("eHARDLITTLENINJA",    "Hard Little Ninja",             "gold",     "Complete the game on hard",                             "star"),
        ("eBOWBEFOREME",        "Bow Before Me",                 "bronze",   "Defeat 50 enemies with the bow",                        "bow"),
        ("eSTOPFUTOTIME",       "Stop! Futo Time!",              "silver",   "Use Futo in combat on every level",                     "hammer"),
        ("eEATMYDUST",          "Eat My Dust",                   "bronze",   "Travel far at full gallop",                             "paw"),
        ("ePIEDPIPER",          "Pied Piper",                    "bronze",   "Make 50 enemies dance",                                 "note"),
        ("ePOKER",              "Poker",                         "bronze",   "Defeat 30 spearmen with the spear",                     "spear"),
        ("eDONTBLAMEIT",        "Don't Blame it on the Sunshine","bronze",   "Bring sunshine to all the denizens of the graveyard",   "sun"),
        ("eNOCHEAPTRICKS",      "No Conjurer of Cheap Tricks",   "bronze",   "Spend 1500 Ki on Kuji magic",                           "spark"),
        ("eNOWYOUSEEME",        "Now You See Me…",               "silver",   "Defeat 100 enemies with a stealth attack",              "eye"),
        ("eBIGGUY",             "Big Guy",                       "bronze",   "Defeat a large one",                                    "sword"),
        ("eBOARDOM",            "Boardom",                       "bronze",   "Defeat 10 enemies as the boar",                         "paw"),
        ("eBEARWITHME",         "Bear With Me",                  "bronze",   "Defeat 10 enemies as the bear",                         "paw"),
        // yes, really — the title is a half-written Hitman joke corrected to "Ninja"
        ("eSILENTNINJA",        "Silent Assas… Ninja",      "gold",     "Complete a level without being seen",                   "eye"),
        ("eCHYMIST",            "Botanist",                      "silver",   "Collect one of every ingredient",                       "flask"),
        ("eCOMPLETIST",         "Completist",                    "gold",     "Collect all Jizo statues",                              "statue"),
        ("eTENGUFRIEND",        "Tengu Friend",                  "silver",   "Complete every Wandering Tengu quest",                  "mask"),
        ("eSIGHTSEEING",        "Sightseeing",                   "bronze",   "Visit all temples",                                     "temple"),
    ];

    public const int Count = 36;

    // ── ZAchievements field offsets (from the prototype PDB) ──────────────────────────────────
    // ⚠ THE PDB's ARRAY LENGTHS ARE IN BYTES, NOT ELEMENTS. anLevelDifficulty[100] is 25 ints
    // (one per level, 0-3), and asTreesShaken[120] is 15 structs of {int level, int treeId} — the
    // "a-n-" and "a-s-" prefixes say int and struct. Reading either as a byte array makes the real
    // block fail validation while a window of zeros elsewhere in the file passes.
    private const int SBowBeforeMe = 0;     // int
    private const int SLevelDiff = 4;       // int[25], each 0-3
    private const int SFutoLevels = 104;    // byte[25]
    private const int SDifficulty = 4;      // anLevelDifficulty, int[25], 0 = never played
    private const int STemples = 129;       // byte[25]
    private const int SPickups = 154;       // byte[12]
    private const int SEatMyDust = 168;     // float
    private const int SPiedPiper = 172;     // int
    private const int SPoker = 176;         // int
    private const int SKiSpent = 180;       // int
    private const int SStealth = 184;       // int
    private const int SBoar = 188;          // int
    private const int SBear = 192;          // int
    private const int STreesShaken = 196;   // {int level, int treeId}[15]
    private const int SUniqueTrees = 316;   // int
    private const int STenguQuests = 320;   // int
    private const int SStatus = 324;        // byte[36]
    private const int StructSize = 360;

    // ── The profile is a table of SAVE SLOTS, and achievements are PER SLOT ───────────────────
    // ⚠ THIS IS WHY SEARCHING THE FILE FOR "THE" ACHIEVEMENT BLOCK WAS WRONG. playerprofiles.bin
    // is N fixed-size slots, each with its own ZAchievements, and THE GAME WRITES ONLY THE SLOT
    // BEING PLAYED. Picking the block with the most progress therefore always returned the
    // furthest-along save, so a freshly earned achievement in any other slot never showed up —
    // watched live: a write touched 21 regions, every one inside slot 1, while slot 0 sat still.
    // The slot stride is in the file header, so the offsets are structural, not guessed.
    private const int HdrStride = 4;        // u32: bytes per slot
    private const int SlotEmpty = 0x08;     // u32: 1 = empty
    private const int SlotName = 0x11;      // 16 bytes, NUL-padded ("SLOT 1", "Empty")
    private const int SlotNameMax = 16;
    private const int SlotTime = 0x28;      // u32 unix seconds, last played
    private const int SlotAchv = 0xc1c;     // ZAchievements within the slot

    /// <summary>The slot table, or null when this file is not laid out as expected.</summary>
    private static List<int>? SlotBases(byte[] d)
    {
        if (d.Length < 0x40) return null;
        int stride = BitConverter.ToInt32(d, HdrStride);
        // a slot must at least hold its own achievement block, and divide the file exactly
        if (stride < SlotAchv + StructSize || stride > d.Length || d.Length % stride != 0) return null;
        var bases = new List<int>();
        for (int o = 0; o + stride <= d.Length; o += stride) bases.Add(o);
        return bases.Count > 0 ? bases : null;
    }

    private static string SlotNameOf(byte[] d, int b)
    {
        int n = 0;
        while (n < SlotNameMax && b + SlotName + n < d.Length && d[b + SlotName + n] != 0) n++;
        return System.Text.Encoding.Latin1.GetString(d, b + SlotName, n).Trim();
    }

    private static DateTime? SlotTimeOf(byte[] d, int b)
    {
        uint t = BitConverter.ToUInt32(d, b + SlotTime);
        if (t == 0) return null;
        try { return DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime; }
        catch { return null; }
    }

    /// <summary>The 36 achievements as records, with no save read and so no earned state.</summary>
    public static List<Achv> Table()
    {
        var o = new List<Achv>(Count);
        for (int i = 0; i < Defs.Length; i++)
        {
            var t = Defs[i];
            o.Add(new Achv(i, t.En, t.Title, t.Tier, t.Desc, t.Glyph, false, 0, 0));
        }
        return o;
    }

    /// <summary>
    /// The byte pattern to look for in the running game: the boolean arrays of the slot last
    /// played, which at level load the live struct is a copy of.
    /// </summary>
    /// <remarks>
    /// ⚠ ANCHORED ON THE BOOLEANS, NOT ON COUNTERS. The 62 bytes at +104 (futo levels, temples,
    /// pickups) are 0/1, distinctive, and stable for the session. Every counter in the struct
    /// moves the moment she hits something, so anchoring on one would lose the struct immediately.
    /// </remarks>
    public static byte[]? ScanAnchor()
    {
        var p = ProfilePath();
        if (p is null) return null;
        try
        {
            var d = File.ReadAllBytes(p);
            var bases = SlotBases(d);
            if (bases is null) return null;
            int best = -1; long bestT = -1;
            foreach (var b in bases)
            {
                if (BitConverter.ToInt32(d, b + SlotEmpty) != 0) continue;
                long t = BitConverter.ToUInt32(d, b + SlotTime);
                if (t > bestT) { bestT = t; best = b; }
            }
            if (best < 0) return null;
            var a = new byte[62];
            Array.Copy(d, best + SlotAchv + SFutoLevels, a, 0, a.Length);
            foreach (var x in a) if (x > 1) return null;
            return a;
        }
        catch { return null; }
    }

    /// <summary>Where the game keeps the profile. Null when there is no save yet.</summary>
    public static string? ProfilePath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var root in new[]
        {
            Path.Combine(home, "Saved Games", "Eidos", "Mini Ninjas"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Eidos", "Mini Ninjas"),
        })
        {
            var p = Path.Combine(root, "playerprofiles.bin");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>
    /// Find the ZAchievements block inside the profile.
    /// </summary>
    /// <remarks>
    /// The profile has no index we can follow, so the block is found by shape: six of its fields
    /// are arrays of plain booleans, the rest are small non-negative counters, and — the part that
    /// actually pins it down — twelve of those counters are the very numbers the game tests to
    /// grant an achievement, so each one must AGREE with its own flag. A block where
    /// <c>iUniqueTreesShaken</c> is 15 and Tree Hugger is unearned is not this struct.
    /// <para>
    /// ⚠ DO NOT TIE-BREAK ON THE SUM OF THE COUNTERS. A misaligned window turns single bytes into
    /// an int's high byte, so it reads values like 65536 and 256 and wins any "most progress"
    /// contest outright — which is how this first picked a garbage block and reported 0 earned out
    /// of 35. Agreement rejects those: 65536 boar kills with the flag clear is a contradiction.
    /// </para>
    /// <para>The offset is deliberately NOT hardcoded; a different number of saved profiles moves it.</para>
    /// </remarks>
    private static int Locate(byte[] d)
    {
        bool Bools(int at, int n)
        {
            for (int i = 0; i < n; i++) if (d[at + i] > 1) return false;
            return true;
        }
        int I(int at) => BitConverter.ToInt32(d, at);
        int Flags(int at, int n)
        {
            int k = 0;
            for (int i = 0; i < n; i++) if (d[at + i] != 0) k++;
            return k;
        }

        int best = -1, bestAgree = -1, bestLive = -1, bestFlags = -1;
        for (int o = 0; o + StructSize <= d.Length; o += 4)
        {
            if (!Bools(o + SFutoLevels, 25) || !Bools(o + STemples, 25) || !Bools(o + SPickups, 12)
                || !Bools(o + SStatus, Count)) continue;
            // one difficulty per level slot, 0 (unplayed) to 3
            bool diff = true;
            for (int i = 0; i < 25 && diff; i++)
            {
                int v = I(o + SLevelDiff + i * 4);
                if (v is < 0 or > 3) diff = false;
            }
            if (!diff) continue;
            // the shaken-tree list is packed from the front, so a filled slot after an empty one
            // means this is not the array
            int trees = 0;
            bool gap = false;
            for (int i = 0; i < 15; i++)
            {
                bool set = I(o + STreesShaken + i * 8 + 4) != 0;
                if (set && gap) { trees = -1; break; }
                if (set) trees++; else gap = true;
            }
            if (trees < 0 || trees != I(o + SUniqueTrees)) continue;

            // (achievement index, counter, threshold) — the game's own unlock tests
            (int Idx, int Have, int Need)[] checks =
            [
                (0,  Flags(o + SStatus, Count), Count),      // ePLATINUM: everything else
                (20, I(o + SBowBeforeMe), 50),  (23, I(o + SPiedPiper), 50),
                (24, I(o + SPoker), 30),        (26, I(o + SKiSpent), 1500),
                (27, I(o + SStealth), 100),     (29, I(o + SBoar), 10),
                (30, I(o + SBear), 10),         (14, I(o + SUniqueTrees), 15),
                (21, Flags(o + SFutoLevels, 25), 25),
                (35, Flags(o + STemples, 25), 25),
                (32, Flags(o + SPickups, 12), 12),
            ];
            if (checks.Any(c => c.Have < 0 || c.Have > 10_000_000)) continue;
            int agree = checks.Count(c =>
                d[o + SStatus + c.Idx] != 0 ? c.Have >= c.Need : c.Have < c.Need);
            if (agree < checks.Length) continue;      // the real struct agrees on every one

            // An all-zero window agrees vacuously, so prefer the candidate carrying the most
            // actual play: how many of those counters have moved at all, then how much is earned.
            int live = checks.Count(c => c.Have > 0), flags = Flags(o + SStatus, Count);
            if (live > bestLive || (live == bestLive && flags > bestFlags))
                (best, bestAgree, bestLive, bestFlags) = (o, agree, live, flags);
        }
        return best;
    }

    /// <summary>
    /// Every achievement, with earned state and — where the save tracks one — real progress.
    /// </summary>
    /// <remarks>
    /// Progress is not stored per achievement; it is derived from the counters the game keeps for
    /// its own unlock checks, so the bar on "100 stealth kills" is the game's own number. Where
    /// there is no counter (boss kills, difficulty clears) Need is 0 and the row is simply
    /// earned or not.
    /// </remarks>
    public static (List<Achv> list, string? path, string? note, List<SaveSlot> slots, int slot) Read(
        int? want = null)
    {
        var items = new List<Achv>();
        var slots = new List<SaveSlot>();
        var path = ProfilePath();
        byte[]? d = null;
        int at = -1, chosen = -1;
        string? note = null;

        if (path == null) note = "No save found yet — play the game once and the list will fill in.";
        else
        {
            try { d = File.ReadAllBytes(path); } catch (Exception e) { note = "Could not read the save: " + e.Message; }
            if (d != null)
            {
                var bases = SlotBases(d);
                if (bases != null)
                {
                    for (int i = 0; i < bases.Count; i++)
                    {
                        int b = bases[i];
                        bool empty = BitConverter.ToInt32(d, b + SlotEmpty) != 0;
                        int got = 0;
                        for (int k = 0; k < Count; k++) if (d[b + SlotAchv + SStatus + k] != 0) got++;
                        slots.Add(new SaveSlot(i, SlotNameOf(d, b), empty, SlotTimeOf(d, b), got));
                    }
                    // the slot asked for, else the one most recently played — that is the save
                    // being played now, so it is the one whose achievements are moving
                    if (want is int w && w >= 0 && w < bases.Count) chosen = w;
                    else
                        chosen = slots
                            .Where(s => !s.Empty)
                            .OrderByDescending(s => s.Played ?? DateTime.MinValue)
                            .Select(s => (int?)s.Index)
                            .FirstOrDefault() ?? 0;
                    at = bases[chosen] + SlotAchv;
                }
                else
                {
                    // not the layout we know: fall back to finding a block by its shape
                    at = Locate(d);
                    note = "Unexpected profile layout — showing the furthest-along save.";
                }
                if (at < 0) { note = "The save did not contain a readable achievement block."; d = null; }
            }
        }

        int Ctr(int off) => d == null ? 0 : BitConverter.ToInt32(d, at + off);

        int Flags(int off, int n)
        {
            if (d == null) return 0;
            int k = 0;
            for (int i = 0; i < n; i++) if (d[at + off + i] != 0) k++;
            return k;
        }

        // ⚠ THE GAME NEVER CLEARS THESE ARRAYS WHEN A SAVE RECORD IS REUSED, so a brand-new
        // profile inherits the previous occupant's per-level flags. Proven by diffing
        // playerprofiles.bin against its own .bak: records that had been "SLOT 2", "SLOT 4" and
        // even "Empty" were rewritten as a new save, and of the 360-byte achievement block only
        // about 24 bytes changed - the flag arrays survived almost untouched. That is why a save
        // with 19 minutes of playtime reported 18 of 25 temples visited and 8 of 25 levels with
        // Futo used, and why those numbers looked frozen: they were never this save's numbers.
        //
        // anLevelDifficulty IS maintained properly (it is among the bytes the game rewrites), and
        // a level that has never been played cannot have had its temple visited or Futo used on
        // it. So a per-level flag only counts where that level has been played. On the 116-hour
        // save this moves temples 24 -> 21 and Futo 21 -> 18, both now within the 21 levels it has
        // actually played; on the 19-minute save both fall to 3, which is what three levels allow.
        int FlagsOnPlayedLevels(int off)
        {
            if (d == null) return 0;
            int k = 0;
            for (int i = 0; i < 25; i++)
            {
                if (BitConverter.ToInt32(d, at + SDifficulty + i * 4) == 0) continue;
                if (d[at + off + i] != 0) k++;
            }
            return k;
        }

        // A count that says "finished" while the achievement is unearned is a leftover, not
        // progress. abPickups is not per-level so it cannot be masked - this reports it as unknown
        // rather than showing a confident 12 of 12 next to the word Locked.
        const int Unknown = -1;

        int Trust(int have, int need, bool got) => !got && need > 0 && have >= need ? Unknown : have;

        int earned = 0;
        if (d != null) for (int i = 0; i < Count; i++) if (d[at + SStatus + i] != 0) earned++;

        for (int i = 0; i < Count; i++)
        {
            var t = Defs[i];
            bool got = d != null && d[at + SStatus + i] != 0;
            // the counter behind this achievement, where the game keeps one
            (int have, int need) p = t.En switch
            {
                "ePLATINUM"      => (earned, Count),
                "eBOWBEFOREME"   => (Ctr(SBowBeforeMe), 50),
                "ePIEDPIPER"     => (Ctr(SPiedPiper), 50),
                "ePOKER"         => (Ctr(SPoker), 30),
                "eNOCHEAPTRICKS" => (Ctr(SKiSpent), 1500),
                "eNOWYOUSEEME"   => (Ctr(SStealth), 100),
                "eBOARDOM"       => (Ctr(SBoar), 10),
                "eBEARWITHME"    => (Ctr(SBear), 10),
                "eTREEHUGGER"    => (Ctr(SUniqueTrees), 15),
                "eTENGUFRIEND"   => (Ctr(STenguQuests), 0),
                "eSTOPFUTOTIME"  => (FlagsOnPlayedLevels(SFutoLevels), 25),
                "eSIGHTSEEING"   => (FlagsOnPlayedLevels(STemples), 25),
                "eCHYMIST"       => (Trust(Flags(SPickups, 12), 12, got), 12),
                _                => (0, 0),
            };
            // a finished achievement reads as full, whatever the counter has since drifted to
            if (got && p.need > 0 && p.have < p.need) p = (p.need, p.need);
            // ...but an unearned counter that already reads full is stale, not finished
            if (!got) p = (Trust(p.have, p.need, false), p.need);
            items.Add(new Achv(i, t.En, t.Title, t.Tier, t.Desc, t.Glyph, got, p.have, p.need));
        }
        return (items, path, note, slots, chosen);
    }
}
