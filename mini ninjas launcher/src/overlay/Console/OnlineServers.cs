using System.Net;
using System.Net.Sockets;
using System.Text;
using MiniNinjas.Launcher;
using MiniNinjas.Overlay.Mp;

namespace MiniNinjas.Overlay.Console;

/// <summary>One session to join: this computer's, the home network's, or an online one.</summary>
internal sealed class ServerEntry
{
    public string Id = "", Name = "", Host = "127.0.0.1", Level = "", Mod = "";
    public int Port, Players, Max;
    public double Beat;
    public bool Answered;

    /// <summary>From the launcher's service: <see cref="Id"/> is its id there, and joining takes a ticket.</summary>
    public bool Online;

    public IPEndPoint End => new(IPAddress.TryParse(Host, out var ip) ? ip : IPAddress.Loopback, Port);
}

/// <summary>
/// The online servers, for the game's Servers page (the author 2026-12-16: "can we get ingame servers too work").
/// </summary>
/// <remarks>
/// The launcher, when its player is logged in, leaves a <see cref="GamePass"/>; with it this asks the launcher's service
/// for the servers that player may join, and for a one-time ticket into one. Without a login there is no pass, nothing is
/// asked, and the page shows this computer's servers as before. Who may see a server is the service's business (admins
/// only, at first): one this player may not join is not in the answer at all.
/// <para>⚠ ASKING WAITS ON THE INTERNET: from the page's own thread or the session's, never the game's.</para>
/// </remarks>
internal static class OnlineServers
{
    static volatile List<ServerEntry> _last = [];
    static long _next;
    static int _asked;

    /// <summary>The online servers as last heard.</summary>
    public static IReadOnlyList<ServerEntry> Last => _last;

    /// <summary>Why there are none, when there should have been an answer; else "". Short: the page has one line for it.</summary>
    public static string Problem { get; private set; } = "";

    /// <summary>The menu came up, or Refresh was pressed: ask at the next chance, and often again at first.</summary>
    public static void AskSoon() { _next = 0; _asked = 0; }

    /// <summary>Ask the service when it is time: every 15 s for two minutes, then once a minute.</summary>
    public static void Refresh()
    {
        long now = Environment.TickCount64;
        if (now < _next) return;
        _next = now + (++_asked < 8 ? 15_000 : 60_000);
        if (GamePass.Read() is not { } p) { _last = []; Problem = ""; return; }

        var (status, body) = Web.Ask("GET", p.Service + "/v1/game/servers", p.Pass);
        if (status != 200)
        {
            _last = [];
            Problem = status is 0 or >= 500 ? "Online servers can't be reached" : "";
            Win32.Log($"online servers: {(status == 0 ? "no answer" : status + " " + (Json.Str(body, "error") ?? ""))}");
            return;
        }
        var found = Parse(body);
        var silent = new List<string>();
        foreach (var e in found)
        {
            // ⚠ ASK IT TOO: the service says it is up, only its answer says this PC can reach it
            var reply = Hello(e.End, 700, 620) ?? Hello(e.End, 900, 620);
            if (reply is null) { silent.Add($"{e.Name} ({e.Host}:{e.Port})"); continue; }
            e.Answered = true;
            e.Level = Json.Str(reply, "level") ?? e.Level;
            e.Players = Json.Int(reply, "players", e.Players);
            e.Max = Json.Int(reply, "max", e.Max);
        }
        Problem = silent.Count > 0 ? "An online server doesn't answer" : "";
        if (silent.Count > 0) Win32.Log("online servers: up, says the service, but no answer from " + string.Join(", ", silent));
        if (found.Count != _last.Count || _asked == 1) Win32.Log($"online servers: {found.Count} listed, {found.Count - silent.Count} answered");
        _last = found;
    }

    internal static List<ServerEntry> Parse(string body)
    {
        var list = new List<ServerEntry>();
        foreach (var row in Json.Rows(body, "servers"))
        {
            var e = new ServerEntry
            {
                Id = Json.Str(row, "server") ?? "", Name = Json.Str(row, "name") ?? "(no name)", Host = Json.Str(row, "host") ?? "",
                Level = Json.Str(row, "level") ?? "", Mod = Json.Str(row, "mod") ?? "", Port = Json.Int(row, "port"),
                Players = Json.Int(row, "players"), Max = Json.Int(row, "max"), Online = true,
            };
            if (e.Id.Length > 0 && e.Port is > 0 and < 65536 && IPAddress.TryParse(e.Host, out _)) list.Add(e);
        }
        return list;
    }

    /// <summary>A ticket into this server, good once within a minute. Null: <paramref name="why"/>.</summary>
    public static string? Ticket(string server, out string why)
    {
        why = "";
        if (GamePass.Read() is not { } p) { why = "log in in the launcher first"; return null; }
        var (status, body) = Web.Ask("POST", p.Service + "/v1/game/join", p.Pass, "{\"server\":" + Json.Quote(server) + "}");
        if (status == 200 && Json.Str(body, "ticket") is { Length: 32 } t) return t;
        why = status == 0 ? "the online servers can't be reached" : Json.Str(body, "error") ?? $"the service had a problem ({status})";
        return null;
    }

    /// <summary>
    /// Ask one server what it is, without joining; null when it doesn't answer.
    /// </summary>
    /// <param name="size">
    /// Make the question at least this many bytes. An online server answers nothing smaller than its answer, so nobody
    /// can use it to flood somebody else (ServerCore "hello").
    /// </param>
    public static string? Hello(IPEndPoint ep, int timeoutMs, int size = 0)
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = timeoutMs };
            s.SendTo(Encoding.UTF8.GetBytes(size > 0 ? "{\"t\":\"hello\",\"pad\":\"" + new string('.', size) + "\"}" : "{\"t\":\"hello\"}"), ep);
            var buf = new byte[2048];
            var from = (EndPoint)new IPEndPoint(IPAddress.Any, 0);
            int n = s.ReceiveFrom(buf, ref from);
            return n > 0 ? Encoding.UTF8.GetString(buf, 0, n) : null;
        }
        catch { return null; }
    }
}
