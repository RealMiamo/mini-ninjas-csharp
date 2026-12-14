using System.Security.Cryptography;
using System.Text;
using MiniNinjas.Data;

namespace MiniNinjas.Launcher;

/// <summary>A player's account. The password itself is never kept: only a salted hash it can be checked against.</summary>
/// <param name="Key">The name in lower case: "The author" and "mia" are the same account.</param>
public sealed record AccountRow(string Key, string Name, string Salt, string Hash, int Rounds, DateTime Made, DateTime LastLogin);

/// <summary>Who is logged in here. The token stands in for the password; the database only keeps its hash.</summary>
public sealed record SessionRow(string TokenHash, string Account, DateTime Made);

/// <summary>
/// Accounts with a name and a password, in a C# database on this PC.
/// </summary>
/// <remarks>
/// ⚠ A TEST OF THE LOGIN, ON THIS PC ONLY (the author 2026-12-10: "i just want too be able too log into an account
/// with name and password no mail or anything yet"). It proves nothing to anyone else: the database is the
/// player's own file. When accounts mean something between players (docs/accounts_vision.md), the same three
/// calls -- <see cref="Create"/>, <see cref="Login"/>, <see cref="Logout"/> -- are asked of a server instead.
/// <para>
/// ⚠ NOT in the launcher's folder, where a release or a copied folder would carry it along: in the user's
/// local app data.
/// </para>
/// <para>
/// ⚠ This is the <b>Dev (this PC)</b> environment now (<see cref="Environments"/>): the windows see it as <see cref="IAccounts"/>,
/// and Live will be the online service behind the same calls (docs/hosting_plan.md).
/// </para>
/// </remarks>
public sealed partial class Accounts : IAccounts
{
    const int Rounds = 310_000;

    readonly Database _db;
    readonly Table<AccountRow> _accounts;
    readonly Table<SessionRow> _sessions;
    readonly Table<ProfileRow> _profiles;
    readonly Table<LikeRow> _likes;
    readonly Table<FriendRow> _friends;
    readonly Table<BlockRow> _blocks;
    readonly Table<CodeRow> _codes;
    readonly Table<SeenRow> _seen;
    readonly Table<ShowcaseRow> _showcase;
    readonly string _tokenFile, _pictures;
    readonly Dictionary<string, (int Fails, DateTime Until)> _wrong = [];

    /// <summary>The account logged in, or null.</summary>
    public AccountRow? Me { get; private set; }

    /// <remarks>⚠ The headless tests set MININJAS_TEST_ACCOUNTS to a folder of their own, so they never open the real
    /// logins on this PC (Dev online, Live) or the accounts made here.</remarks>
    public static string Folder =>
        Environment.GetEnvironmentVariable("MININJAS_TEST_ACCOUNTS") is { Length: > 0 } test ? test
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniNinjasLauncher");

    public Accounts(string? folder = null)
    {
        folder ??= Folder;
        Directory.CreateDirectory(folder);
        var db = _db = Database.Open(Path.Combine(folder, "accounts.db"), shared: true);
        _accounts = db.Table<AccountRow>("accounts", a => a.Key);
        _sessions = db.Table<SessionRow>("sessions", s => s.TokenHash);
        _profiles = db.Table<ProfileRow>("profiles", p => p.Key);
        _likes = db.Table<LikeRow>("likes", l => l.Key);
        _friends = db.Table<FriendRow>("friends", f => f.Key);
        _blocks = db.Table<BlockRow>("blocks", b => b.Key);
        _codes = db.Table<CodeRow>("codes", c => c.Code);
        _seen = db.Table<SeenRow>("seen", s => s.Account);
        _showcase = db.Table<ShowcaseRow>("showcase", s => s.Account);
        _tokenFile = Path.Combine(folder, "login.txt");
        _pictures = Path.Combine(folder, "pictures");
        // still logged in from last time?
        try
        {
            if (File.Exists(_tokenFile) && _sessions.Get(HashOf(File.ReadAllText(_tokenFile).Trim())) is { } s) Me = _accounts.Get(s.Account);
        }
        catch (IOException) { }
    }

    /// <summary>Make an account and log in to it. Null when it worked, otherwise what is wrong, in words.</summary>
    public string? Create(string name, string password)
    {
        name = name.Trim();
        if (NameProblem(name) is { } bad) return bad;
        if (password.Length < 4) return "Pick a password with at least 4 characters.";
        if (password.Length > 200) return "That password is too long.";
        var salt = RandomNumberGenerator.GetBytes(16);
        var row = new AccountRow(name.ToLowerInvariant(), name, Convert.ToBase64String(salt), Hash(password, salt, Rounds), Rounds, DateTime.UtcNow, DateTime.UtcNow);
        if (!_accounts.Add(row)) return $"The name {name} is already taken.";
        Enter(row);
        return null;
    }

    /// <summary>Log in. Null when it worked, otherwise what is wrong, in words.</summary>
    public string? Login(string name, string password)
    {
        var key = name.Trim().ToLowerInvariant();
        if (key.Length == 0) return "Type your name.";
        if (password.Length == 0) return "Type your password.";
        if (_wrong.TryGetValue(key, out var w) && w.Until > DateTime.UtcNow)
            return $"Too many wrong tries. Wait {Math.Max(1, (int)Math.Ceiling((w.Until - DateTime.UtcNow).TotalSeconds))} seconds.";
        var a = _accounts.Get(key);
        // ⚠ the same answer and the same wait whether the name or the password is wrong
        var salt = a is null ? new byte[16] : Convert.FromBase64String(a.Salt);
        var hash = Hash(password, salt, a?.Rounds ?? Rounds);
        if (a is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(a.Hash)))
        {
            int fails = w.Fails + 1;
            _wrong[key] = (fails, fails >= 5 ? DateTime.UtcNow.AddSeconds(30) : default);
            return "That name and password don't match an account.";
        }
        _wrong.Remove(key);
        Enter(_accounts.Change(key, r => r with { LastLogin = DateTime.UtcNow }) ?? a);
        return null;
    }

    public void Logout()
    {
        MarkSeen();
        try
        {
            if (File.Exists(_tokenFile))
            {
                _sessions.Remove(HashOf(File.ReadAllText(_tokenFile).Trim()));
                File.Delete(_tokenFile);
            }
        }
        catch (IOException) { }
        Me = null;
    }

    // ── the profile ─────────────────────────────────────────────────────────────────────────
    /// <summary>The logged-in player's profile (made from the account when they never saved one); null when nobody is.</summary>
    public ProfileRow? MyProfile => Me is { } a ? _profiles.Get(a.Key) ?? Profiles.Blank(a) : null;

    /// <summary>Where a profile's picture is, or null when it has none (or the file is gone).</summary>
    public string? PictureFile(ProfileRow p)
    {
        if (p.Picture.Length == 0) return null;
        var f = Path.Combine(_pictures, p.Picture);
        return File.Exists(f) ? f : null;
    }

    /// <summary>
    /// Keep the profile. <paramref name="picture"/>: a new picture (PNG), or null to keep the one there is;
    /// <paramref name="dropPicture"/> takes it away. Null when it worked, otherwise what is wrong, in words.
    /// </summary>
    public string? SaveProfile(string display, string about, string country, byte[]? picture = null, bool dropPicture = false, string? banner = null)
    {
        if (MyProfile is not { } p) return "Log in first.";
        display = display.Trim();
        about = about.Replace("\r\n", "\n").Trim();
        if (Profiles.DisplayProblem(display) is { } bad) return bad;
        if (Profiles.AboutProblem(about) is { } bad2) return bad2;
        if (country.Length > 0 && Profiles.CountryName(country).Length == 0) return "Pick a country from the list.";
        banner ??= p.Banner ?? "";
        if (banner.Length > 0 && (Path.GetFileName(banner) != banner || banner.StartsWith('.'))) return "Pick a banner from the list.";

        var old = p.Picture;
        var file = old;
        if (picture is not null)
        {
            // a new name every time, so nothing shows an old copy of it
            file = $"{p.Key}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}.png";
            try { Directory.CreateDirectory(_pictures); File.WriteAllBytes(Path.Combine(_pictures, file), picture); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "The picture could not be saved: " + e.Message; }
        }
        else if (dropPicture) file = "";

        _profiles.Put(p with { Display = display, About = about, Country = country, Picture = file, Banner = banner, Changed = DateTime.UtcNow });
        if (old.Length > 0 && old != file) try { File.Delete(Path.Combine(_pictures, old)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    // ── liked mods ──────────────────────────────────────────────────────────────────────────
    /// <summary>Whether the logged-in player liked the GameBanana mod <paramref name="id"/>.</summary>
    public bool Liked(string id) => Me is { } a && _likes.Get(a.Key + "|" + id) is not null;

    /// <summary>The mods the logged-in player liked, the newest like first.</summary>
    public List<LikeRow> MyLikes() => Me is { } a ? LikesOf(a.Key) : [];

    /// <summary>The mods a player liked, the newest like first (their profile shows them).</summary>
    public List<LikeRow> LikesOf(string account) => [.. _likes.Where(l => l.Account == account).OrderByDescending(l => l.Liked)];

    /// <summary>Like (or stop liking) a mod. False when nobody is logged in.</summary>
    public bool Like(string id, bool like, string name = "", string author = "", string category = "", string url = "", string thumb = "")
    {
        if (Me is not { } a || id.Length == 0) return false;
        var key = a.Key + "|" + id;
        if (like) _likes.Put(new LikeRow(key, a.Key, id, name, author, category, url, thumb, DateTime.UtcNow));
        else _likes.Remove(key);
        return true;
    }

    /// <summary>
    /// Link the profile to a Steam account, or (null) unlink it. Null when it worked, otherwise what is wrong, in words.
    /// </summary>
    /// <remarks>⚠ One Steam account, one launcher account: later that is what "Log in with Steam" finds the account by.</remarks>
    public string? SetSteam(SteamUser? user)
    {
        if (MyProfile is not { } p) return "Log in first.";
        if (user is not null && _profiles.First(o => o.Key != p.Key && o.Steam?.Id == user.Id) is { } other)
            return $"That Steam account is already linked to @{_accounts.Get(other.Key)?.Name ?? other.Key} on this PC. Unlink it there first.";
        _profiles.Put(p with { Steam = user, Changed = DateTime.UtcNow });
        return null;
    }

    /// <summary>Connect the profile to a speedrun.com user, or (null) take it off.</summary>
    public void SetSpeedrun(SpeedrunUser? user)
    {
        if (MyProfile is { } p) _profiles.Put(p with { Speedrun = user, Changed = DateTime.UtcNow });
    }

    void Enter(AccountRow a)
    {
        Logout();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions.Put(new(HashOf(token), a.Key, DateTime.UtcNow));
        try { File.WriteAllText(_tokenFile, token); } catch (IOException) { }      // logged in all the same, just not next time
        Me = a;
    }

    static string? NameProblem(string name)
    {
        if (name.Length < 3) return "Pick a name with at least 3 letters.";
        if (name.Length > 20) return "Pick a name with at most 20 letters.";
        foreach (var c in name) if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) return "A name can have letters, numbers, and _ - . in it (no spaces).";
        return null;
    }

    static string Hash(string password, byte[] salt, int rounds) =>
        Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, rounds, HashAlgorithmName.SHA256, 32));

    static string HashOf(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
