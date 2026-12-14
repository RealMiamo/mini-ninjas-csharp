using System.Text.Json.Nodes;

namespace MiniNinjas.Launcher;

/// <summary>Where the accounts are.</summary>
public enum AccountsEnv
{
    /// <summary>The online service everybody uses.</summary>
    Live,
    /// <summary>A database on this PC (accounts.db): test profiles, new features tried first.</summary>
    Dev,
    /// <summary>A second copy of the online service, to try a server change before Live gets it.</summary>
    DevOnline,
}

/// <summary>
/// Which accounts the launcher uses, and the switch between them (Settings → Developer). See docs/hosting_plan.md.
/// </summary>
/// <remarks>
/// ⚠ PLAYERS NEVER SEE THE SWITCH. It shows only in a launcher that has <see cref="MarkerFile"/> beside it. A release never
/// carries that file: releases copy a fixed list of files and folders. A player's launcher uses this PC's database until
/// <see cref="PlayersOnLive"/> is turned on (the author decides), then Live.
/// <para>
/// Each environment has its own accounts and its own login, so a test profile never reaches Live.
/// </para>
/// </remarks>
public static class Environments
{
    /// <summary>The file that makes a launcher a developer's.</summary>
    public const string MarkerFile = "developer mode.txt";

    const string Key = "accounts_env";

    /// <summary>This launcher is a developer's: the switch shows, and the DEV tag.</summary>
    public static bool DevBuild => File.Exists(Path.Combine(Api.AppDir, MarkerFile));

    /// <summary>
    /// Players' launchers (no <see cref="MarkerFile"/>) use Live when this is true, this PC's accounts when false. ON since
    /// 2026-12-14 (the author: "next time i update the launcher i want the public server too be on it"), with the user agreement
    /// ticked at every sign-in. ⚠ Items aren't online until step 5 (docs/hosting_plan.md).
    /// </summary>
    public static readonly bool PlayersOnLive = true;

    /// <summary>
    /// The online service's address; null while it isn't set up. The account's workers.dev name is
    /// <c>mini-ninjas-modding</c>. Both are up since 2026-12-14 (apps/cloud/deploy.py dev|live).
    /// </summary>
    public static string? ServerOf(AccountsEnv env) => env switch
    {
        AccountsEnv.Live => "https://mini-ninjas.mini-ninjas-modding.workers.dev",
        AccountsEnv.DevOnline => "https://mini-ninjas-dev.mini-ninjas-modding.workers.dev",
        _ => null,
    };

    /// <summary>Can it be used yet? This PC's always can; the online ones once their server is up.</summary>
    public static bool Ready(AccountsEnv env) => env == AccountsEnv.Dev || ServerOf(env) is not null;

    /// <summary>The environment to use, from the settings (a developer's pick; for everyone else Live once
    /// <see cref="PlayersOnLive"/>, this PC's until then).</summary>
    public static AccountsEnv Current(JsonObject config)
    {
        if (!DevBuild) return PlayersOnLive && Ready(AccountsEnv.Live) ? AccountsEnv.Live : AccountsEnv.Dev;
        var want = Parse(config[Key]?.ToString());
        return Ready(want) ? want : AccountsEnv.Dev;
    }

    /// <summary>Keep a developer's pick (in the window's settings, which it saves).</summary>
    public static void Pick(JsonObject config, AccountsEnv env) => config[Key] = env switch
    {
        AccountsEnv.Live => "live",
        AccountsEnv.DevOnline => "dev_online",
        _ => "dev",
    };

    // (a developer's launcher that never picked one: this PC's, as it was)
    static AccountsEnv Parse(string? s) => s switch { "live" => AccountsEnv.Live, "dev_online" => AccountsEnv.DevOnline, _ => AccountsEnv.Dev };

    /// <summary>Its name, as Settings shows it.</summary>
    public static string Name(AccountsEnv env) => env switch
    {
        AccountsEnv.Live => "Live",
        AccountsEnv.DevOnline => "Dev online",
        _ => "Dev (this PC)",
    };

    /// <summary>The accounts of one environment.</summary>
    public static IAccounts Open(AccountsEnv env) => env switch
    {
        AccountsEnv.Dev => new Accounts(),
        // ⚠ not until their server is up (Ready)
        _ => ServerOf(env) is { } server ? new OnlineAccounts(server, OnlineAccounts.FolderOf(env))
                                         : throw new InvalidOperationException(Name(env) + " isn't set up yet."),
    };
}
