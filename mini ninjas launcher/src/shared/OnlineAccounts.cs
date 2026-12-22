using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MiniNinjas.Launcher;

/// <summary>
/// The online accounts: the launcher service on Cloudflare (apps/cloud/worker.js, docs/hosting_plan.md).
/// </summary>
/// <remarks>
/// ⚠ EVERY CALL ANSWERS AT ONCE, from what the launcher last heard: the windows call these on their own thread. While
/// logged in, the launcher checks in once a minute (<c>GET /v1/me</c>) and raises <see cref="Changed"/> when something
/// is new. Only saving waits for the server (it has to say yes).
/// <para>
/// ⚠ THE NETWORK IS USED ONLY WHILE LOGGED IN, or when the player presses Sign in with Steam. A launcher that never logs
/// in never talks to the server.
/// </para>
/// <para>
/// ⚠ NO SECRETS IN THE LAUNCHER. Players sign in with Steam and the SERVER asks Steam whether the answer is real (it can
/// be asked only once, <see cref="SteamLink.SignIn"/>). The launcher keeps only its own session token, in its folder
/// (<see cref="FolderOf"/>). A developer's test players need the developer key there too (apps/cloud/deploy.py).
/// </para>
/// <para>
/// Step 3 of the plan: logging in, the profile and its picture. Step 4: friends, requests, blocks, who is here, likes and
/// the showcase. The check-in brings friends, requests and blocks with their profiles; another player's page (their
/// friends, likes, showcase) is asked for when it is shown and again at most once a minute. Doing something (asking,
/// accepting, blocking, liking) waits for the server, which answers with the new lists. Items and admins are step 5;
/// until then they are empty here.
/// </para>
/// </remarks>
public sealed partial class OnlineAccounts : IAccounts, IDisposable
{
    /// <summary>The logged-in account and its profile, as the server last said (<see cref="Json"/>: kept in me.json).</summary>
    /// <param name="Suggest">While there is no @name yet: one to start from.</param>
    sealed record Mine(AccountRow Account, ProfileRow Profile, string Json, string Suggest = "", string Code = "", bool Admin = false, bool Banned = false);

    /// <summary>Friends, requests to and from the player, and the players they blocked (account keys).</summary>
    sealed record Social(List<string> Friends, List<string> In, List<string> Out, List<string> Blocks)
    {
        public static readonly Social None = new([], [], [], []);
    }

    /// <summary>Another player's page as last asked for (<see cref="When"/>).</summary>
    sealed record Page(List<string> Friends, List<LikeRow> Likes, ShowcaseRow? Showcase, DateTime When, string Json);
    /// <summary>What an account owns and wears in multiplayer, as the server said (Json: to see a change).</summary>
    sealed record Things(List<OwnedRow> Items, Dictionary<string, string> Loadout, DateTime When, string Json)
    {
        public static readonly Things None = new([], [], DateTime.MinValue, "");
    }

    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,        // (each call has its own)
        MaxResponseContentBufferSize = 4 << 20,
        DefaultRequestHeaders = { { "User-Agent", "MiniNinjasLauncher/2.5" } },
    };

    [GeneratedRegex(@"^[a-z0-9]{10}$")]
    private static partial Regex KeyPattern();
    [GeneratedRegex(@"^([a-z0-9]{10})-(\d{1,9})$")]
    private static partial Regex PicturePattern();

    readonly string _base, _tokenFile, _meFile, _socialFile, _itemsFile, _pictures, _devKeyFile;
    readonly Timer _timer;
    readonly ConcurrentDictionary<string, Mine> _players = new();
    readonly ConcurrentDictionary<string, byte> _asking = new();
    readonly ConcurrentDictionary<string, Presence> _presence = new();
    readonly ConcurrentDictionary<string, Page> _pages = new();
    readonly ConcurrentDictionary<string, Things> _theirs = new();
    volatile Things _mine = Things.None;
    int _itemsStamp;
    public int ItemsStamp => Volatile.Read(ref _itemsStamp);
    volatile string? _token;
    volatile Mine? _me;
    volatile Social _social = Social.None;
    volatile string _socialJson = "";
    volatile List<LikeRow> _likes = [];
    volatile ShowcaseRow? _showcase;
    volatile bool _mineLoaded;
    int _checking;
    volatile bool _gone;

    /// <inheritdoc/>
    public event Action? Changed;

    /// <summary>Where an environment's login and pictures are kept on this PC.</summary>
    public static string FolderOf(AccountsEnv env) =>
        Path.Combine(Accounts.Folder, "online", env == AccountsEnv.Live ? "live" : "dev_online");

    public OnlineAccounts(string server, string folder)
    {
        _base = server.TrimEnd('/');
        Directory.CreateDirectory(folder);
        _tokenFile = Path.Combine(folder, "login.txt");
        _meFile = Path.Combine(folder, "me.json");
        _socialFile = Path.Combine(folder, "friends.json");
        _itemsFile = Path.Combine(folder, "items.json");
        _pictures = Path.Combine(folder, "pictures");
        _devKeyFile = Path.Combine(folder, "dev key.txt");
        // still logged in from last time? (shown at once from me.json; the check-in says whether it still holds)
        try
        {
            if (File.Exists(_tokenFile) && File.ReadAllText(_tokenFile).Trim() is { Length: 64 } t && t.All(char.IsAsciiHexDigitLower))
            {
                _token = t;
                if (File.Exists(_meFile)) _me = Read(JsonNode.Parse(File.ReadAllText(_meFile)));
                // friends as last heard, all away until the check-in says who is here
                if (File.Exists(_socialFile)) ApplySocial(JsonNode.Parse(File.ReadAllText(_socialFile)), stale: true);
                // items and the multiplayer outfit as last heard (the check-in brings them fresh)
                if (File.Exists(_itemsFile) && _me is { } m0) _mine = ThingsIn(JsonNode.Parse(File.ReadAllText(_itemsFile)), m0.Account.Key, mine: true);
            }
            else GamePass.Forget();         // (nobody is logged in here: the game's online servers go with the login)
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        _timer = new Timer(_ => CheckIn(), null, _token is null ? Timeout.Infinite : 0, 60_000);
    }

    public void Dispose()
    {
        _gone = true;
        _timer.Dispose();
    }

    // ── logging in ──────────────────────────────────────────────────────────────────────────
    public AccountRow? Me => _token is null ? null : _me?.Account;
    public bool PasswordLogin => false;

    public string? Create(string name, string password) => "Online, you sign in with Steam.";
    public string? Login(string name, string password) => "Online, you sign in with Steam.";

    public async Task<(bool Ok, string? Problem)> SignInWithSteam(Action<string> openBrowser, CancellationToken cancel)
    {
        var (user, problem) = await SteamLink.SignIn(openBrowser, cancel, async answer =>
        {
            var openid = new JsonObject();
            foreach (var (k, v) in answer)
                if (k.StartsWith("openid.", StringComparison.Ordinal)) openid[k] = v;
            if (await Task.Run(() => Enter(Call("POST", "/v1/login/steam", new JsonObject { ["params"] = openid, ["agreed"] = Agreed }, seconds: 30))) is { } words)
                return (null, words);
            var me = _me!.Profile;
            return (me.Steam ?? new SteamUser("", me.Display, "", ""), null);
        });
        return (user is not null, problem);
    }

    public bool CanTestLogin => File.Exists(_devKeyFile);

    public string? LoginTest(string name, bool firstSteam = false)
    {
        string key;
        try { key = File.ReadAllText(_devKeyFile).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "The developer key could not be read: " + e.Message; }
        return Enter(Call("POST", "/v1/login/test", new JsonObject { ["key"] = key, ["name"] = name.Trim(), ["firstSteam"] = firstSteam, ["agreed"] = Agreed }));
    }

    // ── the user agreement (the author 2026-12-14: "make sure you need too agree with user agreement before being able too
    // create account"): the server refuses a sign-in without the version it has now ticked ──
    (int Version, string Text)? _agreement;

    public int Agreed { get; set; }

    public (int Version, string Text)? Agreement()
    {
        if (_agreement is { } known) return known;
        var (status, body) = Call("GET", "/v1/agreement");
        if (status != 200 || body?["version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || S(body["text"]) is not { Length: > 0 } text)
            return null;
        return _agreement = (version, text);
    }

    public bool NeedsSetup => Me is { Name.Length: 0 };
    public string SuggestedHandle => _me?.Suggest ?? "";

    public string? FinishSetup(string handle, string display, string about, string country, byte[]? picture = null, bool dropPicture = false, string? banner = null)
    {
        if (Me is null) return "Log in first.";
        if (!NeedsSetup) return "Your @name is picked already.";
        handle = handle.Trim();
        if (handle.StartsWith('@')) handle = handle[1..];
        if (Profiles.HandleProblem(handle) is { } bad) return bad;
        return Send("POST", "/v1/me/setup", handle, display, about, country, picture, dropPicture, banner);
    }

    public void Logout()
    {
        var token = _token;
        Forget();
        // the server forgets the token too (in the background: logging out never waits for the internet)
        if (token is not null) ThreadPool.QueueUserWorkItem(_ => Call("POST", "/v1/logout", token: token, seconds: 10));
    }

    /// <summary>
    /// The server's answer to a login: keep the token and the profile, and fetch the picture (so the welcome shows the
    /// Steam picture at once). Null when it worked. ⚠ Waits on the network: never on the window's thread.
    /// </summary>
    string? Enter((int Status, JsonNode? Body) answer)
    {
        var (status, body) = answer;
        if (status != 200) return Words(status, body);
        var token = S(body?["token"]);
        if (token.Length != 64 || Read(body) is not { } m) return "The accounts server's answer didn't make sense. Try again.";
        var old = _token;
        Keep(m);
        _goneWhy = null;    // (a new login: an old "banned" or "off" is over)
        _closed = false;
        _token = token;
        try { File.WriteAllText(_tokenFile, token); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _timer.Change(60_000, 60_000);
        if (old is not null && old != token) ThreadPool.QueueUserWorkItem(_ => Call("POST", "/v1/logout", token: old, seconds: 10));
        if (m.Profile.Picture.Length > 0 && !File.Exists(Path.Combine(_pictures, m.Profile.Picture + ".img"))) Download(m.Profile.Picture, token);
        _mineLoaded = false;
        CheckIn();          // friends, requests, likes: there when the window shows the player logged in
        return null;
    }

    void Forget()
    {
        _token = null;
        GamePass.Forget();
        _passAgain = DateTime.MinValue;
        _me = null;
        _players.Clear();
        _presence.Clear();
        _pages.Clear();
        _social = Social.None;
        _socialJson = "";
        _likes = [];
        _showcase = null;
        _mine = Things.None;
        _theirs.Clear();
        _mineLoaded = false;
        try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
        try { File.Delete(_tokenFile); File.Delete(_meFile); File.Delete(_socialFile); File.Delete(_itemsFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void Keep(Mine m)
    {
        _me = m;
        try { File.WriteAllText(_meFile, m.Json); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Once a minute while logged in: "I'm here" (and whether the game runs). Back: is the login still good, the profile,
    /// and friends / requests / blocks. The first time, also this player's likes and showcase.
    /// </summary>
    void CheckIn()
    {
        var token = _token;
        if (token is null || _gone || Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            _asking.Clear();        // (a picture or player that failed is asked again)
            var (status, body) = Call("POST", "/v1/checkin", new JsonObject { ["playing"] = Playing() }, token);
            if (_token != token || _gone) return;
            if (status == 401) { _goneWhy = null; Forget(); Changed?.Invoke(); return; }
            // banned by an admin: logged out, with the server's words
            if (status == 403 && body?["banned"] is JsonValue bv && bv.TryGetValue<bool>(out var banned) && banned)
            {
                _goneWhy = Words(status, body);
                Forget();
                Changed?.Invoke();
                return;
            }
            // turned off by an admin: the login waits (said once; again when it is back on)
            bool closed = status == 503 && body?["closed"] is JsonValue cv && cv.TryGetValue<bool>(out var c) && c;
            if (closed != _closed && (closed || status == 200)) { _closed = closed; Changed?.Invoke(); }
            if (status != 200) return;      // (no answer: offline. Keep what there is.)
            bool changed = false;
            if (Read(body) is { } m && m.Json != _me?.Json) { Keep(m); changed = true; }
            if (ApplySocial(body?["social"])) changed = true;
            if (ApplyMine(body)) changed = true;
            if (!_mineLoaded && !NeedsSetup && LoadMine(token)) changed = true;
            if (changed) Changed?.Invoke();
            KeepPass(token);
        }
        finally { Volatile.Write(ref _checking, 0); }
    }

    DateTime _passAgain = DateTime.MinValue;

    /// <summary>
    /// What the game needs for the online servers on its Servers page (<see cref="GamePass"/>): a new one every 12 hours,
    /// while logged in. Never the login itself.
    /// </summary>
    void KeepPass(string token)
    {
        if (DateTime.UtcNow < _passAgain || NeedsSetup) return;
        // the one from before the launcher was closed is still good
        if (GamePass.Read() is { } have && have.Service == _base && DateTime.UtcNow - File.GetLastWriteTimeUtc(GamePass.File) < TimeSpan.FromHours(11))
        {
            _passAgain = DateTime.UtcNow.AddHours(1);
            return;
        }
        var (status, body) = Call("POST", "/v1/game/pass", new JsonObject(), token);
        // (404: the service doesn't have game servers yet)
        _passAgain = DateTime.UtcNow + (status == 200 ? TimeSpan.FromHours(12) : status == 404 ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(5));
        if (status != 200 || _token != token) return;
        GamePass.Write(_base, S(body?["pass"]));
        if (_token != token) GamePass.Forget();     // (logged out just now)
    }

    /// <summary>Is a Mini Ninjas running? (Only its name is looked at, as on the profile page.)</summary>
    static bool Playing()
    {
        try
        {
            var ps = System.Diagnostics.Process.GetProcessesByName("ninja");
            foreach (var x in ps) x.Dispose();
            return ps.Length > 0;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Friends, requests and blocks as the server sent them. True when something is new.</summary>
    /// <param name="stale">From friends.json at start: nobody is shown as here until the check-in says so.</param>
    bool ApplySocial(JsonNode? n, bool stale = false)
    {
        if (n is not JsonObject o) return false;
        var json = o.ToJsonString();
        if (json == _socialJson) return false;
        List<string> Keys(string name, bool withPresence)
        {
            var list = new List<string>();
            if (o[name] is not JsonArray all) return list;
            foreach (var x in all)
            {
                if (Read(x) is not { } m) continue;
                var key = m.Account.Key;
                _players[key] = m;
                list.Add(key);
                if (withPresence && PresenceIn(x?["presence"]) is { } pr) _presence[key] = stale ? pr with { Online = false, Playing = false } : pr;
            }
            return list;
        }
        _social = new Social(Keys("friends", true), Keys("requestsIn", false), Keys("requestsOut", false), Keys("blocks", false));
        _socialJson = json;
        if (!stale)
            try { File.WriteAllText(_socialFile, json); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return true;
    }

    /// <summary>After an action (ask, accept, block, ...): the server's answer has the new lists. Null when it worked.</summary>
    string? Act(string path, string key)
    {
        if (Me is null || _token is not { } token) return "Log in first.";
        var (status, body) = Call("POST", path, new JsonObject { ["key"] = key }, token);
        if (status != 200) return Words(status, body);
        ApplySocial(body?["social"]);
        _pages.TryRemove(key, out _);       // (their page is asked for again)
        return null;
    }

    /// <summary>This player's own likes and showcase (their page). True when it worked.</summary>
    bool LoadMine(string token)
    {
        if (Me is not { } me) return false;
        var (status, body) = Call("GET", "/v1/players/" + me.Key, token: token);
        if (status != 200 || _token != token) return false;
        _likes = LikesIn(body?["likes"], me.Key);
        _showcase = ShowcaseIn(body?["showcase"], me.Key);
        _mineLoaded = true;
        return true;
    }

    // ── the profile ─────────────────────────────────────────────────────────────────────────
    public ProfileRow? MyProfile => Me is null ? null : _me?.Profile;

    /// <summary>The picture's file on this PC; null while it is being fetched (<see cref="Changed"/> says when it is here).</summary>
    public string? PictureFile(ProfileRow p)
    {
        if (p.Picture.Length == 0 || !PicturePattern().IsMatch(p.Picture)) return null;
        var f = Path.Combine(_pictures, p.Picture + ".img");
        if (File.Exists(f)) return f;
        Fetch(p.Picture);
        return null;
    }

    public string? WaitForPicture(ProfileRow p)
    {
        if (p.Picture.Length == 0 || !PicturePattern().IsMatch(p.Picture)) return null;
        var f = Path.Combine(_pictures, p.Picture + ".img");
        return File.Exists(f) || _token is { } token && Download(p.Picture, token) ? f : null;
    }

    void Fetch(string name)
    {
        var token = _token;
        if (token is null || !PicturePattern().IsMatch(name) || !_asking.TryAdd("picture|" + name, 0)) return;
        ThreadPool.QueueUserWorkItem(_ => { if (Download(name, token) && !_gone) Changed?.Invoke(); });
    }

    /// <summary>Fetch a picture and keep it here. True when it is here now.</summary>
    bool Download(string name, string token)
    {
        var m = PicturePattern().Match(name);
        if (!m.Success) return false;
        var (status, body) = Call("GET", $"/v1/pictures/{m.Groups[1].Value}/{m.Groups[2].Value}", token: token, seconds: 20);
        if (status != 200) return false;
        try
        {
            var bytes = Convert.FromBase64String(S(body?["data"]));
            if (bytes.Length == 0 || !Small(bytes)) return false;
            Directory.CreateDirectory(_pictures);
            File.WriteAllBytes(Path.Combine(_pictures, name + ".img"), bytes);
            Tidy(name);
            return true;
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// A PNG or JPEG of at most 2048 x 2048, by its header. ⚠ Another player's picture is never opened unchecked: a file of
    /// a few KB can say it is 30000 pixels wide, and opening it would take gigabytes (the launcher makes 256 x 256 ones).
    /// </summary>
    static bool Small(byte[] b)
    {
        const int Max = 2048;
        int W(int at) => b[at] << 8 | b[at + 1];
        if (b.Length > 24 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G')      // the size is in the first chunk, IHDR
            return b[12] == 'I' && b[16] == 0 && b[17] == 0 && b[20] == 0 && b[21] == 0 && W(18) is > 0 and <= Max && W(22) is > 0 and <= Max;
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8) return false;
        for (int i = 2; i + 9 < b.Length && b[i] == 0xFF;)                                    // JPEG: marker by marker to the frame
        {
            if (b[i + 1] == 0xFF) { i++; continue; }
            if (b[i + 1] is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC) return W(i + 5) is > 0 and <= Max && W(i + 7) is > 0 and <= Max;
            i += 2 + W(i + 2);
        }
        return false;
    }

    /// <summary>A player's older pictures go once the new one is here.</summary>
    void Tidy(string name)
    {
        try
        {
            var key = name[..name.IndexOf('-')];
            foreach (var f in Directory.GetFiles(_pictures, key + "-*.img"))
                if (Path.GetFileName(f) != name + ".img") File.Delete(f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public string? SaveProfile(string display, string about, string country, byte[]? picture = null, bool dropPicture = false, string? banner = null) =>
        Send("PUT", "/v1/me/profile", null, display, about, country, picture, dropPicture, banner);

    /// <summary>Keep the profile (and, the first time, the @name <paramref name="handle"/>). Null when it worked.</summary>
    string? Send(string method, string path, string? handle, string display, string about, string country, byte[]? picture, bool dropPicture, string? banner)
    {
        if (MyProfile is not { } p || _token is not { } token) return "Log in first.";
        // the same rules as on this PC, so the answer comes at once; the server checks them again
        display = display.Trim();
        about = about.Replace("\r\n", "\n").Trim();
        if (Profiles.DisplayProblem(display) is { } bad) return bad;
        if (Profiles.AboutProblem(about) is { } bad2) return bad2;
        if (country.Length > 0 && Profiles.CountryName(country).Length == 0) return "Pick a country from the list.";
        banner ??= p.Banner ?? "";
        if (banner.Length > 0 && (Path.GetFileName(banner) != banner || banner.StartsWith('.'))) return "Pick a banner from the list.";

        var body = new JsonObject { ["display"] = display, ["about"] = about, ["country"] = country, ["banner"] = banner };
        if (handle is not null) body["handle"] = handle;
        if (picture is not null) body["picture"] = new JsonObject { ["type"] = "image/png", ["data"] = Convert.ToBase64String(picture) };
        else if (dropPicture) body["picture"] = null;
        var (status, answer) = Call(method, path, body, token, picture is null ? 15 : 30);
        if (status != 200 || Read(answer) is not { } m) return Words(status, answer);
        if (picture is not null && m.Profile.Picture.Length > 0)
        {
            // the new picture is here already: no need to fetch it back
            try
            {
                Directory.CreateDirectory(_pictures);
                File.WriteAllBytes(Path.Combine(_pictures, m.Profile.Picture + ".img"), picture);
                Tidy(m.Profile.Picture);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Keep(m);
        return null;
    }

    /// <summary>Online, the Steam account is how the player signs in: it is always the linked one.</summary>
    public string? SetSteam(SteamUser? user) =>
        MyProfile is not { } p ? "Log in first."
        : user is not null && user.Id == p.Steam?.Id ? null
        : "Online, the Steam account you sign in with is the linked one.";

    public void SetSpeedrun(SpeedrunUser? user)
    {
        if (_token is not { } token) return;
        JsonNode? sr = user is null ? null : new JsonObject { ["id"] = user.Id, ["name"] = user.Name, ["link"] = user.Link };
        var (status, answer) = Call("PUT", "/v1/me/speedrun", new JsonObject { ["speedrun"] = sr }, token);
        if (status == 200 && Read(answer) is { } m) Keep(m);
    }

    // ── other players ───────────────────────────────────────────────────────────────────────
    public AccountRow? AccountOf(string key) => Player(key)?.Account;
    public ProfileRow? ProfileOf(string key) => Player(key)?.Profile;

    /// <summary>A player as last heard; the first time, null while it is asked (<see cref="Changed"/> says when it is here).</summary>
    Mine? Player(string key)
    {
        if (_me is { } me && me.Account.Key == key) return me;
        if (_players.TryGetValue(key, out var known)) return known;
        PageOf(key);
        return null;
    }

    /// <summary>
    /// Another player's page (their friends, likes, showcase), as last asked for; asked again when it is older than a
    /// minute. Null the first time, while it is asked (<see cref="Changed"/> says when it is here). ⚠ A player who
    /// blocked this one never arrives (the server says there is no such player).
    /// </summary>
    Page? PageOf(string key)
    {
        _pages.TryGetValue(key, out var page);
        var token = _token;
        if ((page is null || DateTime.UtcNow - page.When > TimeSpan.FromMinutes(1)) && token is not null && KeyPattern().IsMatch(key)
            && _asking.TryAdd("page|" + key, 0))
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var (status, body) = Call("GET", "/v1/players/" + key, token: token);
                if (status != 200 || _gone || _token != token || Read(body) is not { } m) return;
                var friends = new List<string>();
                foreach (var x in body?["friends"] as JsonArray ?? [])
                    if (Read(x) is { } f) { _players.TryAdd(f.Account.Key, f); friends.Add(f.Account.Key); }
                var json = body!.ToJsonString();
                var old = _pages.TryGetValue(key, out var was) ? was.Json : null;
                _pages[key] = new Page(friends, LikesIn(body["likes"], key), ShowcaseIn(body["showcase"], key), DateTime.UtcNow, json);
                _players[key] = m;
                if (PresenceIn(body["presence"]) is { } pr) _presence[key] = pr;
                if (json != old) Changed?.Invoke();
            });
        return page;
    }

    // ── friends ─────────────────────────────────────────────────────────────────────────────
    public string FriendCode(string key) => _me is { } m && m.Account.Key == key ? m.Code : "";

    /// <summary>Players a search matches (asks the server: the Find button).</summary>
    public List<ProfileRow> FindPlayers(string text, int max = 8)
    {
        if (Me is null || _token is not { } token || text.Trim().Length == 0) return [];
        var (status, body) = Call("GET", "/v1/find?q=" + Uri.EscapeDataString(text.Trim()), token: token);
        if (status != 200) return [];
        var found = new List<ProfileRow>();
        foreach (var x in body?["players"] as JsonArray ?? [])
            if (Read(x) is { } m && found.Count < max) { _players[m.Account.Key] = m; found.Add(m.Profile); }
        return found;
    }

    public Relation RelationTo(string key)
    {
        if (Me is not { } me || key == me.Key) return Relation.None;
        var s = _social;
        return s.Blocks.Contains(key) ? Relation.Blocked
            : s.Friends.Contains(key) ? Relation.Friends
            : s.Out.Contains(key) ? Relation.Sent
            : s.In.Contains(key) ? Relation.Received
            : Relation.None;
    }

    public string? AskFriend(string key) => Act("/v1/friends/ask", key);
    public bool Accept(string key) => Act("/v1/friends/accept", key) is null;
    public void RemoveFriend(string key) => Act("/v1/friends/remove", key);
    public void Block(string key) => Act("/v1/blocks/add", key);
    public void Unblock(string key) => Act("/v1/blocks/remove", key);

    /// <summary>
    /// Whether <paramref name="who"/> blocked <paramref name="whom"/>. Only this player's own blocks are known here: a
    /// player who blocked this one is kept away by the server instead (they are never sent).
    /// </summary>
    public bool HasBlocked(string who, string whom) => Me is { } me && who == me.Key && _social.Blocks.Contains(whom);

    public List<string> FriendsOf(string key) =>
        Me is { } me && key == me.Key ? [.. _social.Friends] : PageOf(key) is { } p ? [.. p.Friends] : [];
    public List<string> RequestsToMe() => [.. _social.In];
    public List<string> RequestsFromMe() => [.. _social.Out];
    public List<string> MyBlocks() => [.. _social.Blocks];

    /// <summary>Here or away: only friends' (the server tells nobody else). Anyone else's is <see cref="Presence.Hidden"/>.</summary>
    public Presence PresenceOf(string key, bool playing = false) =>
        Me is { } a && a.Key == key ? new Presence(true, playing, DateTime.UtcNow)
        : _presence.TryGetValue(key, out var p) ? p
        : new Presence(false, false, null, Hidden: true);

    /// <summary>The launcher closes, or the accounts are switched: away from now (waits 3 seconds at most).</summary>
    public void MarkSeen()
    {
        if (_token is { } token) Call("POST", "/v1/offline", token: token, seconds: 3);
    }

    // ── the showcase ────────────────────────────────────────────────────────────────────────
    /// <summary>Keep what others see of this player's achievements (sent in the background, only when it changed).</summary>
    public void KeepShowcase(int earned, int total, List<string> shown)
    {
        if (Me is not { } me || NeedsSetup || _token is not { } token) return;
        if (_showcase is { } old && old.Earned == earned && old.Total == total && old.Shown.SequenceEqual(shown)) return;
        var keep = new ShowcaseRow(me.Key, earned, total, [.. shown], DateTime.UtcNow);
        _showcase = keep;
        ThreadPool.QueueUserWorkItem(_ =>
            Call("PUT", "/v1/me/showcase", new JsonObject { ["earned"] = earned, ["total"] = total, ["shown"] = new JsonArray([.. keep.Shown.Select(x => (JsonNode)x)]) }, token));
    }

    public ShowcaseRow? ShowcaseOf(string key) => Me is { } me && key == me.Key ? _showcase : PageOf(key)?.Showcase;

    // ── likes ───────────────────────────────────────────────────────────────────────────────
    public bool Liked(string id) => _likes.Any(l => l.Id == id);
    public List<LikeRow> MyLikes() => [.. _likes];
    public List<LikeRow> LikesOf(string account) => Me is { } me && account == me.Key ? [.. _likes] : PageOf(account) is { } p ? [.. p.Likes] : [];

    /// <summary>Like (or stop liking) a GameBanana mod. Waits for the server; false when it couldn't be reached.</summary>
    public bool Like(string id, bool like, string name = "", string author = "", string category = "", string url = "", string thumb = "")
    {
        if (Me is not { } me || _token is not { } token || id.Length == 0 || id.Length > 40 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        var (status, body) = like
            ? Call("PUT", "/v1/likes/" + id, new JsonObject { ["name"] = name, ["author"] = author, ["category"] = category, ["url"] = url, ["thumb"] = thumb }, token)
            : Call("DELETE", "/v1/likes/" + id, token: token);
        if (status != 200) return false;
        _likes = LikesIn(body?["likes"], me.Key);
        return true;
    }

    // ── admins (the author 2026-12-14: "make @Miamo a mod"; Live's first one by hand: apps/cloud/admin.py) ──
    public bool IsAdmin(string key) => Player(key)?.Admin == true;
    public bool AmAdmin => _token is not null && _me?.Admin == true;
    public string? MakeAdmin(string key) => SetAdmin(key, true);
    public string? RemoveAdmin(string key) => SetAdmin(key, false);

    /// <summary>The server decides (only an admin may, never the last one); then the player as it is now.</summary>
    string? SetAdmin(string key, bool admin)
    {
        if (Me is not { } me || _token is not { } token) return "Log in first.";
        var (status, body) = Call("POST", admin ? "/v1/admins/add" : "/v1/admins/remove", new JsonObject { ["key"] = key }, token);
        if (status != 200) return Words(status, body);
        if (key == me.Key)
        {
            var (s2, mine) = Call("GET", "/v1/me", token: token);
            if (s2 == 200 && _token == token && Read(mine) is { } m) Keep(m);
        }
        else if (_players.TryGetValue(key, out var known)) _players[key] = known with { Admin = admin };
        _pages.TryRemove(key, out _);       // (their page is asked for again)
        return null;
    }

    // ── items (step 5; the author 2026-12-14: "make sure items are stored on the server") ──
    // Mine come with each check-in (and items.json for the start); another player's are asked for when shown, again at most
    // once a minute. Giving, taking and the outfit go to the server, which decides (only an admin gives; only owned things
    // are worn).

    public bool Owns(string account, string item) => ThingsOf(account).Items.Any(o => o.Item == item);

    public List<OwnedRow> ItemsOf(string account) => [.. ThingsOf(account).Items];

    public Dictionary<string, string> LoadoutOf(string account) => new(ThingsOf(account).Loadout);

    Things ThingsOf(string account)
    {
        if (_me is { } me && me.Account.Key == account) return _mine;
        _theirs.TryGetValue(account, out var t);
        var token = _token;
        if ((t is null || DateTime.UtcNow - t.When > TimeSpan.FromMinutes(1)) && token is not null && KeyPattern().IsMatch(account)
            && _asking.TryAdd("items|" + account, 0))
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var (status, body) = Call("GET", "/v1/items/" + account, token: token);
                if (status != 200 || _gone || _token != token) return;
                var got = ThingsIn(body, account, mine: false);
                var old = _theirs.TryGetValue(account, out var was) ? was.Json : null;
                _theirs[account] = got;
                if (got.Json != old) { Interlocked.Increment(ref _itemsStamp); Changed?.Invoke(); }
            });
        return t ?? Things.None;
    }

    /// <summary>My items and outfit from the server (a check-in, a gift to myself): kept, and in items.json. True when they changed.</summary>
    bool ApplyMine(JsonNode? body)
    {
        if (body?["items"] is not JsonArray || _me is not { } me) return false;
        var got = ThingsIn(body, me.Account.Key, mine: true);
        if (got.Json == _mine.Json) return false;
        _mine = got;
        Interlocked.Increment(ref _itemsStamp);
        try { File.WriteAllText(_itemsFile, got.Json); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return true;
    }

    public string? Give(string to, string item) => ItemAction("give", to, item);
    public string? Take(string from, string item) => ItemAction("take", from, item);

    string? ItemAction(string what, string key, string item)
    {
        if (Me is not { } me || _token is not { } token) return "Log in first.";
        var (status, body) = Call("POST", "/v1/items/" + what, new JsonObject { ["key"] = key, ["item"] = item }, token);
        if (status != 200) return Words(status, body);
        if (key == me.Key) ApplyMine(body);
        else _theirs[key] = ThingsIn(body, key, mine: false);
        return null;
    }

    public void SeeItem(string item)
    {
        var mine = _mine;
        if (_token is not { } token || !mine.Items.Any(o => o.Item == item && !o.Seen)) return;
        // (Json "": changed here, so the next word from the server counts even if it says the same as before)
        _mine = mine with { Items = [.. mine.Items.Select(o => o.Item == item ? o with { Seen = true } : o)], Json = "" };
        ThreadPool.QueueUserWorkItem(_ => Call("POST", "/v1/items/seen", new JsonObject { ["item"] = item }, token));
    }

    public int NewItems() => _token is null ? 0 : _mine.Items.Count(o => !o.Seen);

    /// <summary>What the player wears in multiplayer, sent when it changed (the server refuses anything not owned, and the
    /// next check-in brings back what it kept).</summary>
    public void KeepLoadout(Dictionary<string, string> worn)
    {
        var mine = _mine;
        if (_token is not { } token || mine.Loadout.Count == worn.Count && !mine.Loadout.Except(worn).Any()) return;
        _mine = mine with { Loadout = new(worn), Json = "" };
        var send = new JsonObject();
        foreach (var (part, id) in worn) send[part] = id;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            // refused (not owned any more): ask again at once, which brings back what the server kept
            if (Call("PUT", "/v1/me/loadout", new JsonObject { ["worn"] = send }, token).Status is 400 or 403) CheckIn();
        });
    }

    /// <summary>{"items": [...], "loadout": {...}} as the server sends them. Only the owner sees NEW.</summary>
    static Things ThingsIn(JsonNode? n, string account, bool mine)
    {
        var items = new List<OwnedRow>();
        foreach (var x in n?["items"] as JsonArray ?? [])
        {
            var item = S(x?["item"]);
            if (item.Length == 0) continue;
            bool seen = !mine || x?["seen"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
            items.Add(new OwnedRow(account + "|" + item, account, item, S(x?["by"]), D(x?["given"]), seen));
        }
        var loadout = new Dictionary<string, string>();
        if (n?["loadout"] is JsonObject lo)
            foreach (var (part, id) in lo)
                if (S(id) is { Length: > 0 } v) loadout[part] = v;
        var json = new JsonObject { ["items"] = n?["items"]?.DeepClone() ?? new JsonArray(), ["loadout"] = n?["loadout"]?.DeepClone() ?? new JsonObject() }.ToJsonString();
        return new Things(items, loadout, DateTime.UtcNow, json);
    }

    // ── bans and the server switch (admins; the author 2026-12-14: "we need a ban button that bans a user. all admins should
    // also have a setting too turn on and off the server") ──
    volatile bool _closed;
    volatile string? _goneWhy;
    public bool ServerClosed => _closed && _token is not null;
    public string? GoneWhy => _token is null ? _goneWhy : null;

    public bool IsBanned(string key) => Player(key)?.Banned == true;
    public string? Ban(string key) => BanAction("ban", key);
    public string? Unban(string key) => BanAction("unban", key);

    string? BanAction(string what, string key)
    {
        if (Me is null || _token is not { } token) return "Log in first.";
        var (status, body) = Call("POST", "/v1/admin/" + what, new JsonObject { ["key"] = key }, token);
        if (status != 200) return Words(status, body);
        if (_players.TryGetValue(key, out var known)) _players[key] = known with { Banned = what == "ban" };
        _pages.TryRemove(key, out _);
        _theirs.TryRemove(key, out _);
        return null;
    }

    public ServerInfo? ServerState()
    {
        if (Me is null || _token is not { } token) return null;
        var (status, body) = Call("GET", "/v1/admin/server", token: token);
        if (status != 200) return null;
        var bans = new List<BanRow>();
        foreach (var x in body?["bans"] as JsonArray ?? [])
            if (Read(x) is { } m)
            {
                _players[m.Account.Key] = m;
                bans.Add(new BanRow(m.Account.Key, m.Account.Name, m.Profile.Display, S(x?["byName"]) is { Length: > 0 } by ? by : S(x?["by"]), D(x?["when"])));
            }
        return new ServerInfo(body?["open"] is not JsonValue o || !o.TryGetValue<bool>(out var open) || open, bans);
    }

    public string? SetServerOpen(bool open)
    {
        if (Me is null || _token is not { } token) return "Log in first.";
        var (status, body) = Call("PUT", "/v1/admin/server", new JsonObject { ["open"] = open }, token);
        return status == 200 ? null : Words(status, body);
    }

    public (PlayersPage? Page, string? Problem) AllPlayers(string letter = "", string search = "", string? after = null)
    {
        if (Me is null || _token is not { } token) return (null, "Log in first.");
        var ask = search.Trim().Length > 0 ? "q=" + Uri.EscapeDataString(search.Trim()) : "letter=" + Uri.EscapeDataString(letter);
        if (after is not null) ask += "&after=" + Uri.EscapeDataString(after);
        var (status, body) = Call("GET", "/v1/admin/players?" + ask, token: token, seconds: 15);
        if (status == 404) return (null, "The accounts server doesn't have the list of players yet. It comes with the server's next update.");
        if (status != 200 || body?["players"] is not JsonArray players) return (null, Words(status, body));
        int I(string k) => body[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
        var rows = new List<PlayerRow>();
        foreach (var x in players)
            if (Read(x) is { } m)
            {
                if (m.Account.Name.Length > 0) _players[m.Account.Key] = m;      // (so a click opens their page at once)
                rows.Add(new PlayerRow(m.Account, m.Profile, m.Admin, m.Banned));
            }
        var letters = new Dictionary<string, int>();
        if (body["letters"] is JsonObject o)
            foreach (var (k, v) in o) if (v is JsonValue n && n.TryGetValue<int>(out var i)) letters[k] = i;
        return (new PlayersPage(rows, S(body["next"]) is { Length: > 0 } next ? next : null, I("total"), I("all"), letters), null);
    }

    // ── the online game servers (admins; the author 2026-12-16) ──
    static GameServerRow ServerIn(JsonNode? x)
    {
        int I(string k) => x?[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
        return new GameServerRow(S(x?["id"]), S(x?["name"]), S(x?["access"]) == "everyone", S(x?["level"]),
            S(x?["wantLevel"]) is { Length: > 0 } want ? want : S(x?["level"]), I("players"), I("max"),
            x?["up"] is JsonValue u && u.TryGetValue<bool>(out var up) && up, D(x?["beat"]));
    }

    public (List<GameServerRow>? Servers, string? Problem) GameServers()
    {
        if (Me is null || _token is not { } token) return (null, "Log in first.");
        var (status, body) = Call("GET", "/v1/admin/game-servers", token: token);
        if (status == 404) return ([], null);       // (the service doesn't have them yet)
        if (status != 200 || body?["servers"] is not JsonArray all) return (null, Words(status, body));
        return ([.. all.Select(ServerIn).Where(s => s.Id.Length > 0)], null);
    }

    public (GameServerRow? Server, string? Problem) ChangeGameServer(string id, bool? everyone = null, string? level = null)
    {
        if (Me is null || _token is not { } token) return (null, "Log in first.");
        var b = new JsonObject();
        if (everyone is { } e) b["access"] = e ? "everyone" : "admins";
        if (level is not null) b["level"] = level;
        var (status, body) = Call("PUT", "/v1/admin/game-servers/" + id, b, token);
        return status == 200 && body?["server"] is { } s ? (ServerIn(s), null) : (null, Words(status, body));
    }

    // ── deleting the account (the author 2026-12-14: "let players delete their profile") ──
    public bool CanDeleteAccount => true;

    public string? DeleteAccount()
    {
        if (Me is null || _token is not { } token) return "Log in first.";
        var (status, body) = Call("POST", "/v1/me/delete", new JsonObject { ["confirm"] = "delete" }, token, seconds: 20);
        if (status != 200) return Words(status, body);
        Forget();
        // (the pictures kept on this PC too)
        try { if (Directory.Exists(_pictures)) Directory.Delete(_pictures, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    // ── talking to the server ───────────────────────────────────────────────────────────────
    /// <summary>One request. Status 0: the server couldn't be reached (offline, or it took longer than <paramref name="seconds"/>).</summary>
    (int Status, JsonNode? Body) Call(string method, string path, JsonNode? body = null, string? token = null, int seconds = 10)
    {
        try
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), _base + path);
            if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            using var r = Http.Send(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            using var reader = new StreamReader(r.Content.ReadAsStream(cts.Token), Encoding.UTF8);
            var text = reader.ReadToEnd();
            JsonNode? node = null;
            try { node = JsonNode.Parse(text); } catch (JsonException) { }
            return ((int)r.StatusCode, node);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { return (0, null); }
    }

    /// <summary>The server's words for a problem, or ours when it gave none.</summary>
    static string Words(int status, JsonNode? body) =>
        S(body?["error"]) is { Length: > 0 } w ? w
        : status == 0 ? "Couldn't reach the accounts server. Check the internet and try again."
        : $"The accounts server had a problem ({status}). Try again in a moment.";

    /// <summary>{account, profile} as the server sends them, or null when it doesn't make sense.</summary>
    static Mine? Read(JsonNode? n)
    {
        try
        {
            if (n?["account"] is not JsonObject a || n["profile"] is not JsonObject p) return null;
            var key = S(a["key"]);
            if (!KeyPattern().IsMatch(key) || S(p["key"]) != key) return null;
            var account = new AccountRow(key, S(a["name"]), "", "", 0, D(a["made"]), D(a["lastLogin"]));
            int pic = p["picture"] is JsonValue pv && pv.TryGetValue<int>(out var i) ? i : 0;
            var profile = new ProfileRow(key, S(p["display"]), S(p["about"]), S(p["country"]), pic > 0 ? $"{key}-{pic}" : "",
                Speedrun(p["speedrun"]), D(p["changed"]), S(p["banner"]), Steam(p["steam"]));
            var json = new JsonObject { ["account"] = a.DeepClone(), ["profile"] = p.DeepClone() }.ToJsonString();
            return new Mine(account, profile, json, S(a["suggest"]), S(a["code"]), a["admin"] is JsonValue av && av.TryGetValue<bool>(out var ad) && ad,
                a["banned"] is JsonValue bv && bv.TryGetValue<bool>(out var bn) && bn);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException) { return null; }
    }

    static Presence? PresenceIn(JsonNode? n) =>
        n is JsonObject o ? new Presence(o["online"] is JsonValue on && on.TryGetValue<bool>(out var x) && x,
                                         o["playing"] is JsonValue pl && pl.TryGetValue<bool>(out var y) && y,
                                         S(o["lastSeen"]).Length > 0 ? D(o["lastSeen"]) : null)
                          : null;

    static List<LikeRow> LikesIn(JsonNode? n, string account)
    {
        var list = new List<LikeRow>();
        foreach (var x in n as JsonArray ?? [])
        {
            var id = S(x?["id"]);
            if (id.Length == 0) continue;
            var url = S(x?["url"]);
            // ⚠ opened in the browser: GameBanana only (the server checks this too)
            if (!url.StartsWith("https://gamebanana.com/", StringComparison.OrdinalIgnoreCase)) url = "https://gamebanana.com/mods/" + Uri.EscapeDataString(id);
            var thumb = S(x?["thumb"]);
            if (!Uri.TryCreate(thumb, UriKind.Absolute, out var t) || t.Scheme != Uri.UriSchemeHttps || !t.Host.EndsWith("gamebanana.com", StringComparison.OrdinalIgnoreCase)) thumb = "";
            list.Add(new LikeRow(account + "|" + id, account, id, S(x?["name"]), S(x?["author"]), S(x?["category"]), url, thumb, D(x?["liked"])));
        }
        return list;
    }

    static ShowcaseRow? ShowcaseIn(JsonNode? n, string account)
    {
        if (n is not JsonObject o) return null;
        int I(string k) => o[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
        var shown = new List<string>();
        foreach (var x in o["shown"] as JsonArray ?? []) if (S(x) is { Length: > 0 } name) shown.Add(name);
        return new ShowcaseRow(account, I("earned"), I("total"), shown, D(o["changed"]));
    }

    static SteamUser? Steam(JsonNode? n)
    {
        var id = S(n?["id"]);
        if (id.Length == 0) return null;
        var link = S(n?["link"]);
        // ⚠ opened in the browser later: only ever a Steam page, only ever a Steam picture
        if (!link.StartsWith("https://steamcommunity.com/", StringComparison.Ordinal)) link = "https://steamcommunity.com/profiles/" + Uri.EscapeDataString(id);
        var avatar = S(n?["avatar"]);
        if (!Uri.TryCreate(avatar, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps ||
            !(u.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".akamaihd.net", StringComparison.OrdinalIgnoreCase)))
            avatar = "";
        return new SteamUser(id, S(n?["name"]), link, avatar);
    }

    static SpeedrunUser? Speedrun(JsonNode? n)
    {
        var link = S(n?["link"]);
        return S(n?["id"]) is { Length: > 0 } id && link.StartsWith("https://www.speedrun.com/", StringComparison.OrdinalIgnoreCase)
            ? new SpeedrunUser(id, S(n?["name"]), link) : null;
    }

    static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    static DateTime D(JsonNode? n) =>
        DateTime.TryParse(S(n), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d.ToUniversalTime() : DateTime.MinValue;
}
