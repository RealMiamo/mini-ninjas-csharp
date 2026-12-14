using System.Net;
using System.Text.Json;

namespace MiniNinjas.Launcher;

/// <summary>What a player shows about themselves: a picture, a display name, a few words, a country, a speedrun.com link.</summary>
/// <param name="Key">The account's key (its login name in lower case).</param>
/// <param name="Display">The name shown. Anything readable, spaces too; the login name stays the login name.</param>
/// <param name="Country">A two-letter country code from <see cref="Profiles.Countries"/>, or "".</param>
/// <param name="Picture">The picture's file name in the accounts folder's <c>pictures</c>, or "" for the letter.</param>
/// <param name="Speedrun">The speedrun.com user it is connected to, or null.</param>
/// <param name="Banner">The picture behind the profile page: a file name in the launcher's <c>background</c> folder (its
/// wallpapers), or null/"" for the profile picture blurred.</param>
/// <param name="Steam">The Steam account linked to it (<see cref="SteamLink"/>), or null.</param>
public sealed record ProfileRow(string Key, string Display, string About, string Country, string Picture, SpeedrunUser? Speedrun, DateTime Changed, string? Banner = null, SteamUser? Steam = null);

/// <summary>
/// A GameBanana mod a player liked (the author 2026-12-13: "add a like mod button innside browser"). What the profile needs to
/// show it is kept with it, because GameBanana's feed only holds the newest mods.
/// </summary>
/// <param name="Key">"account|mod id".</param>
/// <param name="Url">The mod's GameBanana page.</param>
/// <param name="Thumb">Its picture's address, or "".</param>
public sealed record LikeRow(string Key, string Account, string Id, string Name, string Author, string Category, string Url, string Thumb, DateTime Liked);

/// <summary>A speedrun.com user: their id there, the name they go by and their page.</summary>
public sealed record SpeedrunUser(string Id, string Name, string Link)
{
    /// <summary>The link without "https://www.", the way it is shown.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Short => Link.Replace("https://www.", "").Replace("https://", "");
}

/// <summary>
/// The rules of a profile, the countries, and connecting a speedrun.com account.
/// </summary>
/// <remarks>
/// ⚠ ON THIS PC ONLY, like the accounts (the author 2026-12-13: "adding login profile ... pfp, display name,
/// description, country ... connect too speedrun.com"). Nobody else sees a profile until accounts are
/// online (docs/accounts_vision.md); the rules here are the ones a server would check too.
/// <para>
/// ⚠ SPEEDRUN.COM IS ASKED ONLY WHEN THE PLAYER PRESSES CONNECT, never at start: the launcher works the
/// same without the internet, and nothing but the key they pasted is sent (to speedrun.com itself).
/// </para>
/// </remarks>
public static class Profiles
{
    public const int DisplayMax = 32, AboutMax = 300, AboutLines = 8;

    /// <summary>The profile of an account that never saved one.</summary>
    public static ProfileRow Blank(AccountRow a) => new(a.Key, a.Name, "", "", "", null, a.Made);

    /// <summary>What is wrong with a display name, in words, or null.</summary>
    public static string? DisplayProblem(string name)
    {
        if (name.Length == 0) return "Type a display name.";
        if (name.Length > DisplayMax) return $"Pick a display name with at most {DisplayMax} letters.";
        foreach (var c in name) if (char.IsControl(c)) return "A display name can't have tabs or new lines in it.";
        return null;
    }

    /// <summary>What is wrong with the "about you" text, in words, or null.</summary>
    public static string? AboutProblem(string about)
    {
        if (about.Length > AboutMax) return $"The description can have at most {AboutMax} letters.";
        if (about.Split('\n').Length > AboutLines) return $"The description can have at most {AboutLines} lines.";
        foreach (var c in about) if (char.IsControl(c) && c is not ('\n' or '\r')) return "The description has a character in it that can't be shown.";
        return null;
    }

    /// <summary>
    /// What is wrong with an @name, in words, or null: the same rules as an account name on this PC. Online it also has
    /// to be free, which only the server can say (apps/cloud/worker.js checks these rules too).
    /// </summary>
    public static string? HandleProblem(string handle)
    {
        if (handle.Length < 3) return "Pick an @name with at least 3 letters.";
        if (handle.Length > 20) return "Pick an @name with at most 20 letters.";
        foreach (var c in handle)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) return "An @name can have letters, numbers, and _ - . in it (no spaces).";
        return null;
    }

    /// <summary>The country called <paramref name="code"/>, or "".</summary>
    public static string CountryName(string? code)
    {
        foreach (var (c, name) in Countries) if (c == code) return name;
        return "";
    }

    // ── speedrun.com ────────────────────────────────────────────────────────────────────────
    static readonly HttpClient Http = MakeHttp();

    static HttpClient MakeHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("MiniNinjasLauncher/2.5");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return h;
    }

    /// <summary>Where a player finds their API key (they have to be logged in to speedrun.com there).</summary>
    public const string SpeedrunKeyPage = "https://www.speedrun.com/settings";

    /// <summary>
    /// Connect with the player's speedrun.com API key: speedrun.com says whose key it is. Their user when it worked;
    /// otherwise null and what went wrong, in words.
    /// </summary>
    /// <remarks>
    /// The API's own way of knowing who someone is (<c>GET /api/v1/profile</c> with the key in <c>X-API-Key</c>, docs:
    /// github.com/speedruncomorg/api authentication.md). The author 2026-12-13: "i spesificly want the api you can connect too
    /// from speedrun com" -- a name typed in could be anybody's; a key only its owner has.
    /// <para>
    /// ⚠ THE KEY IS NOT KEPT. It is used for this one question and dropped: the profile needs the user, not the key,
    /// and a key lying in a file could submit runs as them. Anything that later needs it asks again.
    /// </para>
    /// </remarks>
    public static async Task<(SpeedrunUser? User, string? Problem)> ConnectSpeedrun(string key)
    {
        key = key.Trim();
        if (key.Length == 0) return (null, "Paste your speedrun.com API key.");
        if (key.Length is < 8 or > 250 || key.Any(c => !char.IsAsciiLetterOrDigit(c)))
            return (null, "That doesn't look like a speedrun.com API key. Copy it again from your speedrun.com settings.");
        try
        {
            using var ask = new HttpRequestMessage(HttpMethod.Get, "https://www.speedrun.com/api/v1/profile");
            ask.Headers.Add("X-API-Key", key);
            using var r = await Http.SendAsync(ask);
            if (r.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                return (null, "speedrun.com did not accept that key. Copy it again from your speedrun.com settings (a new key replaces the old one).");
            if (!r.IsSuccessStatusCode) return (null, $"speedrun.com did not answer ({(int)r.StatusCode}). Try again in a minute.");
            return ReadUser(await r.Content.ReadAsStringAsync()) is { } u ? (u, null) : (null, "speedrun.com sent something the launcher did not understand.");
        }
        catch (TaskCanceledException) { return (null, "speedrun.com took too long to answer. Check the internet and try again."); }
        catch (HttpRequestException e) { return (null, $"Could not reach speedrun.com ({e.Message}). Check the internet and try again."); }
    }

    /// <summary>A speedrun.com user out of the API's answer (<c>{"data": {id, names, weblink, ...}}</c>), or null.</summary>
    public static SpeedrunUser? ReadUser(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var d = doc.RootElement.GetProperty("data");
            var id = d.GetProperty("id").GetString() ?? "";
            var shown = d.TryGetProperty("names", out var n) && n.TryGetProperty("international", out var i) ? i.GetString() ?? "" : "";
            if (id.Length == 0 || shown.Length == 0) return null;
            var link = d.TryGetProperty("weblink", out var w) ? w.GetString() ?? "" : "";
            // ⚠ the link is opened in the browser later: only ever a speedrun.com page
            if (!link.StartsWith("https://www.speedrun.com/", StringComparison.OrdinalIgnoreCase))
                link = "https://www.speedrun.com/users/" + Uri.EscapeDataString(shown);
            return new SpeedrunUser(id, shown, link);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    // ── countries ───────────────────────────────────────────────────────────────────────────
    /// <summary>Every country and territory with a two-letter code, by name (made from Windows' own list once, kept here
    /// so it is the same on every PC).</summary>
    public static readonly (string Code, string Name)[] Countries =
    [
        ("AF", "Afghanistan"), ("AX", "Åland Islands"), ("AL", "Albania"), ("DZ", "Algeria"), ("AS", "American Samoa"),
        ("AD", "Andorra"), ("AO", "Angola"), ("AI", "Anguilla"), ("AG", "Antigua & Barbuda"), ("AR", "Argentina"),
        ("AM", "Armenia"), ("AW", "Aruba"), ("AU", "Australia"), ("AT", "Austria"), ("AZ", "Azerbaijan"), ("BS", "Bahamas"),
        ("BH", "Bahrain"), ("BD", "Bangladesh"), ("BB", "Barbados"), ("BY", "Belarus"), ("BE", "Belgium"), ("BZ", "Belize"),
        ("BJ", "Benin"), ("BM", "Bermuda"), ("BT", "Bhutan"), ("BO", "Bolivia"), ("BQ", "Bonaire, Sint Eustatius and Saba"),
        ("BA", "Bosnia and Herzegovina"), ("BW", "Botswana"), ("BR", "Brazil"), ("IO", "British Indian Ocean Territory"),
        ("VG", "British Virgin Islands"), ("BN", "Brunei"), ("BG", "Bulgaria"), ("BF", "Burkina Faso"), ("BI", "Burundi"),
        ("CV", "Cabo Verde"), ("KH", "Cambodia"), ("CM", "Cameroon"), ("CA", "Canada"), ("KY", "Cayman Islands"),
        ("CF", "Central African Republic"), ("TD", "Chad"), ("CL", "Chile"), ("CN", "China"), ("CX", "Christmas Island"),
        ("CC", "Cocos (Keeling) Islands"), ("CO", "Colombia"), ("KM", "Comoros"), ("CG", "Congo"), ("CD", "Congo (DRC)"),
        ("CK", "Cook Islands"), ("CR", "Costa Rica"), ("CI", "Côte d’Ivoire"), ("HR", "Croatia"), ("CU", "Cuba"),
        ("CW", "Curaçao"), ("CY", "Cyprus"), ("CZ", "Czechia"), ("DK", "Denmark"), ("DJ", "Djibouti"), ("DM", "Dominica"),
        ("DO", "Dominican Republic"), ("EC", "Ecuador"), ("EG", "Egypt"), ("SV", "El Salvador"), ("GQ", "Equatorial Guinea"),
        ("ER", "Eritrea"), ("EE", "Estonia"), ("SZ", "Eswatini"), ("ET", "Ethiopia"), ("FK", "Falkland Islands"),
        ("FO", "Faroe Islands"), ("FJ", "Fiji"), ("FI", "Finland"), ("FR", "France"), ("GF", "French Guiana"),
        ("PF", "French Polynesia"), ("GA", "Gabon"), ("GM", "Gambia"), ("GE", "Georgia"), ("DE", "Germany"), ("GH", "Ghana"),
        ("GI", "Gibraltar"), ("GR", "Greece"), ("GL", "Greenland"), ("GD", "Grenada"), ("GP", "Guadeloupe"), ("GU", "Guam"),
        ("GT", "Guatemala"), ("GG", "Guernsey"), ("GN", "Guinea"), ("GW", "Guinea-Bissau"), ("GY", "Guyana"), ("HT", "Haiti"),
        ("HN", "Honduras"), ("HK", "Hong Kong"), ("HU", "Hungary"), ("IS", "Iceland"), ("IN", "India"), ("ID", "Indonesia"),
        ("IR", "Iran"), ("IQ", "Iraq"), ("IE", "Ireland"), ("IM", "Isle of Man"), ("IL", "Israel"), ("IT", "Italy"),
        ("JM", "Jamaica"), ("JP", "Japan"), ("JE", "Jersey"), ("JO", "Jordan"), ("KZ", "Kazakhstan"), ("KE", "Kenya"),
        ("KI", "Kiribati"), ("XK", "Kosovo"), ("KW", "Kuwait"), ("KG", "Kyrgyzstan"), ("LA", "Laos"), ("LV", "Latvia"),
        ("LB", "Lebanon"), ("LS", "Lesotho"), ("LR", "Liberia"), ("LY", "Libya"), ("LI", "Liechtenstein"), ("LT", "Lithuania"),
        ("LU", "Luxembourg"), ("MO", "Macao"), ("MG", "Madagascar"), ("MW", "Malawi"), ("MY", "Malaysia"), ("MV", "Maldives"),
        ("ML", "Mali"), ("MT", "Malta"), ("MH", "Marshall Islands"), ("MQ", "Martinique"), ("MR", "Mauritania"),
        ("MU", "Mauritius"), ("YT", "Mayotte"), ("MX", "Mexico"), ("FM", "Micronesia"), ("MD", "Moldova"), ("MC", "Monaco"),
        ("MN", "Mongolia"), ("ME", "Montenegro"), ("MS", "Montserrat"), ("MA", "Morocco"), ("MZ", "Mozambique"),
        ("MM", "Myanmar"), ("NA", "Namibia"), ("NR", "Nauru"), ("NP", "Nepal"), ("NL", "Netherlands"), ("NC", "New Caledonia"),
        ("NZ", "New Zealand"), ("NI", "Nicaragua"), ("NE", "Niger"), ("NG", "Nigeria"), ("NU", "Niue"), ("NF", "Norfolk Island"),
        ("KP", "North Korea"), ("MK", "North Macedonia"), ("MP", "Northern Mariana Islands"), ("NO", "Norway"), ("OM", "Oman"),
        ("PK", "Pakistan"), ("PW", "Palau"), ("PS", "Palestine"), ("PA", "Panama"), ("PG", "Papua New Guinea"),
        ("PY", "Paraguay"), ("PE", "Peru"), ("PH", "Philippines"), ("PN", "Pitcairn Islands"), ("PL", "Poland"),
        ("PT", "Portugal"), ("PR", "Puerto Rico"), ("QA", "Qatar"), ("RE", "Réunion"), ("RO", "Romania"), ("RU", "Russia"),
        ("RW", "Rwanda"), ("WS", "Samoa"), ("SM", "San Marino"), ("ST", "São Tomé & Príncipe"), ("SA", "Saudi Arabia"),
        ("SN", "Senegal"), ("RS", "Serbia"), ("SC", "Seychelles"), ("SL", "Sierra Leone"), ("SG", "Singapore"),
        ("SX", "Sint Maarten"), ("SK", "Slovakia"), ("SI", "Slovenia"), ("SB", "Solomon Islands"), ("SO", "Somalia"),
        ("ZA", "South Africa"), ("KR", "South Korea"), ("SS", "South Sudan"), ("ES", "Spain"), ("LK", "Sri Lanka"),
        ("SH", "St Helena, Ascension, Tristan da Cunha"), ("BL", "St. Barthélemy"), ("KN", "St. Kitts & Nevis"),
        ("LC", "St. Lucia"), ("MF", "St. Martin"), ("PM", "St. Pierre & Miquelon"), ("VC", "St. Vincent & Grenadines"),
        ("SD", "Sudan"), ("SR", "Suriname"), ("SJ", "Svalbard & Jan Mayen"), ("SE", "Sweden"), ("CH", "Switzerland"),
        ("SY", "Syria"), ("TW", "Taiwan"), ("TJ", "Tajikistan"), ("TZ", "Tanzania"), ("TH", "Thailand"), ("TL", "Timor-Leste"),
        ("TG", "Togo"), ("TK", "Tokelau"), ("TO", "Tonga"), ("TT", "Trinidad & Tobago"), ("TN", "Tunisia"), ("TR", "Türkiye"),
        ("TM", "Turkmenistan"), ("TC", "Turks & Caicos Islands"), ("TV", "Tuvalu"), ("UM", "U.S. Outlying Islands"),
        ("VI", "U.S. Virgin Islands"), ("UG", "Uganda"), ("UA", "Ukraine"), ("AE", "United Arab Emirates"),
        ("GB", "United Kingdom"), ("US", "United States"), ("UY", "Uruguay"), ("UZ", "Uzbekistan"), ("VU", "Vanuatu"),
        ("VA", "Vatican City"), ("VE", "Venezuela"), ("VN", "Vietnam"), ("WF", "Wallis & Futuna"), ("YE", "Yemen"),
        ("ZM", "Zambia"), ("ZW", "Zimbabwe"),
    ];
}
