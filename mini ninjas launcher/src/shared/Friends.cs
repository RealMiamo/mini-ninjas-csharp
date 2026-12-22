using System.Security.Cryptography;

namespace MiniNinjas.Launcher;

/// <summary>
/// A friend request, or (once accepted) a friendship, between two accounts. One row per pair, whoever asked.
/// </summary>
/// <param name="Key">The two account keys, smaller first: "a|b" (<see cref="Accounts.Pair"/>).</param>
/// <param name="From">Who asked.</param>
/// <param name="To">Who was asked.</param>
/// <param name="Since">When it was accepted, or null while it is a request.</param>
public sealed record FriendRow(string Key, string From, string To, bool Accepted, DateTime Asked, DateTime? Since);

/// <summary>A player blocked by another: no requests either way, and they can't find them.</summary>
/// <param name="Key">"account|blocked".</param>
public sealed record BlockRow(string Key, string Account, string Blocked, DateTime Made);

/// <summary>An account's friend code: 8 digits, so a friend can be added without knowing the login name.</summary>
public sealed record CodeRow(string Code, string Account);

/// <summary>When a player was last here (logged out, or closed the launcher).</summary>
public sealed record SeenRow(string Account, DateTime When);

/// <summary>
/// The achievements a profile shows to others: the count and the names of the best earned ones. The player's own copy of the
/// game is where they are read from, so the profile keeps what it last saw.
/// </summary>
public sealed record ShowcaseRow(string Account, int Earned, int Total, List<string> Shown, DateTime When);

/// <summary>How the logged-in player stands with another.</summary>
public enum Relation { None, Friends, Sent, Received, Blocked }

/// <summary>Whether a player is here: playing, in the launcher, or away since <see cref="LastSeen"/>.</summary>
/// <param name="Hidden">Not known: online, only friends are told whether a player is here (OnlineAccounts).</param>
public sealed record Presence(bool Online, bool Playing, DateTime? LastSeen, bool Hidden = false);

/// <summary>A banned player, for the admins' list: who, which admin banned them, when.</summary>
public sealed record BanRow(string Key, string Name, string Display, string By, DateTime When);

/// <summary>The server as admins see it: on or off, and the bans (newest first).</summary>
public sealed record ServerInfo(bool Open, List<BanRow> Bans);

/// <summary>One player in the admins' list of everyone. An empty <see cref="AccountRow.Name"/>: no @name picked yet.</summary>
public sealed record PlayerRow(AccountRow Account, ProfileRow Profile, bool Admin, bool Banned);

/// <summary>A page of the admins' list of players, A to Z by @name (the ones without one last).</summary>
/// <param name="Next">What to ask the next page with, or null: this was the last one.</param>
/// <param name="Total">How many are in this list (the letter or search asked for). On the first page only, as the rest.</param>
/// <param name="All">How many players there are.</param>
/// <param name="Letters">How many by first letter: "a".."z", "0" = a number or a sign, "" = no @name yet.</param>
public sealed record PlayersPage(List<PlayerRow> Players, string? Next, int Total, int All, Dictionary<string, int> Letters);

/// <summary>
/// Friends (the author 2026-12-13: "i need a way too add friends and browse their profile").
/// </summary>
/// <remarks>
/// ⚠ BETWEEN ACCOUNTS ON THIS PC ONLY, like the accounts themselves: until accounts are online (docs/accounts_vision.md) a friend
/// is another account made on the same PC. Every call here is the one a server will answer later, with the same rules: a
/// request has to be accepted, a blocked player can't ask or find you, and nobody sees anything about a player they can't.
/// <para>
/// ⚠ NOBODY ELSE IS ONLINE YET: only one account is logged in on a PC, so every friend shows as offline with when they were
/// last here. Playing / In the launcher for friends needs the server.
/// </para>
/// </remarks>
public sealed partial class Accounts
{
    public const int MaxFriends = 250, MaxWaiting = 50;

    /// <summary>The key of a pair of accounts, the same whoever is first.</summary>
    public static string Pair(string a, string b) => string.CompareOrdinal(a, b) < 0 ? a + "|" + b : b + "|" + a;

    /// <summary>An account, or null when there is none with that key.</summary>
    public AccountRow? AccountOf(string key) => _accounts.Get(key);

    /// <summary>A player's profile (made from the account when they never saved one), or null when there is no such account.</summary>
    public ProfileRow? ProfileOf(string key) => _accounts.Get(key) is { } a ? _profiles.Get(a.Key) ?? Profiles.Blank(a) : null;

    // ── friend codes ──
    /// <summary>A player's friend code, made the first time it is asked for.</summary>
    public string FriendCode(string key)
    {
        if (_codes.First(c => c.Account == key) is { } have) return have.Code;
        while (true)
        {
            var code = RandomNumberGenerator.GetInt32(10_000_000, 100_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_codes.Add(new CodeRow(code, key))) return code;
        }
    }

    /// <summary>"12345678" as "1234 5678".</summary>
    public static string ShowCode(string code) => code.Length == 8 ? code[..4] + " " + code[4..] : code;

    // ── finding players ──
    /// <summary>
    /// Players a search matches: a friend code, or a login name or display name with the text in it. Exact login name first.
    /// Never the player themselves, nor anyone who blocked them.
    /// </summary>
    public List<ProfileRow> FindPlayers(string text, int max = 8)
    {
        if (Me is not { } me) return [];
        text = text.Trim();
        if (text.Length == 0) return [];
        var found = new List<ProfileRow>();
        bool Hidden(string key) => key == me.Key || _blocks.Get(key + "|" + me.Key) is not null;

        // a friend code: 8 digits, spaces and dashes allowed
        var digits = new string([.. text.Where(char.IsAsciiDigit)]);
        if (digits.Length == 8 && text.All(c => char.IsAsciiDigit(c) || c is ' ' or '-'))
        {
            if (_codes.Get(digits) is { } c && !Hidden(c.Account) && ProfileOf(c.Account) is { } p) found.Add(p);
            return found;
        }

        var term = text.TrimStart('@').ToLowerInvariant();
        if (term.Length == 0) return [];
        if (!Hidden(term) && ProfileOf(term) is { } exact) found.Add(exact);
        foreach (var a in _accounts.All().OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            if (found.Count >= max) break;
            if (Hidden(a.Key) || a.Key == term) continue;
            var p = _profiles.Get(a.Key) ?? Profiles.Blank(a);
            if (a.Key.Contains(term, StringComparison.Ordinal) || p.Display.Contains(text.TrimStart('@'), StringComparison.OrdinalIgnoreCase)) found.Add(p);
        }
        return found;
    }

    // ── how two players stand ──
    public Relation RelationTo(string key)
    {
        if (Me is not { } me || key == me.Key) return Relation.None;
        if (_blocks.Get(me.Key + "|" + key) is not null) return Relation.Blocked;
        if (_friends.Get(Pair(me.Key, key)) is not { } f) return Relation.None;
        return f.Accepted ? Relation.Friends : f.From == me.Key ? Relation.Sent : Relation.Received;
    }

    /// <summary>
    /// Ask a player to be friends; if they already asked, that accepts it. Null when it worked, otherwise what is wrong, in words.
    /// </summary>
    public string? AskFriend(string key)
    {
        if (Me is not { } me) return "Log in first.";
        if (key == me.Key) return "That's you.";
        if (_accounts.Get(key) is null) return "There's no player with that name.";
        // ⚠ the same answer as a player who isn't there: a blocked player isn't told they are
        if (_blocks.Get(key + "|" + me.Key) is not null) return "There's no player with that name.";
        switch (RelationTo(key))
        {
            case Relation.Blocked: return "You blocked this player. Unblock them first.";
            case Relation.Friends: return "You're already friends.";
            case Relation.Sent: return "You already asked. They have to accept it.";
            case Relation.Received: Accept(key); return null;
        }
        if (FriendsOf(me.Key).Count >= MaxFriends) return $"You have {MaxFriends} friends, the most there can be.";
        if (RequestsFromMe().Count >= MaxWaiting) return $"You have {MaxWaiting} requests waiting. Wait for some of them to answer first.";
        _friends.Put(new FriendRow(Pair(me.Key, key), me.Key, key, false, DateTime.UtcNow, null));
        return null;
    }

    /// <summary>Accept a request this player was sent. False when there is none.</summary>
    public bool Accept(string key)
    {
        if (Me is not { } me || RelationTo(key) != Relation.Received) return false;
        return _friends.Change(Pair(me.Key, key), f => f with { Accepted = true, Since = DateTime.UtcNow }) is not null;
    }

    /// <summary>Remove a friend, decline a request or take one back: whatever there is between the two, it ends.</summary>
    public void RemoveFriend(string key)
    {
        if (Me is { } me) _friends.Remove(Pair(me.Key, key));
    }

    /// <summary>Block a player: any friendship or request between the two ends too.</summary>
    public void Block(string key)
    {
        if (Me is not { } me || key == me.Key) return;
        _db.Together(() =>
        {
            _friends.Remove(Pair(me.Key, key));
            _blocks.Put(new BlockRow(me.Key + "|" + key, me.Key, key, DateTime.UtcNow));
        });
    }

    public void Unblock(string key)
    {
        if (Me is { } me) _blocks.Remove(me.Key + "|" + key);
    }

    /// <summary>Whether <paramref name="who"/> blocked <paramref name="whom"/>.</summary>
    public bool HasBlocked(string who, string whom) => _blocks.Get(who + "|" + whom) is not null;

    // ── lists ──
    /// <summary>A player's friends (account keys), only accounts that still exist.</summary>
    public List<string> FriendsOf(string key) =>
        [.. _friends.Where(f => f.Accepted && (f.From == key || f.To == key))
                    .Select(f => f.From == key ? f.To : f.From)
                    .Where(k => _accounts.Get(k) is not null)];

    /// <summary>Requests the logged-in player was sent, newest first.</summary>
    public List<string> RequestsToMe() => Me is { } me
        ? [.. _friends.Where(f => !f.Accepted && f.To == me.Key && _accounts.Get(f.From) is not null).OrderByDescending(f => f.Asked).Select(f => f.From)]
        : [];

    /// <summary>Requests the logged-in player sent that are still waiting, newest first.</summary>
    public List<string> RequestsFromMe() => Me is { } me
        ? [.. _friends.Where(f => !f.Accepted && f.From == me.Key && _accounts.Get(f.To) is not null).OrderByDescending(f => f.Asked).Select(f => f.To)]
        : [];

    /// <summary>The players the logged-in player blocked.</summary>
    public List<string> MyBlocks() => Me is { } me
        ? [.. _blocks.Where(b => b.Account == me.Key && _accounts.Get(b.Blocked) is not null).Select(b => b.Blocked)]
        : [];

    // ── here or away ──
    /// <summary>
    /// Whether a player is here. Only the logged-in player can be, on this PC; <paramref name="playing"/> is whether the game runs.
    /// </summary>
    public Presence PresenceOf(string key, bool playing = false)
    {
        if (Me?.Key == key) return new Presence(true, playing, null);
        var a = _accounts.Get(key);
        DateTime? last = a?.LastLogin;
        if (_seen.Get(key) is { } s && (last is null || s.When > last)) last = s.When;
        return new Presence(false, false, last);
    }

    /// <summary>Remember that the logged-in player was here just now (logging out, closing the launcher).</summary>
    public void MarkSeen()
    {
        if (Me is { } me) try { _seen.Put(new SeenRow(me.Key, DateTime.UtcNow)); } catch (IOException) { }
    }

    // ── the achievements others see ──
    /// <summary>Keep what the logged-in player's profile shows of their achievements (only written when it changed).</summary>
    public void KeepShowcase(int earned, int total, List<string> shown)
    {
        if (Me is not { } me) return;
        if (_showcase.Get(me.Key) is { } old && old.Earned == earned && old.Total == total && old.Shown.SequenceEqual(shown)) return;
        _showcase.Put(new ShowcaseRow(me.Key, earned, total, shown, DateTime.UtcNow));
    }

    /// <summary>What a player's profile last showed of their achievements, or null when it never did.</summary>
    public ShowcaseRow? ShowcaseOf(string key) => _showcase.Get(key);
}

/// <summary>An online game server, for the Admin page. <paramref name="Level"/>: where it is now; <paramref name="WantLevel"/>:
/// the level an admin picked (it goes there within 15 seconds). <paramref name="Heard"/>: when it last said it is up.</summary>
public sealed record GameServerRow(string Id, string Name, bool Everyone, string Level, string WantLevel, int Players, int Max, bool Up, DateTime Heard);
