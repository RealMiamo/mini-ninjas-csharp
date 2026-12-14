using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MiniNinjas.Launcher;

/// <summary>A Steam account linked to a profile: its 17-digit id, the name and picture it had when linked, and its page.</summary>
/// <param name="Avatar">The address of its picture on Steam's servers, or "".</param>
public sealed record SteamUser(string Id, string Name, string Link, string Avatar)
{
    /// <summary>The name, or the id when Steam didn't say (a private profile).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Shown => Name.Length > 0 ? Name : Id;
}

/// <summary>
/// Linking a Steam account (the author 2026-12-13: "yes build steam first"): Steam's own sign-in page, in the player's browser.
/// </summary>
/// <remarks>
/// HOW: Steam's OpenID 2.0. The launcher opens <c>steamcommunity.com/openid/login</c> in the browser with a return address on
/// this PC (<c>http://127.0.0.1:&lt;free port&gt;/steam/&lt;random&gt;</c>), and waits there. The player signs in ON STEAM'S
/// PAGE; the launcher never sees a password. Steam sends the browser back with the account's id, signed, and the launcher
/// asks Steam whether that answer is really its own (check_authentication) before believing it. Name and picture come from
/// the public profile (<c>/profiles/&lt;id&gt;/?xml=1</c>): no Steam Web API key, so nothing secret is in the launcher.
/// <para>
/// ⚠ STEAM IS ASKED ONLY WHEN THE PLAYER PRESSES LINK STEAM, like speedrun.com.
/// </para>
/// <para>
/// ⚠ THE WAITING PLACE IS A PLAIN SOCKET ON 127.0.0.1, not HttpListener: http.sys wants an admin-made URL reservation for
/// anything but "localhost", and loopback-only never reaches the network (no firewall question either). It answers exactly
/// one address (the random one) and stops after 5 minutes or the first real answer.
/// </para>
/// <para>
/// ⚠ LATER (accounts online, docs/accounts_vision.md): the same sign-in becomes "Log in with Steam" -- the account is our own
/// record with Steam attached, never "the Steam id is the account".
/// </para>
/// </remarks>
public static partial class SteamLink
{
    public const string OpenIdEndpoint = "https://steamcommunity.com/openid/login";
    const string OpenIdNs = "http://specs.openid.net/auth/2.0";
    const string Select = "http://specs.openid.net/auth/2.0/identifier_select";

    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 3 })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 4 << 20,
        DefaultRequestHeaders = { { "User-Agent", "MiniNinjasLauncher/2.5" } },
    };

    [GeneratedRegex(@"^https://steamcommunity\.com/openid/id/(7656\d{13})$")]
    private static partial Regex ClaimedId();

    /// <summary>Where the browser is sent to sign in.</summary>
    public static string LoginUrl(string returnTo, string realm)
    {
        static string E(string s) => Uri.EscapeDataString(s);
        return OpenIdEndpoint
            + "?openid.ns=" + E(OpenIdNs)
            + "&openid.mode=checkid_setup"
            + "&openid.return_to=" + E(returnTo)
            + "&openid.realm=" + E(realm)
            + "&openid.identity=" + E(Select)
            + "&openid.claimed_id=" + E(Select);
    }

    /// <summary>
    /// Sign in with Steam: <paramref name="openBrowser"/> is handed Steam's sign-in address, then this waits for the answer
    /// (5 minutes at most, or until <paramref name="cancel"/>). The Steam account, or what went wrong in words.
    /// </summary>
    /// <param name="confirm">
    /// Who asks Steam whether the answer is real. Left out: the launcher itself (linking Steam on this PC). The online
    /// accounts pass the answer to their server instead (<see cref="OnlineAccounts"/>).
    /// ⚠ STEAM CONFIRMS AN ANSWER ONLY ONCE, so whoever confirms it has to be the one who trusts it: a server would refuse
    /// an answer the launcher had already used up.
    /// </param>
    public static async Task<(SteamUser? User, string? Problem)> SignIn(Action<string> openBrowser, CancellationToken cancel,
        Func<Dictionary<string, string>, Task<(SteamUser? User, string? Problem)>>? confirm = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try { listener.Start(); }
        catch (SocketException e) { return (null, "The launcher could not wait for Steam's answer: " + e.Message); }
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var realm = $"http://127.0.0.1:{port}/";
            var returnTo = realm + "steam/" + secret;
            openBrowser(LoginUrl(returnTo, realm));

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            wait.CancelAfter(TimeSpan.FromMinutes(5));
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(wait.Token); }
                catch (OperationCanceledException)
                {
                    return (null, cancel.IsCancellationRequested ? null : "Steam didn't answer in 5 minutes. Try again.");
                }
                using (client)
                {
                    var (path, query) = await ReadRequest(client, wait.Token);
                    if (path != "/steam/" + secret) { await Reply(client, 404, "<p>Nothing here.</p>"); continue; }
                    var (user, problem) = confirm is null ? await Finish(query, returnTo)
                        : Checked(query, returnTo) is { } bad ? (null, bad) : await confirm(query);
                    await Reply(client, 200, Page(user, problem, login: confirm is not null));
                    return (user, problem);
                }
            }
        }
        finally { listener.Stop(); }
    }

    /// <summary>Check Steam's answer and, when Steam confirms it, find out who it is.</summary>
    public static async Task<(SteamUser? User, string? Problem)> Finish(Dictionary<string, string> q, string returnTo)
    {
        if (Checked(q, returnTo) is { } bad) return (null, bad);
        if (!await Confirmed(q))
            return (null, "Steam could not confirm the sign-in. Try again.");
        return (await Describe(ClaimedId().Match(q["openid.claimed_id"]).Groups[1].Value), null);
    }

    /// <summary>What is wrong with Steam's answer before anyone asks Steam about it, or null.</summary>
    static string? Checked(Dictionary<string, string> q, string returnTo)
    {
        string Q(string k) => q.GetValueOrDefault(k) ?? "";
        if (Q("openid.mode") == "cancel") return "The Steam sign-in was cancelled.";
        if (Q("openid.mode") != "id_res") return "That wasn't a Steam sign-in. Try again.";
        // ⚠ the answer has to be for THIS sign-in, from Steam, about one Steam account
        if (Q("openid.return_to") != returnTo || Q("openid.op_endpoint") != OpenIdEndpoint)
            return "That answer wasn't for this sign-in. Try again.";
        if (!ClaimedId().Match(Q("openid.claimed_id")).Success || Q("openid.identity") != Q("openid.claimed_id"))
            return "Steam's answer didn't name a Steam account. Try again.";
        return null;
    }

    /// <summary>Ask Steam itself whether the signed answer is real (OpenID check_authentication).</summary>
    static async Task<bool> Confirmed(Dictionary<string, string> q)
    {
        var form = q.Where(kv => kv.Key.StartsWith("openid.", StringComparison.Ordinal))
                    .Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Key == "openid.mode" ? "check_authentication" : kv.Value))
                    .ToList();
        try
        {
            using var r = await Http.PostAsync(OpenIdEndpoint, new FormUrlEncodedContent(form));
            if (!r.IsSuccessStatusCode) return false;
            var body = await r.Content.ReadAsStringAsync();
            return body.Split('\n').Any(l => l.Trim() == "is_valid:true");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { return false; }
    }

    /// <summary>
    /// The account's public name and picture (its profile page as XML; no key needed). When Steam won't say -- offline, a
    /// private profile -- the id and the link are enough.
    /// </summary>
    public static async Task<SteamUser> Describe(string id)
    {
        var link = "https://steamcommunity.com/profiles/" + id;
        try
        {
            var xml = await Http.GetStringAsync(link + "/?xml=1");
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 << 20 });
            var doc = XDocument.Load(reader);
            var root = doc.Root;
            if (root?.Element("steamID64")?.Value.Trim() != id) return new SteamUser(id, "", link, "");
            var name = (root.Element("steamID")?.Value ?? "").Trim();
            if (name.Length > 64) name = name[..64];
            name = new string([.. name.Where(c => !char.IsControl(c))]);
            var avatar = (root.Element("avatarFull")?.Value ?? "").Trim();
            return new SteamUser(id, name, link, SteamPicture(avatar) ? avatar : "");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or XmlException) { return new SteamUser(id, "", link, ""); }
    }

    /// <summary>Only ever a picture on Steam's own picture servers.</summary>
    static bool SteamPicture(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        (u.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".akamaihd.net", StringComparison.OrdinalIgnoreCase));

    /// <summary>The Steam picture's bytes, or null.</summary>
    public static async Task<byte[]?> Picture(SteamUser u)
    {
        if (!SteamPicture(u.Avatar)) return null;
        try { return await Http.GetByteArrayAsync(u.Avatar); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { return null; }
    }

    // ── the little web server that waits for the browser ──
    /// <summary>The request's path and its query, read from the first line (nothing else is needed).</summary>
    static async Task<(string Path, Dictionary<string, string> Query)> ReadRequest(TcpClient client, CancellationToken cancel)
    {
        var none = (Path: "", Query: new Dictionary<string, string>());
        try
        {
            using var slow = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            slow.CancelAfter(TimeSpan.FromSeconds(10));
            var s = client.GetStream();
            var buf = new byte[16 << 10];
            int have = 0;
            while (have < buf.Length)
            {
                int n = await s.ReadAsync(buf.AsMemory(have), slow.Token);
                if (n == 0) break;
                have += n;
                if (Encoding.ASCII.GetString(buf, 0, have).Contains("\r\n\r\n")) break;
            }
            var head = Encoding.ASCII.GetString(buf, 0, have);
            var first = head.Split("\r\n")[0].Split(' ');
            if (first.Length < 2 || first[0] != "GET") return none;
            var target = first[1];
            int qm = target.IndexOf('?');
            var path = qm < 0 ? target : target[..qm];
            var query = new Dictionary<string, string>(StringComparer.Ordinal);
            if (qm >= 0)
                foreach (var part in target[(qm + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = part.IndexOf('=');
                    var k = WebUtility.UrlDecode(eq < 0 ? part : part[..eq]);
                    var v = eq < 0 ? "" : WebUtility.UrlDecode(part[(eq + 1)..]);
                    query.TryAdd(k, v);
                }
            return (path, query);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { return none; }
    }

    static async Task Reply(TcpClient client, int status, string html)
    {
        try
        {
            var body = Encoding.UTF8.GetBytes(html);
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\n" +
                "Content-Type: text/html; charset=utf-8\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
            var s = client.GetStream();
            await s.WriteAsync(head);
            await s.WriteAsync(body);
            await s.FlushAsync();
        }
        catch (Exception e) when (e is IOException or SocketException) { }
    }

    /// <summary>What the browser tab shows when it is done: go back to the launcher. Nothing loaded from anywhere.</summary>
    static string Page(SteamUser? user, string? problem, bool login)
    {
        var text = user is not null
            ? $"{(login ? "You are signed in as" : "Steam is linked:")} <b>{WebUtility.HtmlEncode(user.Shown)}</b>. You can close this tab and go back to the launcher."
            : WebUtility.HtmlEncode(problem ?? "That did not work.") + " You can close this tab.";
        return "<!doctype html><html><head><meta charset=\"utf-8\"><title>Mini Ninjas Launcher</title></head>" +
               "<body style=\"background:#14161A;color:#E6E6E6;font:16px 'Segoe UI',sans-serif;display:flex;align-items:center;justify-content:center;height:90vh\">" +
               $"<div style=\"max-width:520px;text-align:center\"><h2 style=\"color:{(user is not null ? "#8BD968" : "#FF9A8A")}\">{(user is not null ? "Done" : login ? "Not signed in" : "Not linked")}</h2><p>{text}</p></div></body></html>";
    }
}
