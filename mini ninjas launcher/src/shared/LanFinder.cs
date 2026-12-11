using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MiniNinjas.Launcher;

/// <summary>A session found on the local network.</summary>
public sealed class LanSession
{
    public string Id = "", Name = "", Host = "", Level = "", Mod = "";
    public int Port, Players, Max;

    /// <summary><c>host:port</c>, which is what the overlay's <c>mp=</c> option takes.</summary>
    public string Address => $"{Host}:{Port}";
}

/// <summary>
/// Finding Mini Ninjas sessions on the home network, for the game menu's LAN page.
/// </summary>
/// <remarks>
/// ⚠ THE SERVER ALREADY ANSWERS THIS. MiniNinjasServer binds a second UDP socket on
/// <see cref="DiscoveryPort"/> (27960, shared, so several servers on one machine all answer) and
/// replies to the five bytes <c>MNMP?</c> with its <c>info</c> message: id, name, players, max, level,
/// mod and the session's own port. So finding a server is one broadcast and a short wait -- nothing
/// to sign up for and nothing central. The address to join is where the answer CAME FROM, plus the
/// port it names.
/// <para>
/// ⚠ EVERY NETWORK, NOT ONLY THE FIRST. A plain 255.255.255.255 leaves through one adapter on
/// Windows, and a machine with a VPN or a virtual adapter picks the wrong one; each adapter's own
/// broadcast address is asked as well.
/// </para>
/// <para>
/// ⚠ AND BY ADDRESS, for networks that drop broadcasts (some routers and mesh systems do): an IP
/// typed in is asked directly -- <c>MNMP?</c> to its discovery port, or <c>hello</c> to
/// <c>ip:port</c> when a port is given.
/// </para>
/// <para>
/// ⚠ COMPILED INTO THE OVERLAY (NativeAOT), so the answer is read with JsonDocument: no
/// serializer, nothing reflection could need.
/// </para>
/// </remarks>
public static class LanFinder
{
    public const int DiscoveryPort = 27960;
    static readonly byte[] Magic = Encoding.ASCII.GetBytes("MNMP?");
    static readonly byte[] HelloMsg = Encoding.UTF8.GetBytes("{\"t\":\"hello\"}");

    /// <summary>
    /// Ask the network (and <paramref name="direct"/>, when given) who is hosting. Blocks for about
    /// <paramref name="waitMs"/>; call it off the UI thread.
    /// </summary>
    /// <param name="direct">An IP, or <c>ip:port</c>, to ask directly; null for broadcast only.</param>
    /// <param name="why">What went wrong, when nothing could even be sent.</param>
    public static List<LanSession> Find(int waitMs, string? direct, out string why)
    {
        why = "";
        var found = new Dictionary<string, LanSession>(StringComparer.OrdinalIgnoreCase);
        _routed = RoutedNets();
        _defaultIp = DefaultRouteIp();
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.EnableBroadcast = true;
            s.Bind(new IPEndPoint(IPAddress.Any, 0));

            var asks = new List<(IPEndPoint to, byte[] what)>();
            if (direct is { Length: > 0 })
            {
                if (!TryParse(direct.Trim(), out var ip, out var port))
                {
                    why = $"\"{direct.Trim()}\" is not an address -- type it like 192.168.1.20";
                    return [];
                }
                asks.Add(port > 0 ? (new IPEndPoint(ip, port), HelloMsg) : (new IPEndPoint(ip, DiscoveryPort), Magic));
            }
            else
            {
                asks.Add((new IPEndPoint(IPAddress.Broadcast, DiscoveryPort), Magic));
                foreach (var b in DirectedBroadcasts()) asks.Add((new IPEndPoint(b, DiscoveryPort), Magic));
            }

            // twice, a moment apart: UDP may drop one, and nobody notices a second question
            int sent = 0;
            for (int round = 0; round < 2; round++)
            {
                foreach (var (to, what) in asks)
                {
                    try { s.SendTo(what, to); sent++; }
                    catch (SocketException) { }                 // an adapter that is down: the others still go
                }
                if (round == 0) Listen(s, found, 250);
            }
            if (sent == 0) { why = "this computer could not send on any network"; return []; }
            Listen(s, found, Math.Max(200, waitMs - 250));
        }
        catch (Exception e) { why = e.Message; }
        return [.. found.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Address)];
    }

    /// <summary>Collect answers for <paramref name="ms"/> milliseconds.</summary>
    static void Listen(Socket s, Dictionary<string, LanSession> found, int ms)
    {
        var buf = new byte[4096];
        long until = Environment.TickCount64 + ms;
        while (true)
        {
            long left = until - Environment.TickCount64;
            if (left <= 0) return;
            s.ReceiveTimeout = (int)Math.Max(1, left);
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try { n = s.ReceiveFrom(buf, ref from); }
            catch (SocketException) { return; }               // the timeout: nobody else is answering
            if (n <= 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(buf.AsMemory(0, n));
                var o = doc.RootElement;
                if (o.ValueKind != JsonValueKind.Object || Str(o, "t") != "info") continue;
                var ip = ((IPEndPoint)from).Address;
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                var e = new LanSession
                {
                    Id = Str(o, "id"),
                    Name = Str(o, "name") is { Length: > 0 } nm ? nm : "(no name)",
                    Host = ip.ToString(),
                    Port = Int(o, "port"),
                    Players = Int(o, "players"),
                    Max = Int(o, "max"),
                    Level = Str(o, "level"),
                    Mod = Str(o, "mod"),
                };
                if (e.Port <= 0) e.Port = ((IPEndPoint)from).Port;   // a hello answer comes from the session port itself
                // one row per session: the same server is heard on every adapter that reaches it
                var key = e.Id.Length > 0 ? e.Id : e.Address;
                if (!found.TryGetValue(key, out var had) || Prefer(e.Host, had.Host)) found[key] = e;
            }
            catch { }                                         // not one of ours
        }
    }

    /// <summary>Two answers from one server: keep its HOME-NETWORK address.</summary>
    /// <remarks>
    /// ⚠ THE SAME SERVER ANSWERS ON EVERY ADAPTER (2026-12-09 test on the author's PC): the first answer came
    /// from 25.33.168.36 -- a VPN-style adapter (Hamachi uses 25.x) -- which another computer in the house
    /// cannot reach. The private home ranges win, then anything else, then link-local, then loopback.
    /// </remarks>
    static bool Prefer(string a, string b) => Rank(a) > Rank(b);

    /// <summary>
    /// The subnets of this computer's adapters that have a router (a default gateway): the real home
    /// network, as opposed to virtual adapters (VirtualBox 192.168.56.x, VPNs) that have none.
    /// </summary>
    static List<(uint net, uint mask)> _routed = [];

    /// <summary>This computer's address on its default route (what the server itself calls its host).</summary>
    static string _defaultIp = "";

    /// <summary>
    /// How good an address is to show and join: the default-route address wins, then any address on a
    /// network with a router, then the private home ranges; link-local and loopback last.
    /// </summary>
    /// <remarks>
    /// ⚠ A SCORE, NOT A RANK (same test): a VPN adapter (25.x) has a "gateway" too and tied with the real
    /// network, and VirtualBox's 192.168.56.1 is a private range without being the home network.
    /// From another computer every answer comes from the server's home-network address anyway; this
    /// is what makes the list on the SERVER's own computer show the address to type on the other one.
    /// </remarks>
    static int Rank(string h)
    {
        int score;
        if (h.StartsWith("127.")) score = 0;
        else if (h.StartsWith("169.254.")) score = 1;
        else if (h.StartsWith("192.168.") || h.StartsWith("10.")) score = 3;
        else if (h.StartsWith("172.") && int.TryParse(h.Split('.')[1], out var b2) && b2 is >= 16 and <= 31) score = 3;
        else score = 2;
        if (IPAddress.TryParse(h, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            uint v = U32(ip);
            foreach (var (net, mask) in _routed) if ((v & mask) == net) { score += 4; break; }
        }
        if (h == _defaultIp) score += 8;
        return score;
    }

    static string DefaultRouteIp()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect("8.8.8.8", 53);           // sends nothing: picks the route's interface
            return ((IPEndPoint)probe.LocalEndPoint!).Address.ToString();
        }
        catch { return ""; }
    }

    static uint U32(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    static List<(uint, uint)> RoutedNets()
    {
        var list = new List<(uint, uint)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var props = ni.GetIPProperties();
                if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                     && !g.Address.Equals(IPAddress.Any))) continue;
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                    uint mask = U32(ua.IPv4Mask);
                    if (mask == 0) continue;
                    list.Add((U32(ua.Address) & mask, mask));
                }
            }
        }
        catch { }
        return list;
    }

    static string Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind is JsonValueKind.Null ? "" : v.GetRawText()
            : "";

    static int Int(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetInt32(out var i) ? i : (int)v.GetDouble();
        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var j) ? j : 0;
    }


    static bool TryParse(string text, out IPAddress ip, out int port)
    {
        port = 0;
        ip = IPAddress.None;
        var host = text;
        int colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon)
        {
            if (!int.TryParse(text[(colon + 1)..], out port) || port is <= 0 or > 65535) return false;
            host = text[..colon];
        }
        if (IPAddress.TryParse(host, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            ip = parsed;
            return true;
        }
        try
        {
            // a computer's name works too on most home networks
            var a = Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
            if (a is null) return false;
            ip = a;
            return true;
        }
        catch { return false; }
    }

    /// <summary>Each working IPv4 adapter's own broadcast address (192.168.1.255 for 192.168.1.x/24).</summary>
    static IEnumerable<IPAddress> DirectedBroadcasts()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    if (mask.All(b => b == 0)) continue;
                    var bc = new byte[4];
                    for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                    var addr = new IPAddress(bc);
                    if (!list.Contains(addr)) list.Add(addr);
                }
            }
        }
        catch { }
        return list;
    }
}
