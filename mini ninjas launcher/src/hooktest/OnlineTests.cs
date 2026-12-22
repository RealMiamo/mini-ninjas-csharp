using System.Net;
using System.Net.Sockets;
using System.Text;
using MiniNinjas.Launcher;
using MiniNinjas.Overlay;
using MiniNinjas.Overlay.Console;
using MiniNinjas.Overlay.Mp;

/// <summary>
/// The online servers on the game's Servers page. <c>Reading</c> runs with the rest; <c>hooktest online</c> goes through it
/// for real: the pass the launcher left, the service's list, a ticket, and the game server's door.
/// </summary>
static class OnlineTests
{
    public static int Fail { get; private set; }

    static bool Is(bool ok, string what)
    {
        if (!ok) Fail++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
        return ok;
    }

    public static void Reading()
    {
        Console.WriteLine();
        Console.WriteLine("== the online servers, as the service writes them ==");
        var l = OnlineServers.Parse("""
            {"servers":[{"server":"abcdefghij","name":"Mini \"N\" & co","host":"1.2.3.4","port":27970,"session":"0011","level":"C01","mod":"","players":3,"max":8},
                        {"server":"bbbbbbbbbb","name":"no address","host":"","port":27970,"level":"C01"},
                        {"server":"cccccccccc","name":"no port","host":"1.2.3.4","port":0}]}
            """);
        Is(l.Count == 1, $"one that can be joined, the two broken ones left out (got {l.Count})");
        if (l.Count == 1)
            Is(l[0] is { Id: "abcdefghij", Name: "Mini \"N\" & co", Host: "1.2.3.4", Port: 27970, Level: "C01", Players: 3, Max: 8, Online: true, Answered: false }, "name, address, level, players");
        Is(OnlineServers.Parse("""{"servers":[]}""").Count == 0 && OnlineServers.Parse("not json").Count == 0, "none, and rubbish: none");
        var label = ServersPage.Label(new ServerRow { Name = "Mini Ninjas", Level = "c03_earthcastle_bosschamber", Players = 12, Max = 16, Host = "online" });
        Is(label.Length <= ServersPage.LabelWidth && label.EndsWith("  online"), "the row says online: " + label);
    }

    /// <summary>MpClient's loop, with snapshots coming in all the while: a session at 64 gets our position 64 times a second.</summary>
    public static void Rate()
    {
        Console.WriteLine();
        Console.WriteLine("== how often our position goes out ==");
        Win32.BeginTimePeriod();
        using var us = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        us.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        foreach (int hz in (int[])[20, 40, 64])
            foreach (bool busy in (bool[])[false, true])
            {
                bool on = true;
                var server = new Thread(() =>
                {
                    using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    while (on) { s.SendTo(new byte[800], us.LocalEndPoint!); Thread.Sleep(Math.Max(1, 1000 / hz / 2)); }
                });
                if (busy) server.Start();
                var pace = new SendClock();
                var buf = new byte[4096];
                int sent = 0;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                while (System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalSeconds < 2)
                {
                    if (pace.Due(hz)) sent++;
                    if (us.Poll(pace.Wait(), SelectMode.SelectRead)) us.Receive(buf);
                }
                on = false;
                if (busy) server.Join();
                double rate = sent / 2.0;
                Is(Math.Abs(rate - hz) <= Math.Max(1.5, hz * 0.05), $"a session at {hz}{(busy ? ", snapshots coming in" : "")}: {rate:0.0} a second");
            }
    }

    /// <summary>For real. ⚠ MININJAS_TEST_ACCOUNTS must point at a test login's folder: never the one on this PC.</summary>
    public static int Live(string name)
    {
        if (Environment.GetEnvironmentVariable("MININJAS_TEST_ACCOUNTS") is not { Length: > 0 }) { Console.WriteLine("needs MININJAS_TEST_ACCOUNTS"); return 1; }
        Is(GamePass.Read() is not null, "the launcher left a pass for the game");
        OnlineServers.AskSoon();
        OnlineServers.Refresh();
        var e = OnlineServers.Last.FirstOrDefault(x => x.Name == name);
        if (!Is(e is { Answered: true }, $"the service lists '{name}' and it answers here ({OnlineServers.Last.Count} listed; problem '{OnlineServers.Problem}')")) return Fail;
        var t = OnlineServers.Ticket(e!.Id, out var why);
        if (!Is(t is not null, "a ticket " + why)) return Fail;
        Is(OnlineServers.Ticket("zzzzzzzzzz", out why) is null && why.Contains("isn't there"), "no ticket into a server that isn't there: " + why);

        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 3000 };
        string Say(string what, string want)
        {
            s.SendTo(Encoding.UTF8.GetBytes(what), e.End);
            var buf = new byte[4096];
            for (int i = 0; i < 50; i++)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = s.ReceiveFrom(buf, ref from); } catch (SocketException) { return ""; }
                var m = Encoding.UTF8.GetString(buf, 0, n);
                if (Json.Str(m, "t") == want) return m;
            }
            return "";
        }
        var no = Say("{\"t\":\"join\",\"name\":\"x\"}", "no");
        Is(Json.Str(no, "why") is { Length: > 0 }, "without a ticket: " + Json.Str(no, "why"));
        var j = Say($"{{\"t\":\"join\",\"name\":\"x\",\"ticket\":\"{t}\"}}", "joined");
        Is(Json.Int(j, "pid") == 1 && Json.Str(j, "level") is { Length: > 0 }, $"with it: in, as player {Json.Int(j, "pid")} on level '{Json.Str(j, "level")}'");
        Say($"{{\"t\":\"bye\",\"pid\":1,\"key\":\"{Json.Str(j, "key")}\"}}", "none");
        Console.WriteLine(Fail == 0 ? "ALL PASS" : $"{Fail} FAILURE(S)");
        return Fail;
    }
}
