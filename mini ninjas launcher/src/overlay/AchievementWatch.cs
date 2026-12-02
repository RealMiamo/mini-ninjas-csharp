namespace MiniNinjas.Overlay;

/// <summary>
/// Shows a popup when the launcher says an achievement was unlocked.
/// </summary>
/// <remarks>
/// ⚠ THE GAME IS NOT THE PLACE TO WORK THIS OUT. Three attempts to detect the unlock in-process
/// all failed or were unsafe: ZAchievements is the SERIALISABLE block, so several copies exist and
/// pinning one picks the wrong one; the save-derived anchor keyed on futo levels, temples and
/// pickups, which CHANGE while playing, so the live block stopped matching the moment she visited
/// a temple; and holding raw pointers into the game's heap eventually read freed memory and killed
/// the process.
/// <para>
/// The launcher already knows — it reads the save and was right every time — and the overlay can
/// already draw. So the launcher writes the index of each newly earned achievement into a file and
/// this only has to render it. No scanning, no pointers into the game's heap, nothing to crash.
/// </para>
/// <para>
/// ⚠ The cost is TIMING: the save is written at the game's own checkpoints, so the popup arrives
/// then rather than at the instant of the unlock.
/// </para>
/// </remarks>
internal static class AchievementWatch
{
    static readonly string[] Names =
    [
        "ePLATINUM", "eOFFYOUGO", "eFOUNDFUTO", "eFREEDSUZUME", "eFREEDSHUN", "eFREEDKUNOICHI",
        "eFREEDTORA", "eLOSTANDFOUND", "eOFFTHERICHTERSCALE", "eSMELLYOULATER", "eTRIPPEDANDFELL",
        "eCRASHLANDING", "eRESTOREBALANCE", "eANIMALFRIEND", "eTREEHUGGER", "eSAGEOFPHILOSOPHY",
        "eAVALANCHE", "eSMOOTHSAILING", "eLITTLENINJA", "eHARDLITTLENINJA", "eBOWBEFOREME",
        "eSTOPFUTOTIME", "eEATMYDUST", "ePIEDPIPER", "ePOKER", "eDONTBLAMEIT", "eNOCHEAPTRICKS",
        "eNOWYOUSEEME", "eBIGGUY", "eBOARDOM", "eBEARWITHME", "eSILENTNINJA", "eCHYMIST",
        "eCOMPLETIST", "eTENGUFRIEND", "eSIGHTSEEING",
    ];

    static readonly string[] Titles =
    [
        "Platinum", "Off You Go", "Found Futo", "Found Suzume", "Found Shun", "Found Kunoichi",
        "Found Tora", "Lost and Found", "Off the Richter Scale", "Smell You Later",
        "Tripped and Fell", "Crash Landing", "Restore Balance", "Animal Friend", "Tree Hugger",
        "Sage of Philosophy", "Avalanche", "Smooth Sailing", "Little Ninja", "Hard Little Ninja",
        "Bow Before Me", "Stop! Futo Time!", "Eat My Dust", "Pied Piper", "Poker",
        "Don't Blame it on the Sunshine", "No Conjurer of Cheap Tricks", "Now You See Me…",
        "Big Guy", "Boardom", "Bear With Me", "Silent Assas… Ninja", "Botanist", "Completist",
        "Tengu Friend", "Sightseeing",
    ];

    static readonly string[] Descs =
    [
        "Unlock every other achievement", "Complete basic training", "Find Futo",
        "Find and free Suzume", "Find and free Shun", "Find and free Kunoichi",
        "Find and free Tora", "Retrieve all five missing ninja", "Defeat the boss Lumbering Fool",
        "Defeat the boss Windy Pants", "Defeat the boss Timid Swimmer",
        "Defeat the boss Screeching Owl", "Defeat the Evil Samurai Warlord",
        "Free all caged animals", "Shake 15 trees", "Reach the level cap",
        "Defeat an enemy as a snowball", "Raft the Great River Canyon without a mishap",
        "Complete the game on easy or medium", "Complete the game on hard",
        "Defeat 50 enemies with the bow", "Use Futo in combat on every level",
        "Travel far at full gallop", "Make 50 enemies dance",
        "Defeat 30 spearmen with the spear", "Bring sunshine to the graveyard",
        "Spend 1500 Ki on Kuji magic", "Defeat 100 enemies with a stealth attack",
        "Defeat a large one", "Defeat 10 enemies as the boar", "Defeat 10 enemies as the bear",
        "Complete a level without being seen", "Collect one of every ingredient",
        "Collect all Jizo statues", "Complete every Wandering Tengu quest", "Visit all temples",
    ];

    /// <summary>The launcher drops one index per line here; we show it and delete the file.</summary>
    static string TriggerPath => Path.Combine(AppContext.BaseDirectory, "overlay_popup.txt");

    /// <summary>Show one by index, for the console's  command.</summary>
    public static void ShowByIndex(int ix)
    {
        if (ix < 0 || ix >= Titles.Length) return;
        Renderer.Show(Names[ix], Titles[ix], Descs[ix]);
    }

    public static void Run()
    {
        Win32.Log("watch: waiting on " + TriggerPath);
        while (true)
        {
            try
            {
                if (File.Exists(TriggerPath))
                {
                    string[] lines;
                    // the launcher may still be writing it; come back next tick
                    try { lines = File.ReadAllLines(TriggerPath); }
                    catch { Thread.Sleep(200); continue; }
                    try { File.Delete(TriggerPath); } catch { }
                    foreach (var ln in lines)
                    {
                        var t = ln.Trim();
                        if (t.Length == 0) continue;
                        if (!int.TryParse(t, out int ix) || ix < 0 || ix >= Titles.Length) continue;
                        Renderer.Show(Names[ix], Titles[ix], Descs[ix]);
                    }
                }
            }
            catch { }
            Thread.Sleep(300);
        }
    }
}
