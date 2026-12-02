namespace MiniNinjas.Launcher;

/// <summary>
/// Watches the SAVE for an achievement unlocking, and raises <see cref="Unlocked"/>.
/// </summary>
/// <remarks>
/// ⚠ READ THE SAVE, NOT THE GAME'S MEMORY. Scanning the running process looked attractive — it is
/// instant — but ZAchievements is the SERIALISABLE block, so several copies of it exist, and any
/// anchor built from its contents keys on data that CHANGES while playing (temples visited,
/// pickups collected). Every variant either watched a stale copy and never fired, or held raw
/// pointers into memory the game later freed, which killed the process outright.
/// <para>
/// The save is boring and correct: the game writes it at its own checkpoints, the launcher already
/// reads it for the Achievements tab, and it has been right every time. The cost is TIMING — the
/// popup arrives at the checkpoint rather than at the instant of the unlock.
/// </para>
/// </remarks>
public sealed class AchievementWatcher : IDisposable
{
    public event Action<Achv>? Unlocked;

    readonly object _gate = new();
    readonly string? _trigger;
    Thread? _thread;
    volatile bool _stop;

    public bool Running => _thread is { IsAlive: true };
    public string Status { get; private set; } = "idle";

    /// <param name="triggerFile">Where to tell the in-game overlay about an unlock, if anywhere.</param>
    public AchievementWatcher(string? triggerFile = null) => _trigger = triggerFile;

    public void Start()
    {
        lock (_gate)
        {
            if (Running) return;
            _stop = false;
            _thread = new Thread(Loop) { IsBackground = true, Name = "achievement-watcher" };
            _thread.Start();
        }
    }

    public void Stop() { lock (_gate) { _stop = true; _thread = null; Status = "idle"; } }

    public void Dispose() => Stop();

    void Loop()
    {
        string? stamp = null;
        bool[]? prev = null;

        while (!_stop)
        {
            try
            {
                var path = Achievements.ProfilePath();
                if (path is null) { Status = "no save yet"; Thread.Sleep(3000); continue; }

                // cheap: only parse the profile when it has actually been rewritten
                var fi = new FileInfo(path);
                var now = $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
                if (now == stamp) { Status = "watching"; Thread.Sleep(1500); continue; }
                stamp = now;

                var (list, _, _, _, _) = Achievements.Read();
                var cur = list.Select(a => a.Earned).ToArray();
                if (prev is not null && cur.Length == prev.Length)
                {
                    var fresh = new List<int>();
                    for (int i = 0; i < cur.Length; i++)
                        if (cur[i] && !prev[i]) fresh.Add(i);

                    // ⚠ SEVERAL AT ONCE MEANS A DIFFERENT SAVE WAS LOADED, not a burst of unlocks.
                    // Firing a popup per already-earned achievement would be absurd.
                    if (fresh.Count is > 0 and <= 2)
                        foreach (var i in fresh)
                        {
                            Unlocked?.Invoke(list[i]);
                            TellOverlay(i);
                        }
                }
                prev = cur;
                Status = "watching";
            }
            catch { /* the save can be mid-write; try again */ }
            Thread.Sleep(1500);
        }
    }

    /// <summary>Append the index for the in-game overlay to pick up and draw.</summary>
    void TellOverlay(int index)
    {
        if (_trigger is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_trigger)!);
            File.AppendAllText(_trigger, index + Environment.NewLine);
        }
        catch { }
    }
}
