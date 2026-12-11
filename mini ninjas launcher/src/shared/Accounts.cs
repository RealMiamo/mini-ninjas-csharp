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
/// </remarks>
public sealed class Accounts
{
    const int Rounds = 310_000;

    readonly Table<AccountRow> _accounts;
    readonly Table<SessionRow> _sessions;
    readonly string _tokenFile;
    readonly Dictionary<string, (int Fails, DateTime Until)> _wrong = [];

    /// <summary>The account logged in, or null.</summary>
    public AccountRow? Me { get; private set; }

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniNinjasLauncher");

    public Accounts(string? folder = null)
    {
        folder ??= Folder;
        Directory.CreateDirectory(folder);
        var db = Database.Open(Path.Combine(folder, "accounts.db"), shared: true);
        _accounts = db.Table<AccountRow>("accounts", a => a.Key);
        _sessions = db.Table<SessionRow>("sessions", s => s.TokenHash);
        _tokenFile = Path.Combine(folder, "login.txt");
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
