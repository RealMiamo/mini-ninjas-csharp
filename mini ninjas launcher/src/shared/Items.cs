using MiniNinjas.Data;

namespace MiniNinjas.Launcher;

/// <summary>One item a player owns for multiplayer. <paramref name="Item"/> is the skin's id (see <c>SkinInventory.ItemOf</c>).</summary>
/// <param name="Key">"account|item".</param>
/// <param name="By">The admin who gave it.</param>
/// <param name="Seen">The player has looked at it since (until then it says NEW).</param>
public sealed record OwnedRow(string Key, string Account, string Item, string By, DateTime When, bool Seen = false);

/// <summary>An account that may give and take items, and make other admins.</summary>
public sealed record AdminRow(string Account, string By, DateTime When);

/// <summary>What one account wears in multiplayer: part -> skin id. Only items it owns are ever put on.</summary>
public sealed record LoadoutRow(string Account, Dictionary<string, string> Worn, DateTime When);

/// <remarks>
/// ⚠ ITEMS AND ADMINS (the author 2026-12-14: "i want the online multiplayer inventory too be empty by default having the other
/// unlockiables locked", "i want an admin account that can give other users inventory items / skins", "all unlockiables are
/// the default inventory items only ofc not showing external mods"). Singleplayer stays free; in multiplayer a player wears
/// only what their account owns. The unlockables are the game's own things (characters, borrowed weapons, the Monk's Flute)
/// and each "Custom" color; mods are not items.
/// <para>
/// ⚠ ON THIS PC ONLY, like the accounts: anyone who edits accounts.db can give themselves anything. It means something once
/// accounts are on a server (docs/accounts_vision.md); the calls stay the same.
/// </para>
/// <para>
/// The first admin is the oldest account; with no accounts yet, the first one made.
/// </para>
/// </remarks>
public sealed partial class Accounts
{
    Table<OwnedRow>? _ownedTable;
    Table<AdminRow>? _adminsTable;
    Table<LoadoutRow>? _loadoutsTable;
    Table<OwnedRow> Owned => _ownedTable ??= _db.Table<OwnedRow>("owned", o => o.Key);
    Table<AdminRow> Admins => FirstAdmin(_adminsTable ??= _db.Table<AdminRow>("admins", a => a.Account));
    Table<LoadoutRow> Loadouts => _loadoutsTable ??= _db.Table<LoadoutRow>("loadouts", l => l.Account);

    /// <summary>Nobody is an admin yet: the oldest account is.</summary>
    Table<AdminRow> FirstAdmin(Table<AdminRow> admins)
    {
        if (admins.All().Count == 0 && _accounts.All().OrderBy(a => a.Made).FirstOrDefault() is { } first)
            admins.Put(new(first.Key, "", DateTime.UtcNow));
        return admins;
    }

    // ── admins ──────────────────────────────────────────────────────────────────────────────

    public bool IsAdmin(string key) => Admins.Get(key) is not null;

    /// <summary>The logged-in player is an admin.</summary>
    public bool AmAdmin => Me is { } a && IsAdmin(a.Key);

    /// <summary>Make another account an admin. Null when it worked, otherwise what is wrong, in words.</summary>
    public string? MakeAdmin(string key)
    {
        if (!AmAdmin) return "Only an admin can do that.";
        if (_accounts.Get(key) is null) return "There's no player with that name.";
        Admins.Put(new(key, Me!.Key, DateTime.UtcNow));
        return null;
    }

    /// <summary>Take an account's admin away (your own too). Never the last one.</summary>
    public string? RemoveAdmin(string key)
    {
        if (!AmAdmin) return "Only an admin can do that.";
        if (!IsAdmin(key)) return null;
        if (Admins.All().Count <= 1) return "There has to be at least one admin.";
        Admins.Remove(key);
        return null;
    }

    /// <summary>Every account on this PC, A to Z (the same rules as the server's list: apps/cloud/worker.js allPlayers).</summary>
    public (PlayersPage? Page, string? Problem) AllPlayers(string letter = "", string search = "", string? after = null)
    {
        if (!AmAdmin) return (null, "Only an admin can do that.");
        search = search.Trim().TrimStart('@');
        static string First(AccountRow a) => char.ToLowerInvariant(a.Name[0]) is >= 'a' and <= 'z' and var c ? c.ToString() : "0";
        var all = _accounts.All().Where(a => a.Name.Length > 0).OrderBy(a => a.Name.ToLowerInvariant(), StringComparer.Ordinal)
            .Select(a => (Account: a, Profile: ProfileOf(a.Key))).Where(x => x.Profile is not null).ToList();
        var list = all.Where(x => search.Length > 0
            ? x.Account.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || x.Profile!.Display.Contains(search, StringComparison.OrdinalIgnoreCase)
            : letter.Length == 0 || First(x.Account) == letter).ToList();
        return (new PlayersPage([.. list.Select(x => new PlayerRow(x.Account, x.Profile!, IsAdmin(x.Account.Key), false))], null, list.Count, all.Count,
            all.GroupBy(x => First(x.Account)).ToDictionary(g => g.Key, g => g.Count())), null);
    }

    // ── items ───────────────────────────────────────────────────────────────────────────────

    public bool Owns(string account, string item) => Owned.Get(account + "|" + item) is not null;

    /// <summary>What an account owns, the newest first.</summary>
    public List<OwnedRow> ItemsOf(string account) => [.. Owned.Where(o => o.Account == account).OrderByDescending(o => o.When)];

    /// <summary>An admin gives a player an item. Null when it worked, otherwise what is wrong, in words.</summary>
    public string? Give(string to, string item)
    {
        if (!AmAdmin) return "Only an admin can give items.";
        if (_accounts.Get(to) is null) return "There's no player with that name.";
        if (Owns(to, item)) return null;
        // (your own gift is not news to you)
        Owned.Put(new(to + "|" + item, to, item, Me!.Key, DateTime.UtcNow, Seen: to == Me.Key));
        return null;
    }

    /// <summary>An admin takes an item away; if the player wears it, they wear the game's own look there instead.</summary>
    public string? Take(string from, string item)
    {
        if (!AmAdmin) return "Only an admin can take items away.";
        _db.Together(() =>
        {
            Owned.Remove(from + "|" + item);
            if (Loadouts.Get(from) is { } l && l.Worn.Any(w => w.Value == item || w.Value.StartsWith("preset|", StringComparison.Ordinal) && UnlockOf(w.Value) == item))
                Loadouts.Put(l with { Worn = l.Worn.Where(w => w.Value != item && !(w.Value.StartsWith("preset|", StringComparison.Ordinal) && UnlockOf(w.Value) == item)).ToDictionary(w => w.Key, w => w.Value) });
        });
        return null;
    }

    /// <summary>A preset's item is its part's custom color ("preset|&lt;id&gt;|&lt;part&gt;" -> "preset|custom:&lt;part&gt;|&lt;part&gt;").</summary>
    static string UnlockOf(string skinId) => skinId.Split('|') is [_, _, var part] ? $"preset|custom:{part}|{part}" : skinId;

    /// <summary>The logged-in player has seen this item (it stops saying NEW).</summary>
    public void SeeItem(string item)
    {
        if (Me is { } a && Owned.Get(a.Key + "|" + item) is { Seen: false } o) Owned.Put(o with { Seen = true });
    }

    /// <summary>Items given to the logged-in player that they haven't looked at yet.</summary>
    public int NewItems() => Me is { } a ? Owned.Where(o => o.Account == a.Key && !o.Seen).Count : 0;

    // ── what they wear in multiplayer ───────────────────────────────────────────────────────

    public Dictionary<string, string> LoadoutOf(string account) => Loadouts.Get(account)?.Worn is { } w ? new(w) : [];

    /// <summary>Keep what the logged-in player wears in multiplayer (only written when it changed).</summary>
    public void KeepLoadout(Dictionary<string, string> worn)
    {
        if (Me is not { } a) return;
        var had = Loadouts.Get(a.Key)?.Worn;
        if (had is not null && had.Count == worn.Count && !had.Except(worn).Any()) return;
        Loadouts.Put(new(a.Key, new(worn), DateTime.UtcNow));
    }
}
