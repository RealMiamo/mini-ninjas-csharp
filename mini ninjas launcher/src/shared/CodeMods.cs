using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MiniNinjas.Mods;

namespace MiniNinjas.Launcher;

/// <summary>
/// Mods that run code of their own: a program the launcher starts beside the game, and/or a DLL the game
/// loads into itself. The rules for modders are in <c>apps/csharp/docs/code_mods.md</c>.
/// </summary>
/// <remarks>
/// ⚠ THE LAUNCHER'S WHOLE PART IS IN THIS FILE, AND IT IS SMALL ON PURPOSE (the author 2026-12-13: a launcher
/// remade in another language must still run the same mods). Unpack <c>code/</c>, pick a port and a
/// password, start the game with them, start the programs with them, end the programs when the game
/// ends. What a mod can DO lives in the game (overlay <c>Console/ModApi.cs</c>), never here, so a mod
/// never talks to the launcher at all.
/// <para>
/// ⚠ A CODE MOD IS A PROGRAM ON THE PLAYER'S PC, so nothing of one runs until the player said yes to
/// it once (<see cref="Allowed"/>); the Mods list asks when one is turned on.
/// </para>
/// </remarks>
public static class CodeMods
{
    /// <summary>The version of the game's mod connection this launcher starts games with.</summary>
    public const int ApiVersion = 1;

    /// <summary>One turned-on mod with code, unpacked.</summary>
    public sealed record Unpacked(string File, string Name, string Dir, ModCode Code)
    {
        /// <summary>A path the mod names ("code/x.exe"), inside its unpacked folder; null when it points outside.</summary>
        public string? Inside(string? rel)
        {
            if (string.IsNullOrWhiteSpace(rel)) return null;
            var full = Path.GetFullPath(Path.Combine(Dir, rel.Replace('/', Path.DirectorySeparatorChar)));
            return full.StartsWith(Path.Combine(Dir, "code") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? full : null;
        }
    }

    public static bool HasCode(ModManifest? m) =>
        m?.code is { } c && (!string.IsNullOrWhiteSpace(c.run) || !string.IsNullOrWhiteSpace(c.dll));

    // ── the player's yes ────────────────────────────────────────────────────────────────────

    // ⚠ A FILE OF ITS OWN, NOT launcher_config.json: the window saves its whole copy of the settings
    // whenever anything changes, and a key written behind its back would be gone at the next save.
    static string AllowedPath(string appDir) => Path.Combine(appDir, "code mods allowed.txt");

    /// <summary>The mods (by file name) the player allowed to run their code.</summary>
    public static HashSet<string> Allowed(string appDir)
    {
        try
        {
            return File.Exists(AllowedPath(appDir))
                ? new(File.ReadAllLines(AllowedPath(appDir)).Select(l => l.Trim()).Where(l => l.Length > 0), StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    public static void SetAllowed(string appDir, string modFile, bool allowed)
    {
        var set = Allowed(appDir);
        if (allowed ? !set.Add(modFile) : !set.Remove(modFile)) return;
        File.WriteAllLines(AllowedPath(appDir), set.Order(StringComparer.OrdinalIgnoreCase));
    }

    // ── unpacking ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every mod in <paramref name="modPaths"/> with code, its <c>code/</c> folder unpacked under
    /// <c>cache/code</c>. A mod whose bytes did not change is not unpacked again.
    /// </summary>
    public static List<Unpacked> Unpack(string appDir, IEnumerable<string> modPaths, Action<string> log)
    {
        var outp = new List<Unpacked>();
        // ⚠ FULL AND NORMALISED: every unpacked name is checked to start with it, and "C:/x" never starts "C:\\x"
        var root = Path.GetFullPath(Path.Combine(appDir, "cache", "code"));
        foreach (var mp in modPaths)
        {
            if (!File.Exists(mp) || !mp.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var pkg = ModPackage.Open(mp);
                if (!HasCode(pkg.Manifest)) continue;
                var id = string.Concat(pkg.Id.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
                var dir = Path.Combine(root, id + "-" + pkg.ContentHash);
                var done = Path.Combine(dir, ".unpacked");
                if (!File.Exists(done))
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    Directory.CreateDirectory(dir);
                    using var zip = ZipFile.OpenRead(mp);
                    int n = 0;
                    foreach (var e in zip.Entries)
                    {
                        if (!e.FullName.StartsWith("code/", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith('/')) continue;
                        var to = Path.GetFullPath(Path.Combine(dir, e.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        // ⚠ a name with ".." in it must not land outside the mod's own folder
                        if (!to.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                        e.ExtractToFile(to, true);
                        n++;
                    }
                    File.WriteAllText(done, DateTime.Now.ToString("s"));
                    log($"{pkg.Id}: unpacked {n} file(s) of its code");
                }
                // older unpacked copies of the same mod: gone, unless still in use
                foreach (var old in Directory.EnumerateDirectories(root, id + "-*"))
                    if (!string.Equals(old, dir, StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileName(old).Length == id.Length + 1 + pkg.ContentHash.Length)
                        try { Directory.Delete(old, true); } catch { }
                // (keyed by the mod's id, as the yes is: a mod in a pack is "Pack/…/x.zip", ModPacks)
                outp.Add(new Unpacked(ModPacks.IdOf(Path.Combine(appDir, "mods"), mp), pkg.Manifest?.name ?? pkg.Id, dir, pkg.Manifest!.code!));
            }
            catch (Exception e) { log($"{Path.GetFileName(mp)}: its code could not be unpacked: {e.Message}"); }
        }
        return outp;
    }

    // ── the connection's port and password ──────────────────────────────────────────────────

    /// <summary>A port nothing on this PC listens on right now (the game takes it a moment later).</summary>
    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    // ── programs ────────────────────────────────────────────────────────────────────────────

    /// <summary>A started mod program, and where its output goes.</summary>
    public sealed record Running(string Name, Process Process, StreamWriter Log);

    /// <summary>
    /// Start every mod's program. Returns the ones that started; <paramref name="problem"/> gets one line
    /// per mod that could not start, in the player's words.
    /// </summary>
    public static List<Running> Start(IEnumerable<Unpacked> mods, string appDir, string gameDir, int gamePid,
                                      int port, string token, Action<string> log, Action<string> problem)
    {
        var started = new List<Running>();
        foreach (var m in mods)
        {
            if (string.IsNullOrWhiteSpace(m.Code.run)) continue;
            var file = m.Inside(m.Code.run);
            if (file is null || !File.Exists(file))
            { problem($"{m.Name}: its program \"{m.Code.run}\" is not in the mod (it has to be under code/)."); continue; }

            string exe; var args = new List<string>();
            bool isPy = file.EndsWith(".py", StringComparison.OrdinalIgnoreCase);
            Python.Found? python = null;
            if (isPy || (m.Code.needs ?? "").Equals("python", StringComparison.OrdinalIgnoreCase))
            {
                python = Python.Find();
                if (python is null)
                { problem($"{m.Name} needs Python, and Python is not on this PC. Fixes → Install Python adds it."); continue; }
            }
            if (isPy) { exe = python!.Exe; args.Add("-u"); args.Add(file); }
            else if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe = file;
            else { problem($"{m.Name}: the launcher cannot start \"{m.Code.run}\" (a program has to be an .exe or a .py)."); continue; }
            args.AddRange(m.Code.args ?? []);

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = m.Dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["MN_API_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            psi.Environment["MN_API_TOKEN"] = token;
            psi.Environment["MN_API_VERSION"] = ApiVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
            psi.Environment["MN_GAME_DIR"] = gameDir;
            psi.Environment["MN_GAME_PID"] = gamePid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            psi.Environment["MN_MOD_DIR"] = m.Dir;
            psi.Environment["MN_MOD_NAME"] = m.Name;
            if (python is not null)
            {
                psi.Environment["PYTHONIOENCODING"] = "utf-8";
                psi.Environment["PATH"] = Path.GetDirectoryName(python.Exe) + ";" + psi.Environment["PATH"];
            }

            StreamWriter? w = null;
            try
            {
                var logs = Path.Combine(appDir, "logs", "mods");
                Directory.CreateDirectory(logs);
                w = new StreamWriter(Path.Combine(logs, Path.GetFileNameWithoutExtension(m.File) + ".log"), false) { AutoFlush = true };
                w.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {m.Name}: {exe} {string.Join(' ', args)}");
                var p = Process.Start(psi) ?? throw new InvalidOperationException("Windows did not start it");
                var gate = new object();
                var ww = w;
                p.OutputDataReceived += (_, e) => { if (e.Data is { } d) lock (gate) try { ww.WriteLine(d); } catch { } };
                p.ErrorDataReceived += (_, e) => { if (e.Data is { } d) lock (gate) try { ww.WriteLine("! " + d); } catch { } };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                started.Add(new Running(m.Name, p, w));
                log($"{m.Name}: its program started (process {p.Id})");
            }
            catch (Exception e)
            {
                w?.Dispose();
                int code = e is System.ComponentModel.Win32Exception we ? we.NativeErrorCode : 0;
                problem($"{m.Name}: Windows would not start its program" + code switch
                {
                    4551 => " (Smart App Control blocks programs that are not signed).",
                    225 or 226 => " (your antivirus blocked it).",
                    _ => $": {e.Message}",
                });
            }
        }
        return started;
    }

    /// <summary>
    /// When the game is gone, the programs go too: they are told by their connection closing, and what is
    /// still there 5 seconds later is ended (only processes this launcher started, by id).
    /// </summary>
    public static void EndWithGame(int gamePid, List<Running> programs, Action<string> log)
    {
        if (programs.Count == 0) return;
        Task.Run(() =>
        {
            try { using var g = Process.GetProcessById(gamePid); g.WaitForExit(); } catch { }
            var until = DateTime.UtcNow.AddSeconds(5);
            foreach (var r in programs)
            {
                try
                {
                    var left = until - DateTime.UtcNow;
                    if (!r.Process.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero))
                    {
                        r.Process.Kill(entireProcessTree: true);
                        log($"{r.Name}: its program was still running after the game closed, so it was ended");
                    }
                    else log($"{r.Name}: its program ended with the game");
                }
                catch { }
                finally { try { r.Process.Dispose(); r.Log.Dispose(); } catch { } }
            }
        });
    }

    /// <summary>The DLLs the game is to load into itself, as one list for <c>MN_MOD_DLLS</c>.</summary>
    public static string DllList(IEnumerable<Unpacked> mods, Action<string> problem)
    {
        var list = new List<string>();
        foreach (var m in mods)
        {
            if (string.IsNullOrWhiteSpace(m.Code.dll)) continue;
            var f = m.Inside(m.Code.dll);
            if (f is null || !File.Exists(f)) { problem($"{m.Name}: its DLL \"{m.Code.dll}\" is not in the mod (it has to be under code/)."); continue; }
            list.Add(f);
        }
        return string.Join(";", list);
    }
}

/// <summary>
/// Python, for mods written in it: finding it, and the one-button install on the Fixes page.
/// </summary>
/// <remarks>
/// ⚠ THE ONE EXCEPTION TO "NOTHING WE SHIP INSTALLS ANYTHING" (the author 2026-12-13: "innside fixes we can
/// have a install python"). It is a button the player presses, never automatic, and only Python. It
/// installs for this Windows user only (no admin): through Windows' own package manager when the PC has
/// it, else the python.org installer, which is used only if its bytes are exactly the pinned ones.
/// <para>
/// ⚠ FOUND THROUGH THE REGISTRY (PEP 514), NEVER BY RUNNING "python". On a PC without it, Windows has a
/// stand-in python.exe on PATH that opens the Microsoft Store instead of running anything.
/// </para>
/// </remarks>
public static class Python
{
    public sealed record Found(string Exe, Version Version);

    const string WingetId = "Python.Python.3.13";
    const string InstallerUrl = "https://www.python.org/ftp/python/3.13.9/python-3.13.9-amd64.exe";
    const string InstallerSha256 = "200ddff856bbff949d2cc1be42e8807c07538abd6b6966d5113a094cf628c5c5";

    /// <summary>The newest Python 3.8 or later installed for this user or the whole PC; null when none.</summary>
    public static Found? Find()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var all = new List<Found>();
        foreach (var hive in new[] { Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryHive.LocalMachine })
            foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
            {
                try
                {
                    using var b = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view);
                    using var core = b.OpenSubKey(@"Software\Python\PythonCore");
                    if (core is null) continue;
                    foreach (var tag in core.GetSubKeyNames())
                    {
                        using var ip = core.OpenSubKey(tag + @"\InstallPath");
                        if (ip is null) continue;
                        var exe = ip.GetValue("ExecutablePath") as string
                                  ?? (ip.GetValue(null) is string d ? Path.Combine(d, "python.exe") : null);
                        if (exe is null || !File.Exists(exe)) continue;
                        using var t = core.OpenSubKey(tag);
                        var vs = t?.GetValue("SysVersion") as string ?? new string(tag.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
                        if (Version.TryParse(vs.Count(c => c == '.') == 0 ? vs + ".0" : vs, out var v) && v >= new Version(3, 8))
                            all.Add(new Found(exe, v));
                    }
                }
                catch { }
            }
        return all.OrderByDescending(f => f.Version).FirstOrDefault();
    }

    /// <summary>
    /// Install Python 3.13 for this Windows user. Returns null when Python is there afterwards, else what
    /// went wrong (in the player's words, for the report). Takes a few minutes; <paramref name="say"/> follows it.
    /// </summary>
    public static string? Install(string appDir, Action<string> say)
    {
        if (Find() is not null) return null;
        string? wingetWhy = null;
        try
        {
            say("Installing Python with Windows' package manager (winget)…");
            var psi = new ProcessStartInfo("winget") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "install", "--id", WingetId, "--exact", "--scope", "user", "--silent",
                                      "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) wingetWhy = "winget did not start";
            else if (!p.WaitForExit(TimeSpan.FromMinutes(15))) wingetWhy = "winget took longer than 15 minutes";
            else if (Find() is not null) return null;
            else wingetWhy = $"winget finished (code 0x{unchecked((uint)p.ExitCode):X8}) but no Python is there";
        }
        catch (Exception e) { wingetWhy = "this PC has no winget (" + e.Message + ")"; }

        // no winget, or it did not work: the python.org installer, checked byte for byte
        try
        {
            say("Downloading Python 3.13.9 from python.org…");
            var dir = Path.Combine(appDir, "cache", "python");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, Path.GetFileName(new Uri(InstallerUrl).LocalPath));
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                var bytes = http.GetByteArrayAsync(InstallerUrl).GetAwaiter().GetResult();
                var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (sha != InstallerSha256)
                    return $"The Python installer that was downloaded is not the expected one (checksum {sha[..12]}…), so it was not run. winget: {wingetWhy}.";
                File.WriteAllBytes(file, bytes);
            }
            say("Installing Python 3.13.9 (for this Windows user only)…");
            var psi = new ProcessStartInfo(file) { UseShellExecute = false };
            foreach (var a in new[] { "/quiet", "InstallAllUsers=0", "Include_launcher=0", "Include_test=0", "PrependPath=0", "Shortcuts=0" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return "The Python installer did not start. winget: " + wingetWhy + ".";
            if (!p.WaitForExit(TimeSpan.FromMinutes(15))) return "The Python installer took longer than 15 minutes.";
            try { File.Delete(file); } catch { }
            return Find() is not null ? null
                : $"The Python installer finished (code 0x{unchecked((uint)p.ExitCode):X8}) but no Python is there. winget: {wingetWhy}.";
        }
        catch (Exception e) { return "Python could not be installed: " + e.Message + ". winget: " + wingetWhy + "."; }
    }
}
