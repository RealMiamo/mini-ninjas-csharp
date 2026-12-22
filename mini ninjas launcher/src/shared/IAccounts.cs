namespace MiniNinjas.Launcher;

/// <summary>
/// Everything the launcher asks of accounts: logging in, profiles, likes, friends, items.
/// </summary>
/// <remarks>
/// ⚠ THE WINDOWS ONLY EVER SEE THIS, never which kind answers it (the author 2026-12-14: "I want a seperate dev enviroment like we
/// have now where we can create profiles locally too test new features"). See docs/hosting_plan.md.
/// <list type="bullet">
/// <item><see cref="Accounts"/>: a database on this PC. It is the <b>Dev (this PC)</b> environment, with test profiles.</item>
/// <item><see cref="OnlineAccounts"/>: the online service (<b>Dev online</b> now, <b>Live</b> later).</item>
/// </list>
/// <para>
/// Every call answers at once: the windows call these on their own thread. The online one will answer from what it last
/// heard (it checks in once a minute) and send changes in the background.
/// </para>
/// </remarks>
public interface IAccounts
{
    // ── logging in ──
    /// <summary>The account logged in, or null.</summary>
    AccountRow? Me { get; }
    /// <summary>
    /// True: a name and a password (<see cref="Create"/>, <see cref="Login"/>). False: Sign in with Steam
    /// (<see cref="SignInWithSteam"/>); the online accounts have no passwords of their own.
    /// </summary>
    bool PasswordLogin => true;
    /// <summary>Sign in with Steam (Steam's own page in the browser). Ok, or what went wrong in words (null: cancelled).</summary>
    Task<(bool Ok, string? Problem)> SignInWithSteam(Action<string> openBrowser, CancellationToken cancel) =>
        Task.FromResult<(bool, string?)>((false, "These accounts use a name and a password."));
    /// <summary>A developer may log in as test players (Dev online, with the developer key on this PC).</summary>
    bool CanTestLogin => false;
    /// <summary>
    /// Log in as the test player <paramref name="name"/> (made the first time). <paramref name="firstSteam"/>: a new one
    /// starts like a first Steam sign-in, without an @name (<see cref="NeedsSetup"/>). Null when it worked.
    /// </summary>
    string? LoginTest(string name, bool firstSteam = false) => "Test players are only on Dev online.";
    /// <summary>
    /// The user agreement to tick before signing in (the online accounts; asked from the server), or null: none, or the
    /// server can't be reached. The author 2026-12-14: "make sure you need too agree with user agreement before being able too
    /// create account".
    /// </summary>
    (int Version, string Text)? Agreement() => null;
    /// <summary>The agreement version the player ticked in the login box, sent with the sign-in (the server refuses
    /// anything else, so no account is made without it).</summary>
    int Agreed { get => 0; set { } }
    /// <summary>The player can delete their account here (the online accounts; the author 2026-12-14: "let players delete their
    /// profile").</summary>
    bool CanDeleteAccount => false;
    /// <summary>Goes up when items or outfits heard from the server change (the window refreshes the Inventory then).</summary>
    int ItemsStamp => 0;

    // ── bans and the server switch (admins, online; the author 2026-12-14: "we need a ban button that bans a user. all admins
    // should also have a setting too turn on and off the server") ──
    /// <summary>An admin sees this player is banned (nobody else sees banned players at all).</summary>
    bool IsBanned(string key) => false;
    /// <summary>Ban a player (an admin; not yourself, not an admin). Null when it worked.</summary>
    string? Ban(string key) => "Bans are only on the online accounts.";
    string? Unban(string key) => "Bans are only on the online accounts.";
    /// <summary>For the admins' part of Settings: is the server on, and who is banned. Null: can't be asked.</summary>
    ServerInfo? ServerState() => null;
    /// <summary>Turn the server on or off (an admin). Off: only admins can sign in or use it. Null when it worked.</summary>
    string? SetServerOpen(bool open) => "Only the online accounts have a server to turn off.";
    /// <summary>
    /// Every player, A to Z by @name, a page at a time (an admin; the author 2026-12-15: "a admin panel for admins only where you
    /// can browse all users alphabeticly"). <paramref name="letter"/>: "" for all, "a".."z", "0" = a number or a sign;
    /// <paramref name="search"/> (instead of a letter): in @names and display names. ⚠ WAITS FOR THE SERVER, unlike the
    /// rest here: never on the window's thread. ⚠ Never says who is online or was: only friends see that (user agreement).
    /// </summary>
    (PlayersPage? Page, string? Problem) AllPlayers(string letter = "", string search = "", string? after = null);
    /// <summary>
    /// The online game servers, up or not, for the Admin page (an admin). Null and a problem when it can't be asked.
    /// ⚠ Waits for the service.
    /// </summary>
    (List<GameServerRow>? Servers, string? Problem) GameServers() => ([], null);
    /// <summary>Who may join it (admins only, or everyone) and / or its level (an admin). Back: the server as it is now.</summary>
    (GameServerRow? Server, string? Problem) ChangeGameServer(string id, bool? everyone = null, string? level = null) =>
        (null, "Game servers are only on the online accounts.");
    /// <summary>A profile's picture on this PC, fetched first when it isn't here yet. ⚠ Waits for it, and raises no
    /// <see cref="Changed"/>: for a long list, where <see cref="PictureFile"/> would redraw the window for every one.</summary>
    string? WaitForPicture(ProfileRow p) => PictureFile(p);
    /// <summary>The server said it is turned off (for a player who isn't an admin): their login waits for it.</summary>
    bool ServerClosed => false;
    /// <summary>Why the server logged this launcher out, when it said (banned), else null.</summary>
    string? GoneWhy => null;
    /// <summary>Delete the logged-in account and everything kept about it, for good, then log out. Null when it worked.</summary>
    string? DeleteAccount() => "Accounts on this PC can't be deleted from here.";
    /// <summary>
    /// Logged in, but the @name isn't picked yet: a first Steam sign-in. The launcher shows the welcome (the profile box)
    /// until it is (the author 2026-12-14: "make them create their own @ and display name and let them choose profile").
    /// </summary>
    bool NeedsSetup => false;
    /// <summary>An @name to start the welcome with (free when the server said so), or "".</summary>
    string SuggestedHandle => "";
    /// <summary>The welcome: pick the @name and keep the profile, both at once. Null when it worked.</summary>
    string? FinishSetup(string handle, string display, string about, string country, byte[]? picture = null, bool dropPicture = false, string? banner = null) =>
        "Only the online accounts pick an @name.";
    /// <summary>
    /// Something changed without this launcher doing it: the online check-in saw a new profile, or the server logged it
    /// out. ⚠ Raised on a background thread.
    /// </summary>
    event Action? Changed { add { } remove { } }
    /// <summary>Make an account and log in to it. Null when it worked, otherwise what is wrong, in words.</summary>
    string? Create(string name, string password);
    /// <summary>Log in. Null when it worked, otherwise what is wrong, in words.</summary>
    string? Login(string name, string password);
    void Logout();

    // ── the profile ──
    ProfileRow? MyProfile { get; }
    /// <summary>Where a profile's picture is on this PC, or null.</summary>
    string? PictureFile(ProfileRow p);
    string? SaveProfile(string display, string about, string country, byte[]? picture = null, bool dropPicture = false, string? banner = null);
    string? SetSteam(SteamUser? user);
    void SetSpeedrun(SpeedrunUser? user);

    // ── likes ──
    bool Liked(string id);
    List<LikeRow> MyLikes();
    List<LikeRow> LikesOf(string account);
    bool Like(string id, bool like, string name = "", string author = "", string category = "", string url = "", string thumb = "");

    // ── players and friends ──
    AccountRow? AccountOf(string key);
    ProfileRow? ProfileOf(string key);
    string FriendCode(string key);
    List<ProfileRow> FindPlayers(string text, int max = 8);
    Relation RelationTo(string key);
    string? AskFriend(string key);
    bool Accept(string key);
    void RemoveFriend(string key);
    void Block(string key);
    void Unblock(string key);
    bool HasBlocked(string who, string whom);
    List<string> FriendsOf(string key);
    List<string> RequestsToMe();
    List<string> RequestsFromMe();
    List<string> MyBlocks();
    Presence PresenceOf(string key, bool playing = false);
    void MarkSeen();
    void KeepShowcase(int earned, int total, List<string> shown);
    ShowcaseRow? ShowcaseOf(string key);

    // ── items and admins ──
    bool IsAdmin(string key);
    bool AmAdmin { get; }
    string? MakeAdmin(string key);
    string? RemoveAdmin(string key);
    bool Owns(string account, string item);
    List<OwnedRow> ItemsOf(string account);
    string? Give(string to, string item);
    string? Take(string from, string item);
    void SeeItem(string item);
    int NewItems();
    Dictionary<string, string> LoadoutOf(string account);
    void KeepLoadout(Dictionary<string, string> worn);
}
