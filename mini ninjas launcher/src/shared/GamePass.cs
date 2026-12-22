namespace MiniNinjas.Launcher;

/// <summary>
/// What the launcher leaves for the game so its Servers page can show the online servers: the service's address and a
/// GAME PASS (apps/cloud/worker.js, "online game servers"). The launcher writes it, the overlay reads it.
/// </summary>
/// <remarks>
/// ⚠ NEVER THE LOGIN ITSELF. A pass can read the server list and ask for a join ticket, nothing else, and it ends with
/// the login it was made from. So the game, and every mod inside it, has no way to the account.
/// <para>
/// ⚠ A FILE, NOT AN OPTION AT START: logging in or out while the game runs counts at once, and it works for every copy,
/// whoever started it (the launcher, the server window, Steam).
/// </para>
/// </remarks>
public static class GamePass
{
    /// <remarks>The headless tests set MININJAS_TEST_ACCOUNTS (see Accounts.Folder): never the real one then.</remarks>
    public static string File =>
        Environment.GetEnvironmentVariable("MININJAS_TEST_ACCOUNTS") is { Length: > 0 } test
            ? Path.Combine(test, "online.txt")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniNinjasMP", "online.txt");

    static bool IsPass(string s) => s.Length == 64 && s.All(char.IsAsciiHexDigitLower);

    /// <summary>https only, so a pass is never sent in the open (the tests' own stand-in on this PC apart).</summary>
    static bool IsService(string s) =>
        Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp && u.IsLoopback);

    public static void Write(string service, string pass)
    {
        if (!IsPass(pass) || !IsService(service)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            // written aside and moved into place: the game may be reading it
            var tmp = File + ".tmp";
            System.IO.File.WriteAllText(tmp, service.TrimEnd('/') + "\n" + pass + "\n");
            System.IO.File.Move(tmp, File, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Logged out, or another environment: the game has no online servers until the next login.</summary>
    public static void Forget()
    {
        try { System.IO.File.Delete(File); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The service's address and the pass, or null when nobody is logged in.</summary>
    public static (string Service, string Pass)? Read()
    {
        try
        {
            if (!System.IO.File.Exists(File)) return null;
            var lines = System.IO.File.ReadAllLines(File);
            return lines.Length >= 2 && IsService(lines[0].Trim()) && IsPass(lines[1].Trim()) ? (lines[0].Trim(), lines[1].Trim()) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
