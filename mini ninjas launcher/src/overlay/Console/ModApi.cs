using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The game's connection for mods with code of their own (version 1). The rules modders write against are in
/// <c>apps/csharp/docs/code_mods.md</c>; this is the other end of them.
/// </summary>
/// <remarks>
/// ⚠ THE API LIVES HERE, IN THE GAME, NOT IN THE LAUNCHER (the author 2026-12-13: a launcher remade in another
/// language must still run the same mods). The launcher only hands this copy a port and a password
/// (<c>MN_API_PORT</c>, <c>MN_API_TOKEN</c>) and the same two to the mods' programs.
/// <para>
/// One JSON object per line, both ways, on 127.0.0.1 only. The first line must be the hello with the
/// password: a web page can reach a local port, but cannot know the password.
/// </para>
/// <para>
/// ⚠ ANYTHING THAT TOUCHES THE GAME RUNS ON THE RENDER THREAD (<see cref="GameApi.Queue"/>), like a typed
/// command does, and the answer goes out through each connection's own sender thread, so a mod that
/// stops reading can never hold up a frame.
/// </para>
/// <para>
/// ⚠ NEVER BREAK A VERSION. New requests, events and fields may be added to api 1; a mod ignores what it
/// does not know. Anything that would change the meaning of what is there is api 2, and api 1 mods keep
/// getting api 1 answers.
/// </para>
/// </remarks>
internal static unsafe class ModApi
{
    public const int Version = 1;

    sealed class Client(TcpClient tcp, string name)
    {
        public readonly TcpClient Tcp = tcp;
        public string Name = name;
        public volatile bool Ready;
        public readonly BlockingCollection<string> Outbox = new(256);
    }

    static readonly List<Client> _clients = [];
    static readonly object _gate = new();
    static string _token = "";

    /// <summary>Start listening, if the launcher asked for it. Also loads the mods' DLLs.</summary>
    public static void Start()
    {
        ModDlls.Load();
        var portText = Environment.GetEnvironmentVariable("MN_API_PORT");
        _token = Environment.GetEnvironmentVariable("MN_API_TOKEN") ?? "";
        if (!int.TryParse(portText, out var port) || port <= 0 || _token.Length < 16)
        {
            Win32.Log("mod api: not asked for (no MN_API_PORT/MN_API_TOKEN)");
            return;
        }
        try
        {
            var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            Win32.Log($"mod api: listening on 127.0.0.1:{port}");
            WriteInfo(port);
            new Thread(() => Accept(l)) { IsBackground = true, Name = "mn-modapi" }.Start();
            new Thread(Watch) { IsBackground = true, Name = "mn-modapi-watch" }.Start();
        }
        catch (Exception e) { Win32.Log("mod api: could not listen: " + e.Message); }
    }

    /// <summary>
    /// <c>mod_api.json</c> in the game folder: for a modder starting their program by hand (from their
    /// editor) while the launcher's game runs. Programs the launcher starts get the same in their environment.
    /// </summary>
    static void WriteInfo(int port)
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? ".";
            File.WriteAllText(Path.Combine(dir, "mod_api.json"), Json(w =>
            {
                w.WriteNumber("api", Version);
                w.WriteNumber("port", port);
                w.WriteString("token", _token);
                w.WriteNumber("pid", Win32.GetCurrentProcessId());
            }));
        }
        catch (Exception e) { Win32.Log("mod api: mod_api.json not written: " + e.Message); }
    }

    static void Accept(TcpListener l)
    {
        while (true)
        {
            TcpClient tcp;
            try { tcp = l.AcceptTcpClient(); }
            catch (Exception e) { Win32.Log("mod api: stopped accepting: " + e.Message); return; }
            var c = new Client(tcp, "?");
            new Thread(() => Serve(c)) { IsBackground = true, Name = "mn-modapi-in" }.Start();
        }
    }

    static void Serve(Client c)
    {
        new Thread(() => Send(c)) { IsBackground = true, Name = "mn-modapi-out" }.Start();
        try
        {
            using var reader = new StreamReader(c.Tcp.GetStream(), new UTF8Encoding(false));
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 1 << 20) { Reply(c, null, false, "a message longer than 1 MB"); break; }
                if (line.Trim().Length == 0) continue;
                JsonElement msg;
                try { using var doc = JsonDocument.Parse(line); msg = doc.RootElement.Clone(); }
                catch { Reply(c, null, false, "not JSON: one JSON object per line"); continue; }
                if (msg.ValueKind != JsonValueKind.Object) { Reply(c, null, false, "not a JSON object"); continue; }

                if (!c.Ready)
                {
                    if (!Hello(c, msg)) break;
                    continue;
                }
                Handle(c, msg);
            }
        }
        catch (Exception e) { Win32.Log($"mod api: {c.Name}: {e.Message}"); }
        finally
        {
            lock (_gate) _clients.Remove(c);
            c.Outbox.CompleteAdding();
            if (c.Ready)
            {
                Win32.Log($"mod api: {c.Name} left");
                // its commands go with it (a bind to one stays, and works again when it is back)
                GameApi.Queue(() => Commands.RemoveFromMod(c));
            }
        }
    }

    static bool Hello(Client c, JsonElement msg)
    {
        string token = Str(msg, "token") ?? "";
        if (!msg.TryGetProperty("hello", out _) ||
            !CryptographicEquals(token, _token))
        {
            Put(c, Json(w => { w.WriteNumber("hello", Version); w.WriteBoolean("ok", false);
                               w.WriteString("error", "the first message must be {\"hello\": 1, \"token\": <MN_API_TOKEN>}"); }));
            Thread.Sleep(200);    // let it go out before the connection closes
            return false;
        }
        c.Name = Str(msg, "name") is { Length: > 0 } n ? n[..Math.Min(n.Length, 64)] : "a mod";
        int asked = msg.TryGetProperty("hello", out var h) && h.TryGetInt32(out var hv) ? hv : 1;
        c.Ready = true;
        lock (_gate) _clients.Add(c);
        Win32.Log($"mod api: {c.Name} connected (api {asked})");
        GameApi.Queue(() => DevConsole.Log($"mod connected: {c.Name}"));
        var (num, code, inLevel) = Where();
        Put(c, Json(w =>
        {
            w.WriteNumber("hello", Version);
            w.WriteBoolean("ok", true);
            w.WriteString("game", "Mini Ninjas");
            w.WriteNumber("api", Version);
            Level(w, num, code, inLevel);
        }));
        return true;
    }

    static void Handle(Client c, JsonElement msg)
    {
        JsonElement? id = msg.TryGetProperty("id", out var idv) ? idv.Clone() : null;
        var what = Str(msg, "do") ?? "";
        switch (what)
        {
            case "console":
            {
                var line = Str(msg, "line") ?? "";
                if (line.Trim().Length == 0) { Reply(c, id, false, "\"line\" is empty"); return; }
                GameApi.Queue(() =>
                {
                    DevConsole.Log($"] {line}   ({c.Name})");
                    var printed = DevConsole.Captured(() => DevConsole.Run(line, echo: false));
                    Put(c, Json(w =>
                    {
                        Id(w, id); w.WriteBoolean("ok", true);
                        w.WriteStartArray("printed");
                        foreach (var p in printed) w.WriteStringValue(p);
                        w.WriteEndArray();
                    }));
                });
                return;
            }
            case "print":
            {
                var text = Str(msg, "text") ?? "";
                bool plain = msg.TryGetProperty("plain", out var pl) && pl.ValueKind == JsonValueKind.True;
                GameApi.Queue(() => DevConsole.Log(plain ? text : $"[{c.Name}] {text}"));
                Reply(c, id, true, null);
                return;
            }
            case "add_command":
            {
                var name = (Str(msg, "name") ?? "").Trim();
                var help = Str(msg, "help") ?? "";
                GameApi.Queue(() =>
                {
                    var why = Commands.AddFromMod(c, c.Name, name, help, words => Called(c, words));
                    if (why is null) Win32.Log($"mod api: {c.Name} added the command '{name}'");
                    Reply(c, id, why is null, why);
                });
                return;
            }
            case "remove_command":
            {
                var name = (Str(msg, "name") ?? "").Trim();
                GameApi.Queue(() => Reply(c, id, Commands.RemoveFromMod(c, name) > 0, $"'{name}' is not one of this mod's commands"));
                return;
            }
            case "player":
                GameApi.Queue(() => Put(c, Json(w =>
                {
                    Id(w, id); w.WriteBoolean("ok", true);
                    bool here = GameApi.Player() != IntPtr.Zero;
                    w.WriteBoolean("in_level", here);
                    if (here && GameApi.WorldPos(out var x, out var y, out var z))
                    {
                        w.WriteNumber("x", x); w.WriteNumber("y", y); w.WriteNumber("z", z);
                    }
                    if (here && GameApi.ReadHealth(out var hp, out var max))
                    {
                        w.WriteNumber("health", hp); w.WriteNumber("max_health", max);
                    }
                })));
                return;
            case "level":
            {
                var (num, code, inLevel) = Where();
                Put(c, Json(w =>
                {
                    Id(w, id); w.WriteBoolean("ok", true);
                    Level(w, num, code, inLevel);
                }));
                return;
            }
            case "ping":
                Reply(c, id, true, null);
                return;
            default:
                Reply(c, id, false, what.Length == 0 ? "no \"do\" in the message" : $"unknown \"do\": {what}");
                return;
        }
    }

    // ── events ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Tells every mod when the level changes, or the player comes or goes (loading, menus).</summary>
    static void Watch()
    {
        var last = (-1, "", false);
        while (true)
        {
            Thread.Sleep(250);
            try
            {
                var now = Where();
                if (now == last) continue;
                last = now;
                Broadcast(Json(w =>
                {
                    w.WriteString("event", "level");
                    Level(w, now.Number, now.Code, now.InLevel);
                }));
            }
            catch (Exception e) { Win32.Log("mod api: watch: " + e.Message); }
        }
    }

    static void Broadcast(string json)
    {
        Client[] all;
        lock (_gate) all = [.. _clients];
        foreach (var c in all) Put(c, json);
    }

    /// <summary>level ("c02_leavinghome"), chapter ("C02"), level_number, in_level: the same four everywhere.</summary>
    static void Level(Utf8JsonWriter w, int num, string code, bool inLevel)
    {
        w.WriteString("level", code);
        w.WriteString("chapter", code.Length >= 3 && code[0] == 'c' && char.IsDigit(code[1]) ? "C" + code[1..3] : "");
        w.WriteNumber("level_number", num);
        w.WriteBoolean("in_level", inLevel);
    }

    /// <summary>The level as a number (the game's scene index), its name ("c02_leavinghome"), and is a player in it.</summary>
    static (int Number, string Code, bool InLevel) Where()
    {
        int n = GameApi.CurrentLevel();
        string code = n == 1 ? "frontend" : n == 24 ? "custom" : "";
        if (code.Length == 0)
            foreach (var kv in Commands.Levels)
                if (kv.Value == n && kv.Key.Contains('_')) { code = kv.Key; break; }
        return (n, code, GameApi.Player() != IntPtr.Zero);
    }

    // ── sending ─────────────────────────────────────────────────────────────────────────────

    static void Put(Client c, string json)
    {
        try { if (!c.Outbox.IsAddingCompleted) c.Outbox.TryAdd(json); } catch (InvalidOperationException) { }
    }

    static void Send(Client c)
    {
        try
        {
            var s = c.Tcp.GetStream();
            foreach (var json in c.Outbox.GetConsumingEnumerable())
            {
                var b = Encoding.UTF8.GetBytes(json + "\n");
                s.Write(b, 0, b.Length);
            }
        }
        catch { }
        finally { try { c.Tcp.Close(); } catch { } }
    }

    static void Reply(Client c, JsonElement? id, bool ok, string? error) => Put(c, Json(w =>
    {
        Id(w, id); w.WriteBoolean("ok", ok);
        if (!ok && error is not null) w.WriteString("error", error);
    }));

    /// <summary>One of this mod's commands was typed (or bound, or run by anyone): tell the mod.</summary>
    static void Called(Client c, string[] words) => Put(c, Json(w =>
    {
        w.WriteString("event", "command");
        w.WriteString("name", words.Length > 0 ? words[0] : "");
        w.WriteStartArray("args");
        foreach (var a in words.Skip(1)) w.WriteStringValue(a);
        w.WriteEndArray();
        w.WriteString("line", string.Join(' ', words));
    }));

    static void Id(Utf8JsonWriter w, JsonElement? id)
    {
        if (id is { } v) { w.WritePropertyName("id"); v.WriteTo(w); }
    }

    static string Json(Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        // (relaxed: an error text with "quotes" in it reads as written, not as \u0022)
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    static string? Str(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool CryptographicEquals(string a, string b) =>
        a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}

/// <summary>
/// DLLs from mods with code (<c>"dll"</c> in mod.json), loaded into the game by the game itself: the
/// launcher lists them in <c>MN_MOD_DLLS</c>.
/// </summary>
/// <remarks>
/// ⚠ LOADED, NOT INJECTED. Writing into another process (what "DLL injection" tools do) is what Defender
/// quarantined ninja.exe for; this is the game loading a file, the way it loads our own add-on. Windows
/// Smart App Control can still refuse an unsigned DLL, and that is said in the console.
/// After loading, an export named <c>mn_mod_start</c> (no arguments) is called once, on this thread, so a
/// DLL can do its setup outside the Windows loader lock.
/// </remarks>
internal static unsafe class ModDlls
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);

    public static void Load()
    {
        var list = Environment.GetEnvironmentVariable("MN_MOD_DLLS");
        if (string.IsNullOrWhiteSpace(list)) return;
        foreach (var path in list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = Path.GetFileName(path);
            var h = LoadLibraryW(path);
            if (h == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                var why = err switch
                {
                    193 => "it is not a 32-bit DLL (the game is 32-bit)",
                    126 => "it, or a DLL it needs, is missing",
                    4551 or 1260 => "Windows (Smart App Control or a policy) blocked it",
                    225 => "the antivirus blocked it",
                    _ => $"Windows error {err}",
                };
                Win32.Log($"mod dll: {path} NOT loaded: {why}");
                GameApi.Queue(() => DevConsole.Log($"mod DLL {name} did not load: {why}"));
                continue;
            }
            Win32.Log($"mod dll: {path} loaded");
            var start = GetProcAddress(h, "mn_mod_start");
            if (start != IntPtr.Zero)
            {
                try { ((delegate* unmanaged<void>)start)(); Win32.Log($"mod dll: {name}: mn_mod_start done"); }
                catch (Exception e) { Win32.Log($"mod dll: {name}: mn_mod_start threw: {e.Message}"); }
            }
        }
    }
}
