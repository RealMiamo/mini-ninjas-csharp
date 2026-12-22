using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;

namespace MiniNinjas.Ava;

/// <summary>
/// The eight panels of the interface, built from the same data the HTML page is given.
/// </summary>
/// <remarks>
/// ⚠ BUILT IN CODE RATHER THAN IN XAML, deliberately. The look lives in the window's stylesheet
/// (the CSS values, converted once) and these only assemble controls and give them classes — so
/// changing how a panel LOOKS is still one place, while what a panel SHOWS sits next to the Api
/// call that provides it. Eight XAML files with binding plumbing would split every panel in two
/// for no gain.
/// </remarks>
internal static class Panels
{
    public static Control Build(MainWindow w, int which) => MainWindow.TabNames[which] switch
    {
        "BROWSE" => Browse(w),
        "INVENTORY" => Inventory.Build(w),
        "FEATURES" => Features(w),
        "SHADERS" => Shaders(w),
        "FIXES" => Fixes(w),
        "ACHIEVEMENTS" => Achievements(w),
        "UPDATES" => Updates(w),
        "SOCIALS" => Socials(w),
        "PROFILE" => ProfilePage.Build(w),
        "ADMIN" => AdminPage.Build(w),
        _ => Mods(w),
    };

    // ── the shared shape: a card with an uppercase strip at the top ─────────────────────────
    internal static Border Card(string title, Control body, params Control[] headerRight)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var text = new TextBlock { Text = title };
        text.Classes.Add("mhdr");
        header.Children.Add(text);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var c in headerRight) right.Children.Add(c);
        Grid.SetColumn(right, 2);
        header.Children.Add(right);

        var strip = new Border
        {
            BorderBrush = Brush.Parse("#0DFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 7),
            Child = header,
        };

        var dock = new DockPanel();
        DockPanel.SetDock(strip, Dock.Top);
        dock.Children.Add(strip);
        dock.Children.Add(body);

        var card = new Border { Child = dock };
        card.Classes.Add("panel");
        return card;
    }

    internal static Button Link(string text, Action onClick)
    {
        var b = new Button { Content = text };
        b.Classes.Add("link");
        b.Click += (_, _) => onClick();
        return b;
    }

    static Button Pill(string text, bool on, Action onClick)
    {
        var b = new Button { Content = text };
        b.Classes.Add("pill");
        if (on) b.Classes.Add("on");
        b.Click += (_, _) => onClick();
        return b;
    }

    static TextBlock Dim(string text, double size = 11) =>
        new() { Text = text, Foreground = Brush.Parse("#59FFFFFF"), FontSize = size, VerticalAlignment = VerticalAlignment.Center };

    internal static ScrollViewer Scroll(Control content) =>
        new() { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

    /// <summary>The line the page shows when a list has nothing in it, in its words.</summary>
    internal static Control Empty(string text) => new TextBlock
    {
        // #nomods: rgba(255,255,255,.25), 13px, centred, 24px of padding
        Text = text,
        Foreground = Brush.Parse("#40FFFFFF"),
        FontSize = 13,
        Margin = new Thickness(24),
        HorizontalAlignment = HorizontalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
    };

    static object Call(Func<object> f, MainWindow w, string what)
    {
        try { return f(); }
        catch (Exception e) { w.SetStatus(what + ": " + e.Message); return new { ok = false }; }
    }

    static JsonObject? Obj(object result) => JsonSerializer.SerializeToNode(result)?.AsObject();

    static bool Ok(JsonObject? o) => o?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    // ── MODS ────────────────────────────────────────────────────────────────────────────────
    static string _modFilter = "All";
    /// <summary>The launcher's own mods are shown under All and Local (they never come from GameBanana, nor update).</summary>
    static bool BuiltInsShown => _modFilter is not ("Community" or "Updates");
    static string _modSearch = Program.StartFind;

    static Control Mods(MainWindow w)
    {
        var list = new StackPanel();
        var enabled = w.EnabledMods();
        int shown = 0;
        // (the Updates filter with nothing left to update: back to All)
        if (_modFilter == "Updates" && !w.Mods.OfType<JsonObject>().Any(m => (m["update"]?.ToString() ?? "").Length > 0)
                                    && !w.Packs.OfType<JsonObject>().Any(p => (p["update"]?.ToString() ?? "").Length > 0))
            _modFilter = "All";

        // ⚠ THE LAUNCHER'S OWN MOD, first (the author 2026-12-21: "make the snowball a mod just called snowballs. Its gonna be native
        // too the launcher"): no file, nothing to move or take out; a tick that says whether the game has snowballs
        bool snowOn = MiniNinjas.Launcher.Api.SnowballsMod();
        if (BuiltInsShown && (_modSearch.Length == 0 || SnowballsWords.Contains(_modSearch, StringComparison.OrdinalIgnoreCase)))
        {
            shown++;
            list.Children.Add(SnowballsRow(w, snowOn));
        }
        bool enhOn = MiniNinjas.Launcher.Api.EnhancedMod();
        if (BuiltInsShown && (_modSearch.Length == 0 || EnhancedWords.Contains(_modSearch, StringComparison.OrdinalIgnoreCase)))
        {
            shown++;
            list.Children.Add(EnhancedRow(w, enhOn));
        }
        // the two flasks, each a mod of its own (the author 2026-12-22: "make sure the flasks are 2 seperate mods", "built in mods")
        if (MiniNinjas.Launcher.Api.TestItems && BuiltInsShown && (_modSearch.Length == 0 || StrengthWords.Contains(_modSearch, StringComparison.OrdinalIgnoreCase)))
        {
            shown++;
            list.Children.Add(BuiltInRow(w, MiniNinjas.Launcher.Api.FlaskStrengthMod(), "⚔", "Flask of Strength",
                "A new potion: your weapons do 10% more damage for 20 seconds, and burn with red flames. In the console: set flaskofstrength 5 to get some, flaskofstrengthdamage to change the 10%.",
                "flask_strength_mod", MiniNinjas.Launcher.Api.FlaskStrengthMod));
        }
        if (BuiltInsShown && (_modSearch.Length == 0 || SpeedWords.Contains(_modSearch, StringComparison.OrdinalIgnoreCase)))
        {
            shown++;
            list.Children.Add(BuiltInRow(w, MiniNinjas.Launcher.Api.FlaskSpeedMod(), "⚡", "Flask of Speed",
                "A new potion: you run, attack and aim your bow 10% faster for 20 seconds, and your weapon burns with blue flames. You can mix it yourself from Blue Petal + Horsetail: buy its recipe from the Tengu shop for 30 coins (once for each save slot). In the console: set flaskofspeed 5 to get some, flaskofspeedboost to change the 10%.",
                "flask_speed_mod", MiniNinjas.Launcher.Api.FlaskSpeedMod));
        }
        // three more items (the author 2026-12-22: "add shadow step. add flask of ki. add flask of iron skin")
        if (MiniNinjas.Launcher.Api.TestItems && BuiltInsShown && (_modSearch.Length == 0 || KiWords.Contains(_modSearch, StringComparison.OrdinalIgnoreCase)))
        {
            shown++;
            list.Children.Add(BuiltInRow(w, MiniNinjas.Launcher.Api.FlaskKiMod(), "🍃", "Flask of Ki",
                "A new potion: your Ki meter fills up by 10% every second for 20 seconds, and your weapon burns with green flames. In the console: set flaskofki 5 to get some, flaskofkirefill to change the 10%.",
                "flask_ki_mod", MiniNinjas.Launcher.Api.FlaskKiMod));
        }
        if (MiniNinjas.Launcher.Api.TestItems && BuiltInsShown && (_modSearch.Length == 0 || IronWords.Contains(_modSearch, StringComparison.OrdinalIgnoreCase)))
        {
            shown++;
            list.Children.Add(BuiltInRow(w, MiniNinjas.Launcher.Api.FlaskIronMod(), "🛡", "Flask of Iron Skin",
                "A new potion: you take 50% less damage for 20 seconds, and your weapon burns with orange flames. In the console: set flaskofironskin 5 to get some, flaskofironskinarmor to change the 50%.",
                "flask_iron_mod", MiniNinjas.Launcher.Api.FlaskIronMod));
        }
        if (MiniNinjas.Launcher.Api.TestItems && BuiltInsShown && (_modSearch.Length == 0 || StepWords.Contains(_modSearch, StringComparison.OrdinalIgnoreCase)))
        {
            shown++;
            list.Children.Add(BuiltInRow(w, MiniNinjas.Launcher.Api.ShadowStepMod(), "👣", "Shadow Step",
                "A new item: use it and you blink 6 meters ahead, the way you are going (not through walls). In the console: set shadowstep 5 to get some, shadowstepdistance to change the 6 meters.",
                "shadow_step_mod", MiniNinjas.Launcher.Api.ShadowStepMod));
        }

        // ⚠ A PACK'S MODS GO UNDER THE PACK'S OWN ROW (ModPacks), drawn where the first of them is in the list
        var packs = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var pk in w.Packs.OfType<JsonObject>()) packs[pk["folder"]?.ToString() ?? ""] = pk;
        var packsDrawn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < w.Mods.Count; i++)
        {
            if (w.Mods[i] is not JsonObject mod) continue;
            var fn = mod["filename"]?.ToString() ?? "";
            if (mod["pack"]?.ToString() is { Length: > 0 } inPack && packs.TryGetValue(inPack, out var pack))
            {
                if (packsDrawn.Add(inPack)) shown += PackSection(w, list, pack, inPack, enabled);
                continue;
            }
            if (_modFilter == "Updates" && (mod["update"]?.ToString() ?? "").Length == 0) continue;
            var isCommunity = (mod["gb_profile_url"]?.ToString() ?? "").Length > 0;
            if (_modFilter == "Local" && isCommunity) continue;
            if (_modFilter == "Community" && !isCommunity) continue;
            if (_modSearch.Length > 0 && !Matches(mod, fn, _modSearch)) continue;
            shown++;
            list.Children.Add(ModRow(w, mod, fn, enabled.Contains(fn), i));
        }

        if (shown == 0)
            list.Children.Add(Empty("No mods — drag a .zip here, or export one from Mod Studio."));

        var filters = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,*,Auto,Auto") };
        var all = Pill("All", _modFilter == "All", () => { _modFilter = "All"; w.RefreshTab(); });
        var local = Pill("Local", _modFilter == "Local", () => { _modFilter = "Local"; w.RefreshTab(); });
        var comm = Pill("Community", _modFilter == "Community", () => { _modFilter = "Community"; w.RefreshTab(); });
        Grid.SetColumn(local, 1);
        Grid.SetColumn(comm, 2);
        // the mods and packs GameBanana has a newer file of (ApiUpdates): a pill only while there are some
        int updates = w.Mods.OfType<JsonObject>().Count(m => (m["pack"]?.ToString() ?? "").Length == 0 && (m["update"]?.ToString() ?? "").Length > 0)
                    + w.Packs.OfType<JsonObject>().Count(p => (p["update"]?.ToString() ?? "").Length > 0);
        var upd = Pill($"⬆ Updates ({updates})", _modFilter == "Updates", () => { _modFilter = "Updates"; w.RefreshTab(); });
        upd.IsVisible = updates > 0;
        Grid.SetColumn(upd, 3);
        // the page has a search box, and fourteen mods is already more than a glance
        var search = SearchBox(_modSearch, "Search", 160, 20);
        search.KeyUp += (_, _) =>
        {
            if ((search.Text ?? "") == _modSearch) return;
            _modSearch = search.Text ?? "";
            w.RefreshTab();
        };
        Grid.SetColumn(search, 5);

        var count = Dim($"{shown} shown, {enabled.Count + (snowOn ? 1 : 0) + (enhOn ? 1 : 0)} on");
        count.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(count, 6);
        foreach (var c in new Control[] { all, local, comm, upd, search, count }) filters.Children.Add(c);

        var filterStrip = new Border
        {
            BorderBrush = Brush.Parse("#0DFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 8),
            Child = filters,
        };

        var body = new DockPanel();
        DockPanel.SetDock(filterStrip, Dock.Top);
        body.Children.Add(filterStrip);
        body.Children.Add(Scroll(list));

        return Card("MODS", body,
            Link("⬆ Check for updates", () => _ = w.CheckUpdates(true)),
            Link("↻ Refresh", () => { w.LoadState(); w.RefreshTab(); }),
            Link("Open mods/", () => Call(() => w.Api.open_mods_folder(), w, "open mods")));
    }

    // ── PACKS ───────────────────────────────────────────────────────────────────────────────
    /// <summary>The packs whose mods are shown (Show N mods).</summary>
    static readonly HashSet<string> _openPacks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One pack (ModPacks): its own row, and under it, when it is open, a row for each of its mods.
    /// </summary>
    /// <remarks>
    /// The author 2026-12-22: "on the mod itself we can have a button too show all mods under the mod". A search that finds mods
    /// in a pack opens it to show just those. Each mod in it is an ordinary mod row: its own tick, menu and order.
    /// </remarks>
    /// <returns>How many of its mods it shows (0: the filter or the search left the pack out).</returns>
    static int PackSection(MainWindow w, StackPanel list, JsonObject pack, string folder, HashSet<string> enabled)
    {
        var members = new List<int>();
        for (int i = 0; i < w.Mods.Count; i++)
            if (w.Mods[i] is JsonObject m && string.Equals(m["pack"]?.ToString(), folder, StringComparison.OrdinalIgnoreCase))
                members.Add(i);
        if (members.Count == 0) return 0;

        var isCommunity = (pack["gb_profile_url"]?.ToString() ?? "").Length > 0;
        if (_modFilter == "Updates" && (pack["update"]?.ToString() ?? "").Length == 0) return 0;
        if (_modFilter == "Local" && isCommunity) return 0;
        if (_modFilter == "Community" && !isCommunity) return 0;

        // a search: the pack itself, or some of its mods
        bool packHit = _modSearch.Length == 0 || Matches(pack, folder, _modSearch);
        var hits = _modSearch.Length == 0 ? members
                 : [.. members.Where(i => Matches((JsonObject)w.Mods[i]!, w.Mods[i]!["filename"]?.ToString() ?? "", _modSearch))];
        if (!packHit && hits.Count == 0) return 0;
        var showing = packHit ? members : hits;
        bool open = _openPacks.Contains(folder) || (!packHit && hits.Count > 0);

        var ids = members.Select(i => w.Mods[i]!["filename"]?.ToString() ?? "").Where(f => f.Length > 0).ToList();
        list.Children.Add(PackRow(w, pack, folder, ids, enabled, open));
        if (open)
            for (int k = 0; k < showing.Count; k++)
            {
                int i = showing[k];
                var mod = (JsonObject)w.Mods[i]!;
                var fn = mod["filename"]?.ToString() ?? "";
                // ▲ ▼ move it among the pack's own mods, not past whatever loose mod is next in the list
                int up = k > 0 ? showing[k - 1] : -1, down = k < showing.Count - 1 ? showing[k + 1] : -1;
                list.Children.Add(new Border
                {
                    Margin = new Thickness(26, 0, 0, 0),
                    BorderBrush = Brush.Parse("#1AFFFFFF"),
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Child = ModRow(w, mod, fn, enabled.Contains(fn), i, up, down),
                });
            }
        return showing.Count;
    }

    /// <summary>A pack's own row: its picture, a tick for all of it, its name and how many mods are on, and Show N mods.</summary>
    static Control PackRow(MainWindow w, JsonObject pack, string folder, List<string> ids, HashSet<string> enabled, bool open)
    {
        var name = pack["name"]?.ToString() is { Length: > 0 } nm ? nm : folder;
        int on = ids.Count(enabled.Contains);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto,Auto") };

        if (ShowThumbs(w))
        {
            var thumb = new Border
            {
                Width = 28, Height = 28, CornerRadius = new CornerRadius(5), Background = Brush.Parse("#0FFFFFFF"),
                Margin = new Thickness(0, 0, 10, 0), ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "📦", FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            if (Flag(pack, "has_thumb")) _ = FillPackThumb(w, thumb, folder);
            grid.Children.Add(thumb);
        }

        // all on: ticked; some on: the half tick; none: empty. A click turns all off when any is on, else all on.
        var tick = new CheckBox
        {
            IsChecked = on == ids.Count ? true : on == 0 ? false : null,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
        };
        void Switch()
        {
            // (asked now, not when the row was drawn: a mod of it may have been ticked since)
            var now = w.EnabledMods();
            int nowOn = ids.Count(now.Contains);
            tick.IsChecked = nowOn == ids.Count ? true : nowOn == 0 ? false : null;     // (the click flipped it: ours decides)
            _ = SwitchPack(w, name, ids, nowOn == 0);
        }
        tick.Click += (_, _) => Switch();
        Grid.SetColumn(tick, 1);
        grid.Children.Add(tick);

        var line = new WrapPanel { Orientation = Orientation.Horizontal };
        var title = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center };
        title.Classes.Add("mname");
        line.Children.Add(title);
        if (pack["version"]?.ToString() is { Length: > 0 } ver) line.Children.Add(Mver("v" + ver));
        if (pack["author"]?.ToString() is { Length: > 0 } auth) line.Children.Add(Mver("by " + auth));
        line.Children.Add(Badge("pack", ""));
        line.Children.Add(Mver($"{ids.Count} mods" + (on > 0 ? $", {on} on" : "")));
        if (pack["update"]?.ToString() is { Length: > 0 } upd) line.Children.Add(UpdateButton(w, folder + "/", name, upd));
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(line);
        if (OneLine(pack["desc"]?.ToString() ?? "") is { Length: > 0 } descText)
        {
            var desc = new TextBlock { Text = descText, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            desc.Classes.Add("mdesc");
            stack.Children.Add(desc);
        }
        if (GuessLine(w, pack, folder + "/") is { } guess) stack.Children.Add(guess);
        Grid.SetColumn(stack, 2);
        grid.Children.Add(stack);

        if (pack["gb_profile_url"]?.ToString() is { Length: > 0 } gb)
        {
            var view = Link("View on GameBanana", () => Call(() => w.Api.open_url(gb), w, "open"));
            view.Margin = new Thickness(10, 0, 4, 0);
            view.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(view, 3);
            grid.Children.Add(view);
        }

        void Toggle()
        {
            if (!_openPacks.Remove(folder)) _openPacks.Add(folder);
            w.RefreshTab();
        }
        var show = Link(open ? "Hide mods ▴" : $"Show {ids.Count} mods ▾", Toggle);
        show.Margin = new Thickness(10, 0, 6, 0);
        show.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(show, 4);
        grid.Children.Add(show);

        var more = MarrButton("⋯");
        more.VerticalAlignment = VerticalAlignment.Center;
        more.Flyout = PackMenu(w, pack, folder, name, open, Toggle, on);
        Grid.SetColumn(more, 5);
        grid.Children.Add(more);

        var border = new Border
        {
            Background = Brush.Parse("#06FFFFFF"),
            BorderBrush = Brush.Parse("#0AFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 8),
            Child = grid,
            ContextFlyout = PackMenu(w, pack, folder, name, open, Toggle, on),
        };
        // a click on the row opens or closes it (switching hundreds of mods on is for the tick, which asks first)
        border.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || OverControl(e.Source)) return;
            Toggle();
        };
        return border;
    }

    // ── UPDATES (ApiUpdates) ────────────────────────────────────────────────────────────────

    /// <summary>The green Update button on a mod's or a pack's name line: "⬆ Update · v1.1, Dec 22, 3 MB".</summary>
    static Control UpdateButton(MainWindow w, string id, string name, string what)
    {
        var b = new Button
        {
            Content = "⬆ Update · " + what,
            FontSize = 11, Padding = new Thickness(8, 1), Margin = new Thickness(8, 0, 0, 0),
            Background = Brush.Parse("#FF2E7D32"), Foreground = Brushes.White, BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(b, "Download the newer file from GameBanana. What is on and worn of it stays so; the old one goes to the Recycle Bin.");
        b.Click += async (_, _) => await UpdateMod(w, id, name, b);
        return b;
    }

    /// <summary>One mod or pack to its newest file (Api.update_mod), from the Mods tab or Browse.</summary>
    static async Task UpdateMod(MainWindow w, string id, string name, Button? b)
    {
        if (!_installing.Add("update:" + id)) { w.SetStatus("That one is still updating…"); return; }
        if (b is not null) b.IsEnabled = false;
        w.SetStatus($"Updating {name}…");
        JsonObject? res;
        try { res = Obj(await w.Api.update_mod(id)); }
        finally { _installing.Remove("update:" + id); }
        w.SetStatusLast(Ok(res)
            ? $"{name} is the newest version now: what was on and worn of it still is, and the old one is in the Recycle Bin. Press Launch to play it."
            : "The update did not work: " + (res?["error"]?.ToString() ?? "no answer"));
        w.LoadState();
        w.RefreshTab();
    }

    /// <summary>
    /// A mod nobody linked that has the name of a GameBanana submission: "Is this the one?", asked once. Yes links it, so
    /// its updates are checked from then on; No never asks about that one again.
    /// </summary>
    static Control? GuessLine(MainWindow w, JsonObject mod, string id)
    {
        var gb = mod["gb_guess_id"]?.ToString() ?? "";
        if (gb.Length == 0) return null;
        var line = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
        var by = mod["gb_guess_author"]?.ToString() is { Length: > 0 } a ? " by " + a : "";
        line.Children.Add(new TextBlock
        {
            Text = $"Is this “{mod["gb_guess_name"]}”{by} on GameBanana?",
            FontSize = 11.5, Foreground = Brush.Parse("#B3FFFFFF"), VerticalAlignment = VerticalAlignment.Center,
        });
        async Task Answer(bool yes)
        {
            var r = Obj(await w.Api.answer_gb_guess(id, gb, yes));
            w.SetStatusLast(!Ok(r) ? r?["error"]?.ToString() ?? "That did not work."
                : !yes ? "Noted: it won't be asked again."
                : r?["update"]?.GetValue<bool>() == true ? "Linked to GameBanana, and it has a newer version: press Update on its row."
                : "Linked to GameBanana: its updates are checked from now on.");
            w.LoadState();
            w.RefreshTab();
        }
        var yesLink = Link("Yes, that's it", () => _ = Answer(true));
        yesLink.Margin = new Thickness(8, 0, 0, 0);
        var noLink = Link("No", () => _ = Answer(false));
        noLink.Margin = new Thickness(6, 0, 0, 0);
        line.Children.Add(yesLink);
        line.Children.Add(noLink);
        return line;
    }

    /// <summary>
    /// A whole pack on or off. On asks first: a pack of skins all going on at once dresses every ninja in all of them,
    /// the last one winning (the Weapons and Skins pack's own readme: "Do not switch skin sets on in the MODS tab").
    /// </summary>
    static async Task SwitchPack(MainWindow w, string name, List<string> ids, bool on)
    {
        if (on && ids.Count > 1 && !await ConfirmDialog.Ask(w, $"Switch on all {ids.Count} mods in {name}?",
                "Every mod in the pack goes on at once. Skins all go on together and the last one wins. To wear just one, "
                + "pick it in the Inventory, or open the pack with Show mods and tick the ones you want.", "Switch all on"))
        {
            w.RefreshTab();
            return;
        }
        w.SetEnabled(ids, on);
        w.SetStatus($"{(on ? "On" : "Off")}: all {ids.Count} mods in {name}");
        w.RefreshTab();
    }

    static MenuFlyout PackMenu(MainWindow w, JsonObject pack, string folder, string name, bool open, Action toggle, int on)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuItem { Header = name, IsEnabled = false });
        menu.Items.Add(Item(open ? "Hide its mods" : "Show its mods", toggle));
        menu.Items.Add(Item("Open its folder", () => Call(() => w.Api.open_pack_folder(folder), w, "open the folder")));
        menu.Items.Add(Item("About", () => AboutPack(w, pack, folder, name)));
        if (pack["gb_profile_url"]?.ToString() is { Length: > 0 } gb)
            menu.Items.Add(Item("View on GameBanana", () => Call(() => w.Api.open_url(gb), w, "open")));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Delete pack…", async () =>
        {
            if (!await ConfirmDialog.Ask(w, "Delete this pack?",
                    $"{name}\nmods/{folder}\n\nThe pack's folder, with all {pack["count"]} of its mods, goes to the Recycle Bin. The game itself is not touched."
                    // ⚠ SAY WHAT GOES OFF WITH IT: deleting the pack that held 26 worn skins undressed every ninja (the author 2026-12-22)
                    + (on > 0 ? $"\n\n{on} of its mods are on, and what you wear of them in the Inventory: they go off with it." : ""),
                    "Delete"))
                return;
            var res = Obj(Call(() => w.Api.delete_mod(folder + "/"), w, "delete"));
            w.SetStatus(Ok(res) ? $"Deleted {name} (it is in the Recycle Bin)." : res?["error"]?.ToString() ?? "That did not delete.");
            _openPacks.Remove(folder);
            w.LoadState();
            w.RefreshTab();
        }));
        return menu;
    }

    static void AboutPack(MainWindow w, JsonObject pack, string folder, string name)
    {
        string Row(string key) => pack[key]?.ToString() is { Length: > 0 } v ? v : "—";
        var body = new StackPanel { Spacing = 6 };
        foreach (var (k, v) in new (string K, string V)[]
                 {
                     ("Pack", name), ("Folder", "mods/" + folder), ("Mods in it", Row("count")),
                     ("Version", Row("version")), ("Author", Row("author")),
                 })
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*") };
            var key = new TextBlock { Text = k, Foreground = Brush.Parse("#73FFFFFF"), FontSize = 12 };
            var val = new TextBlock { Text = v, Foreground = Brush.Parse("#E6FFFFFF"), FontSize = 12, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(val, 1);
            row.Children.Add(key);
            row.Children.Add(val);
            body.Children.Add(row);
        }
        if (pack["desc"]?.ToString() is { Length: > 0 } d)
            body.Children.Add(new TextBlock { Text = d, Foreground = Brush.Parse("#A6FFFFFF"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        Box(w, name, body, 480, 300);
    }

    /// <summary>A pack's picture into its 28px frame (decoded small: a cover picture is often a big one).</summary>
    static async Task FillPackThumb(MainWindow w, Border frame, string folder)
    {
        try
        {
            var res = await Task.Run(() => Obj(w.Api.get_pack_thumb(folder)));
            if (Ok(res) && res?["data_uri"]?.ToString() is { Length: > 0 } uri)
            {
                var comma = uri.IndexOf(',');
                var bytes = Convert.FromBase64String(comma >= 0 ? uri[(comma + 1)..] : uri);
                frame.Child = new Image
                {
                    Stretch = Stretch.UniformToFill,
                    Source = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(new MemoryStream(bytes), 56),
                };
            }
        }
        catch { }
    }

    const string SnowballsWords = "snowballs snowball snow pile built in";
    const string EnhancedWords = "vanilla enhanced potion potions flask ginseng samurai healing brew gourd strange burp burping fish koi arrow shield unstable energy crystal flaming oil fire built in";
    const string StrengthWords = "flask of strength potion damage stronger red flames set flaskofstrength built in";
    const string SpeedWords = "flask of speed potion faster run attack aim bow shun blue flames set flaskofspeed recipe blue petal horsetail mix built in";
    const string KiWords = "flask of ki potion ki meter refill fill magic green flames set flaskofki built in";
    const string IronWords = "flask of iron skin potion armor armour less damage defense defence tank orange flames set flaskofironskin built in";
    const string StepWords = "shadow step blink teleport dash jump ahead meters item set shadowstep built in";

    /// <summary>
    /// The built-in Snowballs mod's row: what the game's console does with snow piles and snowballs, on or off
    /// (<c>snowballs_mod</c>; the game hears it as MN_SNOWBALLS). Only for Modded: Vanilla has none, Vanilla++ always has them.
    /// </summary>
    static Control SnowballsRow(MainWindow w, bool on) => BuiltInRow(w, on, "❄", "Snowballs",
        "Snow piles and snowballs: type snowpile in the console, take snowballs from the pile and throw them at samurai.",
        "snowballs_mod", MiniNinjas.Launcher.Api.SnowballsMod);

    /// <summary>
    /// The built-in Vanilla Enhanced mod's row (the author 2026-12-21): the game's own things looking a little better, made in
    /// the level files at the Launch (<c>enhanced_mod</c>; MiniNinjas.Mods.Potions). Vanilla++ always has it.
    /// </summary>
    static Control EnhancedRow(MainWindow w, bool on) => BuiltInRow(w, on, "⚗", "Vanilla Enhanced",
        "The game's own things, a little better: the Flask of Strong Ginseng is yellow, and seven potions have models of their own, on the ground and in the hand: a sake gourd, a toadstool bottle, a fizzing jug, a koi, a bottle with a shield, a caged crystal and a burning flask.",
        "enhanced_mod", MiniNinjas.Launcher.Api.EnhancedMod);

    /// <summary>A mod that is the launcher's own: no file, nothing to move or take out, a tick kept in the config.</summary>
    static Control BuiltInRow(MainWindow w, bool on, string icon, string title, string what, string configKey, Func<bool> isOn)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*") };
        if (ShowThumbs(w))
        {
            var thumb = new Border
            {
                Width = 28, Height = 28, CornerRadius = new CornerRadius(5), Background = Brush.Parse("#0FFFFFFF"),
                Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = icon, FontSize = 16, Foreground = Brush.Parse("#E6FFFFFF"),
                                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            grid.Children.Add(thumb);
        }
        var tick = new CheckBox { IsChecked = on, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        tick.IsCheckedChanged += (_, _) =>
        {
            bool want = tick.IsChecked == true;
            if (isOn() == want) return;
            w.Config[configKey] = want;
            w.SaveConfig();
            w.SetStatus($"{(want ? "On" : "Off")}: {title}" + (w.PlayModeKey == "modded" ? " (from the next Launch)" : " (for Modded: "
                        + MainWindow.PlayModes.First(p => p.Key == w.PlayModeKey).Name + " decides by itself)"));
            w.RefreshTab();
        };
        Grid.SetColumn(tick, 1);
        grid.Children.Add(tick);

        var line = new WrapPanel { Orientation = Orientation.Horizontal };
        var name = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
        name.Classes.Add("mname");
        line.Children.Add(name);
        line.Children.Add(Badge("built in", ""));
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(line);
        var desc = new TextBlock
        {
            Text = what,
            Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        desc.Classes.Add("mdesc");
        stack.Children.Add(desc);
        Grid.SetColumn(stack, 2);
        grid.Children.Add(stack);

        var border = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = Brush.Parse("#0AFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 8),
            Child = grid,
        };
        // click anywhere on the row to switch it (as the other rows)
        border.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || OverControl(e.Source)) return;
            tick.IsChecked = tick.IsChecked != true;
        };
        return border;
    }

    /// <summary>
    /// One row, as the page builds it: tick, then the name line, then the description, then the
    /// little column of buttons.
    /// </summary>
    /// <remarks>
    /// ⚠ THE VERSION AND AUTHOR BELONG ON THE NAME LINE, not in a column of their own: the page
    /// writes them as .mver spans straight after the name, and the badges follow them. Putting
    /// them in a separate column was my invention and read as a different interface.
    /// </remarks>
    /// <param name="up">Where ▲ moves it (a mod in a pack: the pack's mod before it); -2 = the one before in the list.</param>
    static Control ModRow(MainWindow w, JsonObject mod, string filename, bool on, int index, int up = -2, int down = -2)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto") };

        // the page's .mthumb: 28px, radius 5, to the left of the tick, and only when the mod has a
        // picture to show. Settings decides whether the column appears at all.
        if (ShowThumbs(w))
        {
            var thumb = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(5),
                Background = Brush.Parse("#0FFFFFFF"),
                Margin = new Thickness(0, 0, 10, 0),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = mod["has_thumb"] is JsonValue hv && hv.TryGetValue<bool>(out var h) && h,
            };
            var img = new Image { Stretch = Stretch.UniformToFill };
            thumb.Child = img;
            // ⚠ ALSO ASK WHEN THE MOD HAS NO PICTURE YET BUT CAME FROM GAMEBANANA. Mods
            // downloaded before the picture was stored at install time have none inside them, and
            // asking only when one is already there would mean they never get one.
            if (thumb.IsVisible || (mod["gb_profile_url"]?.ToString() ?? "").Length > 0)
                _ = FillModThumb(w, img, thumb, filename);
            grid.Children.Add(thumb);
        }

        var tick = new CheckBox { IsChecked = on, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        tick.IsCheckedChanged += (_, _) =>
        {
            // ⚠ ACT ONLY ON A REAL CHANGE. A tick box can raise this while the panel is being
            // attached or torn down; comparing with the config makes that a no-op.
            bool want = tick.IsChecked == true;
            if (w.EnabledMods().Contains(filename) == want) return;
            // ⚠ A MOD WITH CODE OF ITS OWN IS A PROGRAM ON THIS PC: it goes on only after a yes (once per mod)
            if (want && Flag(mod, "has_code") && !Flag(mod, "code_allowed"))
            {
                tick.IsChecked = false;
                ConfirmCode(w, mod, filename);
                return;
            }
            w.SetEnabled(filename, want);
            w.SetStatus($"{(want ? "On" : "Off")}: {mod["name"]?.ToString() ?? filename}");
        };
        Grid.SetColumn(tick, 1);
        grid.Children.Add(tick);

        // the name line: name, then version and author in .mver, then the badges
        var line = new WrapPanel { Orientation = Orientation.Horizontal };
        var name = new TextBlock { Text = mod["name"]?.ToString() ?? filename, VerticalAlignment = VerticalAlignment.Center };
        name.Classes.Add("mname");
        line.Children.Add(name);

        if (mod["version"]?.ToString() is { Length: > 0 } ver) line.Children.Add(Mver("v" + ver));
        if (mod["author"]?.ToString() is { Length: > 0 } auth) line.Children.Add(Mver("by " + auth));
        foreach (var b in Badges(mod)) line.Children.Add(b);
        if (mod["update"]?.ToString() is { Length: > 0 } upd)
            line.Children.Add(UpdateButton(w, filename, mod["name"]?.ToString() ?? filename, upd));

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(line);
        var descText = OneLine(mod["desc"]?.ToString() ?? "");
        if (descText.Length > 0)
        {
            var desc = new TextBlock { Text = descText, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            desc.Classes.Add("mdesc");
            stack.Children.Add(desc);
        }
        if (GuessLine(w, mod, filename) is { } guess) stack.Children.Add(guess);
        Grid.SetColumn(stack, 2);
        grid.Children.Add(stack);

        // ── a mod that came from GameBanana says so, on the right ──────────────────────────
        //
        // The menu has the same link, but a download is worth crediting where it can be seen
        // without opening anything.
        if (mod["gb_profile_url"]?.ToString() is { Length: > 0 } rowGb)
        {
            var view = Link("View on GameBanana", () => Call(() => w.Api.open_url(rowGb), w, "open"));
            view.Margin = new Thickness(10, 0, 4, 0);
            view.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(view, 3);
            grid.Children.Add(view);
        }

        // the page's .marr: a menu and the two buttons that decide which mod wins
        var arrows = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var more = MarrButton("⋯");
        more.Flyout = ModMenu(w, mod, filename);
        arrows.Children.Add(more);
        foreach (var (glyph, target) in new[] { ("▲", up == -2 ? index - 1 : up), ("▼", down == -2 ? index + 1 : down) })
        {
            int to = target;
            var a = MarrButton(glyph);
            a.IsEnabled = to >= 0;
            a.Click += (_, _) => w.MoveMod(index, to);
            arrows.Children.Add(a);
        }
        Grid.SetColumn(arrows, 4);
        grid.Children.Add(arrows);

        var border = new Border
        {
            // ⚠ TRANSPARENT, NOT UNSET. A Border with no Background is invisible to hit-testing
            // in Avalonia, so the row never saw a click at all — which is why clicking the row did
            // nothing and right-clicking it opened no menu. Only the tick and the small buttons,
            // which paint their own background, were reachable.
            Background = Brushes.Transparent,
            BorderBrush = Brush.Parse("#0AFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 8),
            Child = grid,
            // right-click anywhere on the row opens the same menu as the dots
            ContextFlyout = ModMenu(w, mod, filename),
        };

        // ── click anywhere to switch the mod on or off ─────────────────────────────────
        //
        // ⚠ EXCEPT WHEN THE CLICK LANDED ON SOMETHING THAT ALREADY DOES SOMETHING. The tick box
        // toggles itself, and the dots, the arrows and the GameBanana link have their own jobs;
        // without this, clicking the up arrow would also flip the mod on.
        bool dragged = false;
        Point press = default;
        border.PointerPressed += (_, e) =>
        {
            dragged = false;
            press = e.GetPosition(border);
        };
        border.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || dragged) return;
            if (OverControl(e.Source)) return;
            tick.IsChecked = tick.IsChecked != true;
        };

        // ── hold and drag a row to move it ─────────────────────────────────────────
        //
        // Order decides which mod wins, so dragging one up the list is the direct way to say it.
        // A few pixels of movement is what separates a drag from a click.
        border.PointerMoved += async (_, e) =>
        {
            if (dragged || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
            var now = e.GetPosition(border);
            if (Math.Abs(now.X - press.X) < 5 && Math.Abs(now.Y - press.Y) < 5) return;
            dragged = true;
            border.Opacity = 0.45;
            var data = new DataObject();
            data.Set(ModOrderFormat, index);
            try { await DragDrop.DoDragDrop(e, data, DragDropEffects.Move); }
            catch { }
            border.Opacity = 1;
        };

        DragDrop.SetAllowDrop(border, true);
        border.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            bool ours = e.Data.Contains(ModOrderFormat);
            e.DragEffects = ours ? DragDropEffects.Move : DragDropEffects.None;
            // a line under the row being hovered, so the drop lands where it looks like it will
            border.BorderBrush = Brush.Parse(ours ? "#FF2F81F7" : "#0AFFFFFF");
            border.BorderThickness = new Thickness(0, 0, 0, ours ? 2 : 1);
            e.Handled = true;
        });
        border.AddHandler(DragDrop.DragLeaveEvent, (_, _) =>
        {
            border.BorderBrush = Brush.Parse("#0AFFFFFF");
            border.BorderThickness = new Thickness(0, 0, 0, 1);
        });
        border.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            border.BorderBrush = Brush.Parse("#0AFFFFFF");
            border.BorderThickness = new Thickness(0, 0, 0, 1);
            if (e.Data.Get(ModOrderFormat) is int from && from != index) w.MoveMod(from, index);
            e.Handled = true;
        });

        return border;
    }

    /// <summary>A search box, with its text where the eye expects it.</summary>
    /// <remarks>
    /// ⚠ AVALONIA PUTS A TEXTBOX'S CONTENT AT THE TOP. Padding cannot fix that - the text and
    /// the watermark both sat high in the box, which is what "search is not centred" was. The
    /// knob is VerticalContentAlignment, and the height has to be fixed or centring has nothing
    /// to centre within.
    /// </remarks>
    internal static TextBox SearchBox(string text, string watermark, double width, double radius)
    {
        var box = new TextBox
        {
            Text = text,
            Watermark = watermark,
            FontSize = 12.5,
            Height = 30,
            MinHeight = 30,
            Background = Brush.Parse("#0FFFFFFF"),
            Foreground = Brush.Parse("#DDDDDDDD"),
            BorderBrush = Brush.Parse("#1AFFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius),
            Padding = new Thickness(10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (width > 0) box.Width = width;
        else box.HorizontalAlignment = HorizontalAlignment.Stretch;
        return box;
    }

    /// <summary>The clipboard format a dragged row carries: just its place in the list.</summary>
    const string ModOrderFormat = "mini-ninjas/mod-index";

    /// <summary>Settings' mod-picture switch. Absent means on, as the page has it.</summary>
    static bool ShowThumbs(MainWindow w) =>
        w.Config["show_mod_thumbs"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;

    /// <summary>
    /// Did this click land on something that already does something of its own?
    /// </summary>
    /// <remarks>
    /// Walks up from whatever was hit to the row. A tick box, the dots, the arrows and any other
    /// clickable thing answer yes, so the row's own click handler leaves it alone.
    /// </remarks>
    static bool OverControl(object? source)
    {
        var v = source as Visual;
        while (v is not null)
        {
            if (v is Button || v is CheckBox || v is MenuItem || v is TextBox) return true;
            if (v is Border b && b.Child is Grid) return false;        // reached the row itself
            v = v.GetVisualParent();
        }
        return false;
    }

    /// <summary>Loads one mod's picture; hides its frame if the mod turns out to have none.</summary>
    static async Task FillModThumb(MainWindow w, Image img, Border frame, string filename)
    {
        try
        {
            var res = Obj(await w.Api.get_mod_thumb(filename));
            if (Ok(res) && res?["data_uri"]?.ToString() is { Length: > 0 } uri)
            {
                var comma = uri.IndexOf(',');
                var bytes = Convert.FromBase64String(comma >= 0 ? uri[(comma + 1)..] : uri);
                img.Source = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(bytes));
                frame.IsVisible = true;     // it may have been hidden: the picture was fetched just now
                return;
            }
        }
        catch { }
        frame.IsVisible = false;
    }

    /// <summary>A .mver span: the version and author that sit beside a mod's name.</summary>
    static TextBlock Mver(string text) => new()
    {
        Text = text,
        Foreground = Brush.Parse("#59FFFFFF"),
        FontSize = 12,
        Margin = new Thickness(6, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>
    /// The page's badges, in the page's order.
    /// </summary>
    /// <remarks>
    /// .mbadge is 10px/700 on rgba(255,255,255,.09); .cmd is the blue one, .cmd.off the greyed
    /// one, .newer the amber warning. The order is the order the page concatenates them in.
    /// </remarks>
    static List<Control> Badges(JsonObject mod)
    {
        var outp = new List<Control>();

        bool needsNewer = mod["needs_newer"] is JsonValue nv && nv.TryGetValue<bool>(out var n) && n;
        if (needsNewer)
            outp.Add(Badge("⚠ made for v" + (mod["min_launcher"]?.ToString() ?? "?"), "newer"));

        if (mod["studio_version"]?.ToString() is { Length: > 0 } sv)
            outp.Add(Badge("Mod Studio v" + sv, ""));

        // a prebaked level from an older level template/builder (LevelMod.Outdated): rebake it
        if (mod["levels_outdated"] is JsonArray { Count: > 0 })
            outp.Add(Badge("⚠ rebake levels", "newer"));

        var levels = mod["levels"];
        int levelCount = levels is JsonArray la ? la.Count
                       : levels is JsonValue lv && lv.TryGetValue<int>(out var li) ? li : 0;
        if (levelCount > 0)
        {
            string label = levelCount.ToString() + " levels";
            if (levels is JsonArray arr && arr.Count == 1 && arr[0]?["name"]?.ToString() is { Length: > 0 } one)
                label = one;
            else if (levelCount == 1) label = "1 level";
            outp.Add(Badge(label, ""));
        }

        // the game's sounds it has new ones for (Mod Studio's Audio tab)
        if (mod["sounds"] is JsonValue snv && snv.TryGetValue<int>(out var sn) && sn > 0)
            outp.Add(Badge(sn == 1 ? "♪ 1 new sound" : $"♪ {sn} new sounds", ""));

        bool hasConsole = mod["has_console"] is JsonValue hv && hv.TryGetValue<bool>(out var h) && h;
        if (hasConsole)
        {
            bool cmdOn = mod["console_enabled"] is JsonValue cv && cv.TryGetValue<bool>(out var c) && c;
            outp.Add(Badge("⌨ commands" + (cmdOn ? "" : " (off)"), cmdOn ? "cmd" : "cmdoff"));
        }

        if (Flag(mod, "has_code"))
            outp.Add(Badge("⚙ runs its own code" + ((mod["code_needs"]?.ToString() ?? "") is { Length: > 0 } nd ? " (" + nd + ")" : ""), "newer"));

        bool hasBake = mod["has_bake"] is JsonValue bv && bv.TryGetValue<bool>(out var b) && b;
        if (hasBake)
        {
            bool stale = mod["bake_stale"] is JsonValue stv && stv.TryGetValue<bool>(out var st) && st;
            outp.Add(Badge("⚡ pre-baked" + (stale ? " (stale)" : ""), stale ? "newer" : ""));
        }

        if ((mod["format"]?.ToString() ?? "") == "texmod-tpf")
            outp.Add(Badge("Texmod", "cmd"));

        return outp;
    }

    static Control Badge(string text, string kind)
    {
        var (back, fore) = kind switch
        {
            "cmd" => ("#472D6FA0", "#FF8FC4EA"),
            "cmdoff" => ("#0FFFFFFF", "#4DFFFFFF"),
            "newer" => ("#47D69A34", "#FFE8BD6A"),
            _ => ("#17FFFFFF", "#80FFFFFF"),
        };
        return new Border
        {
            Background = Brush.Parse(back),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 1),
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                Foreground = Brush.Parse(fore),
                FontSize = 10,
                FontWeight = FontWeight.Bold,
            },
        };
    }

    /// <summary>One of the page's .marr buttons: 20x16, barely there until hovered.</summary>
    static Button MarrButton(string glyph) => new()
    {
        Content = glyph,
        Width = 20,
        Height = 16,
        Padding = new Thickness(0),
        FontSize = 9,
        Background = Brush.Parse("#12FFFFFF"),
        Foreground = Brush.Parse("#66FFFFFF"),
        BorderThickness = new Thickness(0),
        CornerRadius = new CornerRadius(3),
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
    };

    /// <summary>
    /// The per-mod menu, with the items openModMenu builds and the conditions it builds them under.
    /// </summary>
    /// <remarks>
    /// ⚠ SOME OF THESE REACH A STUB. set_mod_console, bake_mod and delete_mod_bake answer
    /// "not needed" or nothing in this backend, exactly as they do in the HTML interface. They are
    /// here because the page has them, and each reports whatever the backend actually says.
    /// </remarks>
    static MenuFlyout ModMenu(MainWindow w, JsonObject mod, string filename)
    {
        var menu = new MenuFlyout();
        bool Flag(string key) => mod[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        // the page heads the menu with the mod's name
        menu.Items.Add(new MenuItem
        {
            Header = mod["name"]?.ToString() ?? filename,
            IsEnabled = false,
        });

        bool hasConsole = Flag("has_console");
        bool editable = Flag("console_editable");
        if (hasConsole && editable)
        {
            bool cmdOn = Flag("console_enabled");
            menu.Items.Add(Item((cmdOn ? "Disable" : "Enable") + " console commands", () =>
            {
                var r = Obj(Call(() => w.Api.set_mod_console(filename, null, !cmdOn), w, "change the commands"));
                w.SetStatus(Ok(r) ? "Console commands " + (cmdOn ? "disabled." : "enabled.")
                                  : r?["error"]?.ToString() ?? "That could not be changed.");
                w.LoadState();
                w.RefreshTab();
            }));
            menu.Items.Add(Item("Edit console commands…", () => ConsoleEdit(w, mod, filename)));
        }
        else if (editable)
        {
            menu.Items.Add(Item("Add console commands…", () => ConsoleEdit(w, mod, filename)));
        }
        else if (hasConsole)
        {
            menu.Items.Add(new MenuItem
            {
                Header = "⌨ has commands (baked — not editable)",
                IsEnabled = false,
            });
        }

        if (Flag("has_sword"))
            menu.Items.Add(Item("Options…", () => ModelOptions(w, mod, filename)));

        menu.Items.Add(Item("About", () => AboutMod(w, mod, filename)));

        if (mod["gb_profile_url"]?.ToString() is { Length: > 0 } gbUrl)
            menu.Items.Add(Item("View on GameBanana", () => Call(() => w.Api.open_url(gbUrl), w, "open")));

        if ((mod["format"]?.ToString() ?? "") == "studio-declarative-1")
        {
            bool baked = Flag("has_bake");
            menu.Items.Add(Item((baked ? "Rebake" : "Bake") + "…", () =>
            {
                var r = Obj(Call(() => w.Api.bake_mod(filename), w, "bake"));
                w.SetStatus(Ok(r) ? "Baked." : r?["error"]?.ToString() ?? "Baking is not needed in this launcher.");
            }));
            if (baked)
                menu.Items.Add(Item("Delete bake", () =>
                {
                    var r = Obj(Call(() => w.Api.delete_mod_bake(filename), w, "delete the bake"));
                    w.SetStatus(Ok(r) ? "Bake deleted." : r?["error"]?.ToString() ?? "That did not work.");
                    w.LoadState();
                    w.RefreshTab();
                }));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(DeleteItem(w, mod, filename));
        return menu;
    }

    internal static MenuItem Item(string header, Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        return item;
    }

    /// <summary>The page's About box: seven rows, the description, and the version warning.</summary>
    static void AboutMod(MainWindow w, JsonObject mod, string filename)
    {
        string Row(string key) => mod[key]?.ToString() is { Length: > 0 } v ? v : "—";
        var rows = new (string K, string V)[]
        {
            ("Mod name", mod["name"]?.ToString() is { Length: > 0 } nm ? nm : "(unnamed)"),
            ("File", filename.Length > 0 ? filename : "—"),
            ("Version", Row("version")),
            ("Author", Row("author")),
            // ⚠ NAME THE KIND OF MOD, not just a version number. A Texmod pack carries no
            // studio version at all, so this read "—" for every .tpf and said nothing about what
            // the file actually is.
            ("Made with",
             mod["studio_version"]?.ToString() is { Length: > 0 } sv ? "Mod Studio v" + sv
             : (mod["format"]?.ToString() ?? "") == "texmod-tpf" ? "Texmod texture pack"
             : "—"),
            ("Kind",
             (mod["format"]?.ToString() ?? "") == "texmod-tpf"
                 ? "Texmod texture pack — textures swapped as the game asks for them"
                 : mod["studio_version"]?.ToString() is { Length: > 0 }
                     ? "Mod Studio export — installed into the game's files"
                     : "Mod package"),
            ("Needs launcher", mod["min_launcher"]?.ToString() is { Length: > 0 } ml ? "v" + ml : "not stated"),
            ("Made with launcher", mod["made_with_launcher"]?.ToString() is { Length: > 0 } mw ? "v" + mw : "not stated"),
        };

        var body = new StackPanel { Spacing = 7 };
        foreach (var (k, v) in rows)
        {
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*") };
            line.Children.Add(new TextBlock { Text = k, FontSize = 12, Foreground = Brush.Parse("#66FFFFFF") });
            var val = new TextBlock { Text = v, FontSize = 12, Foreground = Brush.Parse("#E0FFFFFF"), TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(val, 1);
            line.Children.Add(val);
            body.Children.Add(line);
        }
        if (mod["desc"]?.ToString() is { Length: > 0 } desc)
            body.Children.Add(new TextBlock
            {
                Text = desc,
                FontSize = 12,
                Foreground = Brush.Parse("#8CFFFFFF"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
        if (mod["levels_outdated"] is JsonArray { Count: > 0 } stale)
            body.Children.Add(new TextBlock
            {
                Text = "⚠ This mod's levels were baked with an older Mod Studio: "
                     + string.Join("; ", stale.Select(x => x?.ToString())) + ". They still play as baked — "
                     + "to get the improvements, open the mod's project in Mod Studio (it is inside the mod) and export it again, or unbake the levels so the launcher builds them.",
                FontSize = 12,
                Foreground = Brush.Parse("#FFE8BD6A"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
        bool needsNewer = mod["needs_newer"] is JsonValue nv && nv.TryGetValue<bool>(out var nb) && nb;
        if (needsNewer)
            body.Children.Add(new TextBlock
            {
                Text = "⚠ This mod was made for a newer launcher (v" + (mod["min_launcher"]?.ToString() ?? "?")
                     + "). Some features may not work.",
                FontSize = 12,
                Foreground = Brush.Parse("#FFE8BD6A"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });

        Box(w, mod["name"]?.ToString() ?? filename, body, 520, 360);
    }

    /// <summary>The page's model options: the two sword choices, for a mod that replaces one.</summary>
    static void ModelOptions(MainWindow w, JsonObject mod, string filename)
    {
        var body = new StackPanel { Spacing = 10 };
        foreach (var (key, label) in new[]
                 {
                     ("hiro_sword", "Replace Hiro's sword"),
                     ("enemy_sword", "Replace the enemies' swords"),
                 })
        {
            bool on = mod[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            var box = new CheckBox { Content = label, IsChecked = on, Foreground = Brush.Parse("#E0FFFFFF") };
            var k = key;
            box.IsCheckedChanged += (_, _) =>
            {
                mod[k] = box.IsChecked == true;
                w.SetStatus(label + (box.IsChecked == true ? ": on" : ": off"));
            };
            body.Children.Add(box);
        }
        Box(w, "Options — " + (mod["name"]?.ToString() ?? filename), body, 420, 220);
    }

    /// <summary>The console-commands editor the page opens for a mod.</summary>
    static void ConsoleEdit(MainWindow w, JsonObject mod, string filename)
    {
        var got = Obj(Call(() => w.Api.get_mod_console(filename), w, "read the commands"));
        var text = new TextBox
        {
            Text = got?["text"]?.ToString() ?? "",
            AcceptsReturn = true,
            Height = 180,
            Watermark = "one command per line, e.g.\nmax_fps 120\nglow sword off",
            Background = Brush.Parse("#2E000000"),
            Foreground = Brush.Parse("#E0FFFFFF"),
            BorderBrush = Brush.Parse("#17FFFFFF"),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
        };
        bool enabled = got?["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var e) && e;
        var run = new CheckBox { Content = "Run these commands when the game loads", IsChecked = enabled, Foreground = Brush.Parse("#E0FFFFFF") };

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(run);
        body.Children.Add(text);

        var save = new Button { Content = "Save", Background = Brush.Parse("#276B0D"), Foreground = Brushes.White, Padding = new Thickness(16, 6), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        row.Children.Add(save);
        body.Children.Add(row);

        var win = Box(w, "Console commands — " + (mod["name"]?.ToString() ?? filename), body, 560, 340);
        save.Click += (_, _) =>
        {
            var r = Obj(Call(() => w.Api.set_mod_console(filename, text.Text ?? "", run.IsChecked == true), w, "save the commands"));
            w.SetStatus(Ok(r) ? "Commands saved." : r?["error"]?.ToString() ?? "Those could not be saved.");
            w.LoadState();
            w.RefreshTab();
            win.Close();
        };
    }

    /// <summary>A small modal in the launcher's colours, for the boxes the page opens.</summary>
    static Window Box(MainWindow w, string title, Control body, int width, int height)
    {
        var win = new Window
        {
            Title = title,
            Width = width,
            Height = height,
            Background = Brush.Parse("#14161A"),
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new ScrollViewer { Content = body, Margin = new Thickness(20) },
        };
        _ = win.ShowDialog(w);
        return win;
    }

    /// <remarks>
    /// ⚠ DELETING ASKS FIRST. The page opens a confirm box; here the menu item is the first
    /// step and the second click is the confirmation, so nothing is removed by one stray click.
    /// </remarks>
    static MenuItem DeleteItem(MainWindow w, JsonObject mod, string filename)
    {
        var item = new MenuItem { Header = "Delete mod…" };
        item.Click += (_, _) => ConfirmDelete(w, mod, filename);
        return item;
    }

    /// <summary>
    /// The page's confirm box: a window in the middle of the screen, Cancel or Delete.
    /// </summary>
    /// <remarks>
    /// ⚠ A MENU ITEM THAT RENAMES ITSELF IS NOT A CONFIRMATION. That is what this was, and it
    /// asked inside a menu that closes on the first click — so the question was easy to miss and
    /// the answer was easy to give by accident. Deleting a file deserves a window that says what
    /// will go and offers a way out.
    /// </remarks>
    static void ConfirmDelete(MainWindow w, JsonObject mod, string filename)
    {
        var body = new StackPanel { Spacing = 14 };
        body.Children.Add(new TextBlock
        {
            Text = "Delete this mod?",
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#EDFFFFFF"),
        });
        body.Children.Add(new TextBlock
        {
            Text = (mod["name"]?.ToString() ?? filename) + "\n" + filename
                 + "\n\nThe file is removed from your mods folder. The game itself is not touched.",
            FontSize = 12,
            Foreground = Brush.Parse("#8CFFFFFF"),
            TextWrapping = TextWrapping.Wrap,
        });

        var cancel = new Button
        {
            Content = "Cancel",
            Background = Brush.Parse("#12FFFFFF"),
            Foreground = Brush.Parse("#CCFFFFFF"),
            BorderBrush = Brush.Parse("#21FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(18, 7),
        };
        var del = new Button
        {
            Content = "Delete",
            Background = Brush.Parse("#FF8C2F2F"),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(18, 7),
            FontWeight = FontWeight.SemiBold,
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
        };
        row.Children.Add(cancel);
        row.Children.Add(del);
        body.Children.Add(row);

        var win = new Window
        {
            Title = "Delete mod",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            Background = Brush.Parse("#14161A"),
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false,
            Content = new Border { Padding = new Thickness(20), Child = body },
        };
        cancel.Click += (_, _) => win.Close();
        del.Click += (_, _) =>
        {
            var res = Obj(Call(() => w.Api.delete_mod(filename), w, "delete"));
            w.SetStatus(Ok(res) ? "Deleted " + filename : res?["error"]?.ToString() ?? "That did not delete.");
            w.LoadState();
            w.RefreshTab();
            win.Close();
        };
        _ = win.ShowDialog(w);
    }

    static bool Flag(JsonObject mod, string key) => mod[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// The warning before a mod with code of its own is turned on for the first time (CodeMods).
    /// </summary>
    /// <remarks>
    /// The author 2026-12-13: "we should probably add a warning for mods that uses custom code". A mod's own
    /// program can do anything a program can do, so it says that plainly and asks once per mod.
    /// </remarks>
    /// <param name="allowed">What to do once allowed; null = turn the mod on (the Mods tab's tick).</param>
    internal static void ConfirmCode(MainWindow w, JsonObject mod, string filename, Action? allowed = null)
    {
        var name = mod["name"]?.ToString() ?? filename;
        var needs = mod["code_needs"]?.ToString() ?? "";
        var body = new StackPanel { Spacing = 14 };
        body.Children.Add(new TextBlock
        {
            Text = "This mod runs its own code",
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#FFE8BD6A"),
        });
        body.Children.Add(new TextBlock
        {
            Text = name + "\n" + filename
                 + "\n\nThis mod comes with a program of its own (or a DLL), made by whoever made the mod. "
                 + "When you press Launch it runs on your PC next to the game, and it can do anything a "
                 + "program can do, not only change the game."
                 + "\n\nOnly turn it on if you trust where it came from. You are asked once for each mod."
                 + (needs.Equals("python", StringComparison.OrdinalIgnoreCase)
                    ? "\n\nIt is written in Python. If Python is not on this PC, Fixes → Install Python adds it."
                    : ""),
            FontSize = 12,
            Foreground = Brush.Parse("#8CFFFFFF"),
            TextWrapping = TextWrapping.Wrap,
        });

        var cancel = new Button
        {
            Content = "Cancel",
            Background = Brush.Parse("#12FFFFFF"),
            Foreground = Brush.Parse("#CCFFFFFF"),
            BorderBrush = Brush.Parse("#21FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(18, 7),
        };
        var allow = new Button
        {
            Content = "Allow and turn on",
            Background = Brush.Parse("#FF8A5A12"),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(18, 7),
            FontWeight = FontWeight.SemiBold,
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
        };
        row.Children.Add(cancel);
        row.Children.Add(allow);
        body.Children.Add(row);

        var win = new Window
        {
            Title = "Mod with code",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            Background = Brush.Parse("#14161A"),
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false,
            Content = new Border { Padding = new Thickness(20), Child = body },
        };
        cancel.Click += (_, _) => win.Close();
        allow.Click += (_, _) =>
        {
            var res = Obj(Call(() => w.Api.allow_code(filename, true), w, "allow the mod's code"));
            win.Close();
            if (!Ok(res)) { w.SetStatus(res?["error"]?.ToString() ?? "That mod could not be allowed."); return; }
            mod["code_allowed"] = true;
            if (allowed is not null) { allowed(); return; }
            w.SetEnabled(filename, true);
            w.SetStatus("On: " + name);
            w.LoadState();
            w.RefreshTab();
        };
        _ = win.ShowDialog(w);
    }

    /// <summary>Does this mod answer to what was typed? Name, description, author, file name.</summary>
    static bool Matches(JsonObject mod, string filename, string needle)
    {
        needle = needle.Trim();
        if (needle.Length == 0) return true;
        foreach (var field in new[] { "name", "desc", "author", "filename" })
        {
            var v = field == "filename" ? filename : mod[field]?.ToString() ?? "";
            if (v.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static string OneLine(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 160 ? s[..160] + "…" : s;
    }

    // ── BROWSE ──────────────────────────────────────────────────────────────────────────────
    static string _gbSearch = "";
    static string _gbCategory = "";
    static bool _gbLiked;

    /// <summary>Browse, showing only the mods the player liked (the profile's "Liked").</summary>
    internal static void ShowLiked(MainWindow w)
    {
        _gbLiked = true;
        _gbCategory = "";
        w.ShowTab(Array.IndexOf(MainWindow.TabNames, "BROWSE"));
    }

    static Control Browse(MainWindow w)
    {
        var list = new StackPanel();
        list.Children.Add(Empty("Loading from GameBanana…"));

        // the page's #gbsearch: a bar of its own, the full width of the panel, above the
        // categories - not a pill parked at the end of the category row
        var search = SearchBox(_gbSearch, "Search mods…", 0, 6);
        search.KeyUp += (_, _) =>
        {
            if ((search.Text ?? "") == _gbSearch) return;
            _gbSearch = search.Text ?? "";
            w.RefreshTab();
        };

        // .gbsearch: padding 10px 14px 0, then #gbcats, then the list
        var searchStrip = new Border { Padding = new Thickness(14, 10, 14, 0), Child = search };

        var cats = new WrapPanel();
        var catStrip = new Border
        {
            BorderBrush = Brush.Parse("#0DFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 8),
            Child = cats,
        };
        var dock = new DockPanel();
        DockPanel.SetDock(searchStrip, Dock.Top);
        DockPanel.SetDock(catStrip, Dock.Top);
        dock.Children.Add(searchStrip);
        dock.Children.Add(catStrip);
        dock.Children.Add(Scroll(list));
        Control body = dock;
        var card = Card("BROWSE GAMEBANANA", body,
            Link("↻ Refresh", () => w.RefreshTab()),
            Link("Open on GameBanana",
                 () => Call(() => w.Api.open_url("https://gamebanana.com/games/16519"), w, "open")));

        // ⚠ THE FEED IS FETCHED, SO THE PANEL EXISTS FIRST AND FILLS IN. Building it after the
        // await would leave the window blank for as long as GameBanana takes to answer.
        _ = FillBrowse(w, list, cats);
        return card;
    }

    /// <summary>♡ Like / ♥ Liked on a Browse row: kept with the account, changed in place (no new fetch).</summary>
    static Button LikePill(MainWindow w, JsonObject gb)
    {
        var id = gb["id"]?.ToString() ?? "";
        var name = gb["name"]?.ToString() ?? "";
        Button? b = null;
        void Dress(bool on)
        {
            b!.Content = on ? "♥ Liked" : "♡ Like";
            b.Classes.Set("on", on);
            if (on) b.Foreground = Brush.Parse("#FF8FA3"); else b.ClearValue(Button.ForegroundProperty);
        }
        b = Pill("", false, async () =>
        {
            var acc = w.Api.Accounts;
            if (acc.Me is null)
            {
                w.SetStatus("Log in to like mods.");
                await new LoginDialog(w).ShowDialog(w);
                if (acc.Me is null) return;
            }
            bool now = !acc.Liked(id);
            if (!acc.Like(id, now, name, gb["author"]?.ToString() ?? "", gb["category"]?.ToString() ?? "",
                          gb["profile_url"]?.ToString() ?? "", gb["thumb"]?.ToString() ?? ""))
            {
                w.SetStatus(acc.PasswordLogin ? "That didn't work." : "Couldn't reach the accounts server. Try again in a moment.");
                return;
            }
            Dress(now);
            w.SetStatus(now ? "Liked " + name + ". It shows on your profile." : "Unliked " + name + ".");
        });
        b.Margin = new Thickness(8, 0, 0, 0);
        Dress(w.Api.Accounts.Liked(id));
        return b;
    }

    /// <summary>What to say after a download, which is not always a mod.</summary>
    /// <remarks>
    /// ⚠ A SHADING PACK NEVER REACHES THE MODS LIST. Saying "it is in your mods list" sent
    /// people looking in the wrong tab for something that had arrived perfectly well.
    /// </remarks>
    /// <summary>The Browse downloads going now (their GameBanana ids).</summary>
    static readonly HashSet<string> _installing = [];

    static string InstallSaid(JsonObject? res)
    {
        if (res?["kind"]?.ToString() == "pack")
            return $"Installed the pack {res["name"]}: {res["mods"]} mods, under one row in Mods. Press Show mods there to see them, or pick them in the Inventory."
                 + (res["adopted"] is JsonValue av && av.TryGetValue<int>(out var ad) && ad > 0
                     ? $" {ad} of them were in mods/ on their own already: those copies went to the Recycle Bin, and what was on or worn stays so." : "");
        if (res?["kind"]?.ToString() != "presets") return "Installed. It is in your mods list.";
        var added = (res["added"] as JsonArray)?.Count ?? 0;
        if (added == 0) return "That download had no shading presets in it.";
        var by = res["author"]?.ToString() ?? "";
        return $"Added {added} shading preset{(added == 1 ? "" : "s")}"
             + (by.Length > 0 ? " by " + by : "") + " — see the Shaders tab.";
    }

    static async Task FillBrowse(MainWindow w, StackPanel list, WrapPanel cats)
    {
        try
        {
            var r = Obj(await w.Api.gamebanana_list());
            list.Children.Clear();
            if (!Ok(r))
            {
                list.Children.Add(Empty("GameBanana could not be reached.\n" + (r?["error"]?.ToString() ?? "")));
                return;
            }
            var items = r?["items"]?.AsArray() ?? [];
            if (items.Count == 0) { list.Children.Add(Empty("Nothing came back from GameBanana.")); return; }

            // the category pills come from the feed, as the page's #gbcats does
            var seen = new List<string>();
            foreach (var it in items)
                if (it?["category"]?.ToString() is { Length: > 0 } c && !seen.Contains(c)) seen.Add(c);
            cats.Children.Clear();
            cats.Children.Add(Pill("All", _gbCategory.Length == 0 && !_gbLiked, () => { _gbCategory = ""; _gbLiked = false; w.RefreshTab(); }));
            cats.Children.Add(Pill("♥ Liked", _gbLiked, () => { _gbCategory = ""; _gbLiked = true; w.RefreshTab(); }));
            foreach (var c in seen)
            {
                var cat = c;
                cats.Children.Add(Pill(cat, _gbCategory == cat && !_gbLiked, () => { _gbCategory = cat; _gbLiked = false; w.RefreshTab(); }));
            }

            // ⚠ LIKED MODS ARE NOT ALL IN THE FEED (it holds only the newest), so the ones missing from it come
            // from what was kept when they were liked
            var acc = w.Api.Accounts;
            var rows = items.OfType<JsonObject>().ToList();
            if (_gbLiked)
            {
                var inFeed = rows.Select(x => x["id"]?.ToString() ?? "").ToHashSet();
                rows = [.. rows.Where(x => acc.Liked(x["id"]?.ToString() ?? ""))];
                foreach (var l in acc.MyLikes())
                    if (!inFeed.Contains(l.Id))
                        rows.Add(new JsonObject
                        {
                            ["id"] = l.Id, ["name"] = l.Name, ["author"] = l.Author, ["category"] = l.Category,
                            ["profile_url"] = l.Url, ["thumb"] = l.Thumb,
                        });
                if (rows.Count == 0)
                    list.Children.Add(Empty(acc.Me is null ? "Log in to like mods." : "You haven't liked any mods yet. Press ♡ Like on a mod you like."));
            }

            foreach (var gb in rows)
            {
                var cName = gb["category"]?.ToString() ?? "";
                if (_gbCategory.Length > 0 && cName != _gbCategory) continue;
                if (_gbSearch.Trim().Length > 0 &&
                    !(gb["name"]?.ToString() ?? "").Contains(_gbSearch.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    !(gb["author"]?.ToString() ?? "").Contains(_gbSearch.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

                // .gbthumb: the picture the feed gives us, 56x56. It is a remote URL, so the row
                // is built with the empty tile the page uses and fills in when the image lands.
                var tile = new Border
                {
                    Width = 56,
                    Height = 56,
                    CornerRadius = new CornerRadius(6),
                    Background = Brush.Parse("#0FFFFFFF"),
                    Margin = new Thickness(0, 0, 12, 0),
                    ClipToBounds = true,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                grid.Children.Add(tile);
                if (gb["thumb"]?.ToString() is { Length: > 0 } url) _ = FillThumb(tile, url);

                var name = new TextBlock { Text = gb["name"]?.ToString() ?? "(no name)" };
                name.Classes.Add("mname");
                var by = new TextBlock
                {
                    Text = string.Join("   ", new[]
                    {
                        gb["author"]?.ToString() is { Length: > 0 } a ? "by " + a : "",
                        gb["category"]?.ToString() ?? "",
                        gb["version"]?.ToString() is { Length: > 0 } v ? "v" + v : "",
                    }.Where(x => x.Length > 0)),
                    Margin = new Thickness(0, 1, 0, 0),
                };
                by.Classes.Add("mdesc");
                var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                stack.Children.Add(name);
                stack.Children.Add(by);
                Grid.SetColumn(stack, 1);
                grid.Children.Add(stack);

                var page = Link("Open page", () =>
                    Call(() => w.Api.open_url(gb["profile_url"]?.ToString() ?? ""), w, "open"));
                Grid.SetColumn(page, 2);
                grid.Children.Add(page);

                bool installed = (gb["installed_filename"]?.ToString() ?? "").Length > 0;
                bool hasUpdate = installed && gb["update"] is JsonValue uv && uv.TryGetValue<bool>(out var ub) && ub;
                // ⚠ A SHADING PACK IS NOT INSTALLED INTO mods/. It goes to the presets store, so
                // it has no filename to be found by - and the row went on offering Install after
                // every download, which looked like the download had done nothing.
                var packPresets = gb["installed_presets"] as JsonArray ?? [];
                bool inShaders = !installed && packPresets.Count > 0;
                var id = gb["id"]?.ToString() ?? "";
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                actions.Children.Add(LikePill(w, gb));
                var get = Pill(installed ? "Installed ✓" : inShaders ? "In Shaders ✓" : "⬇ Install",
                               installed || inShaders, async () =>
                {
                    if (installed || inShaders) return;
                    // ⚠ ONE DOWNLOAD PER MOD: a pack takes minutes, and a second click meant a second copy of it
                    if (!_installing.Add(id)) { w.SetStatus("That one is still downloading…"); return; }
                    w.SetStatus("Installing…");
                    JsonObject? res;
                    try { res = Obj(await w.Api.gamebanana_install(id)); }
                    finally { _installing.Remove(id); }
                    w.SetStatusLast(Ok(res) ? InstallSaid(res) : res?["error"]?.ToString() ?? "That did not install.");
                    w.LoadState();
                    w.RefreshTab();
                });
                get.Margin = new Thickness(8, 0, 0, 0);
                actions.Children.Add(get);
                // installed, and GameBanana has a newer file of it (ApiUpdates)
                if (hasUpdate)
                {
                    var updName = gb["name"]?.ToString() ?? "it";
                    var instId = gb["installed_filename"]?.ToString() ?? "";
                    Button? upd = null;
                    upd = Pill("⬆ Update", false, () => _ = UpdateMod(w, instId, updName, upd));
                    upd.Margin = new Thickness(6, 0, 0, 0);
                    actions.Children.Add(upd);
                }

                // the same Delete the page offers for a pack: it removes the presets it brought
                if (inShaders)
                {
                    int gbId = int.TryParse(id, out var gi) ? gi : 0;
                    var count = packPresets.Count;
                    var dropPack = Pill("🗑 Delete", false, () =>
                    {
                        var res = Obj(Call(() => w.Api.delete_gb_presets(gbId), w, "remove those presets"));
                        w.SetStatus(Ok(res)
                            ? $"Removed {count} preset{(count == 1 ? "" : "s")} from Shaders."
                            : res?["error"]?.ToString() ?? "Those presets could not be removed.");
                        w.RefreshTab();
                    });
                    dropPack.Margin = new Thickness(6, 0, 0, 0);
                    actions.Children.Add(dropPack);
                }

                // the page offers to remove it again from here, without going back to Mods
                if (installed)
                {
                    var fn = gb["installed_filename"]?.ToString() ?? "";
                    bool armed = false;
                    Button? drop = null;
                    drop = Pill("🗑 Delete", false, () =>
                    {
                        if (!armed)
                        {
                            armed = true;
                            drop!.Content = "Delete for good?";
                            w.SetStatus("Click again to remove " + fn + ".");
                            return;
                        }
                        var res = Obj(Call(() => w.Api.delete_mod(fn), w, "delete"));
                        w.SetStatus(Ok(res) ? "Removed " + fn : res?["error"]?.ToString() ?? "That did not delete.");
                        w.LoadState();
                        w.RefreshTab();
                    });
                    drop.Margin = new Thickness(6, 0, 0, 0);
                    actions.Children.Add(drop);
                }

                Grid.SetColumn(actions, 3);
                grid.Children.Add(actions);

                list.Children.Add(new Border
                {
                    BorderBrush = Brush.Parse("#0AFFFFFF"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(14, 8),
                    Child = grid,
                });
            }
        }
        catch (Exception e)
        {
            list.Children.Clear();
            list.Children.Add(Empty("GameBanana could not be reached.\n" + e.Message));
        }
    }

    // ── the pictures on the Browse rows ──────────────────────────────────────────────
    //
    // ⚠ FETCHED ONCE AND KEPT. The feed gives a URL, not an image, and the list is rebuilt every
    // time the tab is opened or a filter is clicked — without a cache that is a fresh download of
    // every thumbnail per click. Failures are silent on purpose: a missing picture leaves the
    // empty tile the page shows anyway, and a broken image is not worth an error line.
    static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(12) };
    static readonly Dictionary<string, Avalonia.Media.Imaging.Bitmap?> _thumbs = [];

    internal static async Task FillThumb(Border tile, string url)
    {
        try
        {
            Avalonia.Media.Imaging.Bitmap? bmp;
            lock (_thumbs)
            {
                if (_thumbs.TryGetValue(url, out bmp))
                {
                    if (bmp is not null) tile.Child = Fill(bmp);
                    return;
                }
            }
            var bytes = await _http.GetByteArrayAsync(url);
            using var ms = new MemoryStream(bytes);
            bmp = new Avalonia.Media.Imaging.Bitmap(ms);
            lock (_thumbs) _thumbs[url] = bmp;
            tile.Child = Fill(bmp);
        }
        catch
        {
            lock (_thumbs) _thumbs[url] = null;
        }
    }

    static Image Fill(Avalonia.Media.Imaging.Bitmap bmp) => new()
    {
        Source = bmp,
        Width = 56,
        Height = 56,
        Stretch = Stretch.UniformToFill,
    };

    // ── FEATURES ─────────────────────────────────────────────────────────────────────
    //
    // ⚠ THIS IS THE PAGE'S #shader-panel, ROW FOR ROW. The keys, the order and the wording are
    // its own; nothing here was decided by me. In particular the GAME FOLDER IS NOT ON THIS TAB —
    // the page keeps it in Settings, and putting a second copy here was an invention.
    //
    // .shader-row: 14px/16px padding, a 1px rgba(255,255,255,.04) rule under each,
    // .srow-name  rgba(255,255,255,.88) 13px 600,  .srow-desc rgba(255,255,255,.4) 11px.
    static readonly (string Key, string Name, string Desc)[] FeatureRows =
    [
        ("disable_lod", "High quality at all distances",
         "Keeps characters, plants and props at full detail instead of swapping to lower-quality "
         + "versions in the distance. Writes LevelOfDetail=2, ShadowDetail=2 and DisableCharacterLOD "
         + "to main.ini — 2 is the engine's maximum. Grass draw distance is set by the engine and "
         + "is not affected."),
        ("enable_fov", "FOV control",
         "In-game: B = FOV −5°, N = FOV +5°. Wider FOV adds barrel distortion."),
        ("enable_achievement_popup", "Achievement popups in-game",
         "Shows a popup with the real icon and a sound the moment you unlock one. The PC version "
         + "still awards all 35 achievements — it just never drew them anywhere. Keep the launcher "
         + "open while you play, and run the game windowed or borderless: nothing can be drawn over "
         + "exclusive fullscreen."),
        ("fast_input", "Fast start (skip input device names)",
         "At startup the game asks DirectInput for every input device on the PC, and each device "
         + "for its name. One that never answers is waited out for five seconds — about 40 of the 41 "
         + "seconds before the window appears. Every device is still found; a device may just show "
         + "Windows' generic description, which the game never displays."),
        ("allow_second_instance", "Open two copies of the game",
         "Lets a second copy start while one is already running, by giving each copy its own named "
         + "locks. Both must be windowed: two fullscreen copies cannot share a screen."),
        ("enable_custom_levels_menu", "Custom levels in the game menu",
         "Adds a Custom levels button to the game's own main menu. It lists the levels your "
         + "switched-on mods bring with them, grouped by mod, and any other level that has been "
         + "put into the game — one Mod Studio built and played, for instance."),
        ("enable_servers_menu", "Servers in the game menu",
         "Adds a Servers button to the game's own main menu: the sessions running on this machine, "
         + "with their players and the level each is on. Refresh looks again without leaving the "
         + "page, and picking one joins it and goes to its level."),
        ("enable_dev_console", "Console",
         "The in-game console: press C while playing. Type help for the list."),
    ];

    static Control Features(MainWindow w)
    {
        var list = new StackPanel();
        foreach (var (key, name, desc) in FeatureRows)
            list.Children.Add(FeatureRow(w, key, name, desc));
        list.Children.Add(FpsRow(w));
        list.Children.Add(TextureBrowserRow(w));
        return Card("FEATURES", Scroll(list));
    }

    /// <summary>
    /// The FPS counter row: a tick, and the three levels of detail under it.
    /// </summary>
    /// <remarks>
    /// ⚠ ONE KEY, NOT TWO. The page stores the level in <c>shader.fps_overlay</c> (0 is off,
    /// 1-3 are the levels) and keeps <c>fps_overlay_last</c> so that switching the counter off and
    /// on again comes back to the level you had, rather than to "FPS only".
    /// </remarks>
    static Control FpsRow(MainWindow w)
    {
        int Level() => w.Shader["fps_overlay"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
        int Last() => w.Shader["fps_overlay_last"] is JsonValue v && v.TryGetValue<int>(out var n) && n > 0 ? n : 1;

        var tick = new CheckBox { IsChecked = Level() > 0, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 12, 0) };
        var title = new TextBlock { Text = "FPS counter" };
        title.Classes.Add("srow-name");
        var para = new TextBlock
        {
            Text = "Shows framerate in the corner while you play. Drawn by the launcher itself, so "
                 + "it works with or without DXVK. Needs Console enabled above.",
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.6,
        };
        para.Classes.Add("srow-desc");

        var options = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0), Spacing = 14 };
        var radios = new List<RadioButton>();
        foreach (var (n, label) in new[] { (1, "FPS only"), (2, "+ frame time"), (3, "+ min/max & 1% low") })
        {
            int level = n;
            var r = new RadioButton
            {
                Content = label,
                GroupName = "fpslvl",
                IsChecked = Level() == level,
                Foreground = Brush.Parse("#66FFFFFF"),
                FontSize = 11,
            };
            r.IsCheckedChanged += (_, _) =>
            {
                if (r.IsChecked != true || Level() == level) return;
                w.Shader["fps_overlay"] = level;
                w.Shader["fps_overlay_last"] = level;
                w.SaveConfig();
                tick.IsChecked = true;
                w.SetStatus("FPS counter: " + label.ToLowerInvariant());
            };
            radios.Add(r);
            options.Children.Add(r);
        }

        tick.IsCheckedChanged += (_, _) =>
        {
            bool want = tick.IsChecked == true;
            if ((Level() > 0) == want) return;
            int level = want ? Last() : 0;
            w.Shader["fps_overlay"] = level;
            w.SaveConfig();
            for (int i = 0; i < radios.Count; i++) radios[i].IsChecked = level == i + 1;
            w.SetStatus("FPS counter" + (want ? ": on" : ": off"));
        };

        var text = new StackPanel();
        text.Children.Add(title);
        text.Children.Add(para);
        text.Children.Add(options);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(tick);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        return new Border
        {
            BorderBrush = Brush.Parse("#0AFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 14),
            Child = grid,
        };
    }

    /// <summary>The texture browser row: a tool with a Launch button, as the page has it.</summary>
    static Control TextureBrowserRow(MainWindow w)
    {
        var title = new WrapPanel();
        var name = new TextBlock { Text = "Texture browser" };
        name.Classes.Add("srow-name");
        title.Children.Add(name);
        title.Children.Add(Mver("tool"));

        var para = new TextBlock
        {
            Text = "Opens the textures the game is using, so one can be found and replaced.",
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.6,
        };
        para.Classes.Add("srow-desc");

        var text = new StackPanel();
        text.Children.Add(title);
        text.Children.Add(para);

        var run = new Button
        {
            Content = "Launch",
            Background = Brush.Parse("#2D5A86"),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 4),
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 1, 0, 0),
        };
        run.Click += (_, _) =>
        {
            var r = Obj(Call(() => w.Api.launch_texture_browser(), w, "open the texture browser"));
            w.SetStatus(Ok(r) ? "Texture browser opened."
                              : r?["error"]?.ToString() ?? "The texture browser is not in this build yet.");
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(new Border { Width = 15, Margin = new Thickness(0, 0, 12, 0) });   // the tick's column, empty
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(run, 2);
        grid.Children.Add(run);

        return new Border
        {
            BorderBrush = Brush.Parse("#0AFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 14),
            Child = grid,
        };
    }

    /// <summary>One .shader-row: the tick, the name, and the paragraph under it.</summary>
    static Control FeatureRow(MainWindow w, string key, string name, string desc)
    {
        // ⚠ ABSENT MEANS ON for the two the backend treats that way (the popup and fast start);
        // every other key is off until it is ticked. Showing them all as off would have people
        // switching on what is already on.
        bool dflt = key is "enable_achievement_popup" or "fast_input"
                        or "enable_custom_levels_menu" or "enable_servers_menu";
        bool on = dflt;
        if (w.Shader[key] is JsonValue v && v.TryGetValue<bool>(out var b)) on = b;

        var tick = new CheckBox { IsChecked = on, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 12, 0) };
        tick.IsCheckedChanged += (_, _) =>
        {
            bool want = tick.IsChecked == true;
            bool current = w.Shader[key] is JsonValue cv && cv.TryGetValue<bool>(out var c) ? c : dflt;
            if (current == want) return;            // a spurious event changes nothing
            w.Shader[key] = want;
            w.SaveConfig();
            w.SetStatus(name + (want ? ": on" : ": off"));
        };

        var title = new TextBlock { Text = name };
        title.Classes.Add("srow-name");
        var para = new TextBlock
        {
            Text = desc,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17.6,
        };
        para.Classes.Add("srow-desc");

        var text = new StackPanel();
        text.Children.Add(title);
        text.Children.Add(para);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(tick);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        // the page puts a Test button on the achievement row, and only that row
        if (key == "enable_achievement_popup")
        {
            var test = new Button
            {
                Content = "Test",
                Background = Brush.Parse("#2D5A86"),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(12, 4),
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(12, 1, 0, 0),
            };
            test.Click += (_, _) =>
            {
                var r = Obj(Call(() => w.Api.achievement_test(), w, "test the popup"));
                w.SetStatus(Ok(r) ? "Popup shown: " + (r?["shown"]?.ToString() ?? "")
                                  : r?["error"]?.ToString() ?? "The popup could not be shown.");
            };
            Grid.SetColumn(test, 2);
            grid.Children.Add(test);
        }

        return new Border
        {
            BorderBrush = Brush.Parse("#0AFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 14),
            Child = grid,
        };
    }

    // ── SHADERS ─────────────────────────────────────────────────────────────────────────────
    static string _shaderFilter = "All";

    static Control Shaders(MainWindow w)
    {
        var r = Obj(Call(() => w.Api.shader_presets(), w, "read the presets"));
        var names = r?["names"]?.AsArray() ?? [];
        var presets = r?["presets"]?.AsObject();
        var active = r?["active"]?.ToString() ?? "";

        var list = new StackPanel();
        if (names.Count == 0)
            list.Children.Add(Empty("No presets yet.\nSave one from the in-game shading panel, or get one from Browse."));

        foreach (var n in names)
        {
            var name = n?.ToString() ?? "";
            if (name.Length == 0) continue;
            // a preset that came from Browse carries a source; one you saved in game does not
            bool fromCommunity = ((presets?[name] as JsonObject)?["source"]?.ToString() ?? "").Length > 0;
            if (_shaderFilter == "Local" && fromCommunity) continue;
            if (_shaderFilter == "Community" && !fromCommunity) continue;
            bool isActive = name == active;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };

            var title = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center };
            title.Classes.Add("mname");
            if (isActive) title.Foreground = Brush.Parse("#FF8CDC9C");
            var credit = (presets?[name] as JsonObject)?["author"]?.ToString() ?? "";
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(title);
            if (credit.Length > 0)
            {
                var by = new TextBlock { Text = "by " + credit, Margin = new Thickness(0, 1, 0, 0) };
                by.Classes.Add("mdesc");
                stack.Children.Add(by);
            }
            row.Children.Add(stack);

            var use = Pill(isActive ? "In use" : "Use this one", isActive, () =>
            {
                var res = Obj(Call(() => w.Api.set_shader_preset(name), w, "apply"));
                w.SetStatus(Ok(res) ? $"'{name}' will be used in the game." : "That did not apply.");
                w.RefreshTab();
            });
            Grid.SetColumn(use, 1);
            row.Children.Add(use);

            var del = Link("Delete", () =>
            {
                var res = Obj(Call(() => w.Api.delete_shader_preset(name), w, "delete"));
                w.SetStatus(Ok(res) ? $"'{name}' deleted." : "That did not delete.");
                w.RefreshTab();
            });
            Grid.SetColumn(del, 2);
            row.Children.Add(del);

            list.Children.Add(new Border
            {
                BorderBrush = Brush.Parse("#0AFFFFFF"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(14, 8),
                Child = row,
            });
        }

        // the page's #shaderfilter row: the same three pills as the mods list, and a count
        var pills = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto") };
        var sAll = Pill("All", _shaderFilter == "All", () => { _shaderFilter = "All"; w.RefreshTab(); });
        var sLocal = Pill("Local", _shaderFilter == "Local", () => { _shaderFilter = "Local"; w.RefreshTab(); });
        var sComm = Pill("Community", _shaderFilter == "Community", () => { _shaderFilter = "Community"; w.RefreshTab(); });
        Grid.SetColumn(sLocal, 1);
        Grid.SetColumn(sComm, 2);
        var sCount = Dim($"{names.Count} preset{(names.Count == 1 ? "" : "s")}");
        Grid.SetColumn(sCount, 4);
        foreach (var c in new Control[] { sAll, sLocal, sComm, sCount }) pills.Children.Add(c);

        var strip = new Border
        {
            BorderBrush = Brush.Parse("#0DFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 8),
            Child = pills,
        };
        var body = new DockPanel();
        DockPanel.SetDock(strip, Dock.Top);
        body.Children.Add(strip);
        body.Children.Add(Scroll(list));

        return Card("SHADERS", body,
            Link("↻ Refresh", () => w.RefreshTab()),
            Link("Open shaders/", () => Call(() => w.Api.open_shaders_folder(), w, "open shaders")));
    }

    // ── FIXES ───────────────────────────────────────────────────────────────────────────────
    //
    // ⚠ TWO, NOT THE PAGE'S FIVE. OpenAL, DXVK and the NVIDIA ambient-occlusion helper are
    // `NotYet(...)` in this backend — only the byte patches exist (Fixes.Defs), so only those are
    // offered. The others come back when they are implemented, not before.
    /// <summary>
    /// The fixes the page lists, in its order, with its wording. ("Allow removing enemies from
    /// custom levels" is gone: the in-game add-on always does it, so there is nothing to switch.)
    /// </summary>
    /// <remarks>
    /// ⚠ THREE OF THESE ARE NOT IMPLEMENTED IN THIS BACKEND. `openal`, `ssao` and `dxvk` are
    /// not in Fixes.Defs, so install_fix/uninstall_fix answer NotYet and ssao_check answers no.
    /// They are listed because the page lists them, and every button here reports the backend's
    /// own answer — which is the honest version of what the HTML interface already does.
    /// </remarks>
    enum FixKind { Toggle, Download, Tool }

    static readonly (string Id, string Name, FixKind Kind, string What)[] FixList =
    [
        ("openal", "OpenAL", FixKind.Download,
         "Fixes missing or crashing audio. Uses a matching copy already on your PC if there is "
         + "one, otherwise fetches OpenAL Soft."),
        ("hidfix", "Input polling stutter fix", FixKind.Toggle,
         "The small freeze every ~2 seconds. The game stalls its own update loop re-polling input "
         + "devices — about 110 ms with the GPU idle, which is why DXVK does not help. The in-game "
         + "console skips that call while you play; ninja.exe itself is never changed. Takes effect "
         + "at the next Launch."),
        ("ssao", "Ambient Occlusion (NVIDIA)", FixKind.Tool,
         "Adds soft contact shading where surfaces meet, so the low-poly characters look rounded "
         + "instead of faceted — no texture or model changes. Your driver already has this; it "
         + "needs a compatibility flag the NVIDIA Control Panel cannot set. Turn DXVK off: driver "
         + "AO cannot hook the Vulkan path."),
        ("dxvk", "DXVK", FixKind.Download,
         "Runs the game's Direct3D 9 through Vulkan instead. Not a smoothness fix — it is a "
         + "compatibility option, and on Windows with a working driver it usually runs the same or "
         + "slightly worse. Worth trying if the game will not start, has graphical glitches, or "
         + "you are on Linux or Steam Deck."),
    ];

    static Control Fixes(MainWindow w)
    {
        var body = new StackPanel { Margin = new Thickness(14, 12) };
        body.Children.Add(new TextBlock
        {
            Text = "Fixes install only into the game folder — nothing is installed on your PC, no "
                 + "admin needed, and Uninstall removes them completely. Close the game first.",
            Foreground = Brush.Parse("#59FFFFFF"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16),
        });

        foreach (var (id, name, kind, what) in FixList)
            body.Children.Add(FixRow(w, id, name, kind, what));
        body.Children.Add(PythonRow(w));

        return Card("FIXES", Scroll(body));
    }

    /// <summary>
    /// Install Python, for mods written in it (the author 2026-12-13: "innside fixes we can have a install python").
    /// </summary>
    /// <remarks>
    /// ⚠ THE ONE FIX THAT INSTALLS ON THE PC, not into the game folder, and the row says so (see Python in
    /// CodeMods.cs). Only ever when the player presses the button.
    /// </remarks>
    static Control PythonRow(MainWindow w)
    {
        var st = Obj(Call(() => w.Api.python_status(), w, "look for Python"));
        bool have = st?["installed"] is JsonValue iv && iv.TryGetValue<bool>(out var i) && i;

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        var title = new TextBlock { Text = "Install Python", VerticalAlignment = VerticalAlignment.Center };
        title.Classes.Add("srow-name");
        head.Children.Add(title);

        var state = Dim(have ? "Python " + (st?["version"]?.ToString() ?? "") + " is on this PC" : "not on this PC");
        state.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(state, 1);
        head.Children.Add(state);

        var b = new Button
        {
            Content = have ? "Installed" : "Install",
            IsEnabled = !have,
            Background = Brush.Parse("#2D5A86"),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 4),
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            Margin = new Thickness(10, 0, 0, 0),
        };
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            b.Content = "Installing…";
            w.SetStatus("Installing Python… this takes a few minutes.");
            JsonObject? r;
            try { r = Obj(await w.Api.install_python()); }
            catch (Exception e) { r = Obj(new { ok = false, error = e.Message }); }
            if (Ok(r)) w.SetStatus("Python " + (r?["version"]?.ToString() ?? "") + " is installed.");
            else w.ShowProblem("Python was not installed", (r?["error"]?.ToString() ?? "No reason was given.")
                + "\n\nPress Copy and send this text as a report, so it can be fixed in the launcher.");
            w.RefreshTab();
        };
        Grid.SetColumn(b, 3);
        head.Children.Add(b);

        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock
        {
            Text = "Only needed for mods written in Python: a mod that needs it says so on its row. Unlike "
                 + "the fixes above, this one installs on your PC: Python 3.13, for your Windows user only, "
                 + "no admin needed, through Windows' own package manager (or from python.org when the PC "
                 + "has none). Remove it any time in Windows Settings → Apps.",
            Foreground = Brush.Parse("#59FFFFFF"),
            FontSize = 11,
            Margin = new Thickness(26, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        return stack;
    }

    static Control FixRow(MainWindow w, string id, string name, FixKind kind, string what)
    {
        var st = Obj(Call(() => w.Api.fix_status(id), w, "read the fix"));
        bool installed = st?["installed"] is JsonValue iv && iv.TryGetValue<bool>(out var i) && i;
        bool on = st?["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var e) && e;
        bool partial = st?["partial"] is JsonValue pv && pv.TryGetValue<bool>(out var p) && p;

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

        // a byte patch is a tick; a download or a tool is buttons, as the page has them
        if (kind == FixKind.Toggle)
        {
            var box = new CheckBox
            {
                Content = name,
                IsChecked = on,
                IsEnabled = installed,
                Foreground = Brush.Parse("#E0FFFFFF"),
                FontWeight = FontWeight.SemiBold,
            };
            box.IsCheckedChanged += (_, _) =>
            {
                bool want = box.IsChecked == true;
                if (want == on) return;
                var res = Obj(Call(() => w.Api.set_fix_enabled(id, want), w, "change the fix"));
                w.SetStatus(Ok(res)
                    ? (want ? "Fix turned on." : "Fix turned off.")
                    : res?["error"]?.ToString() ?? "That fix could not be changed.");
                w.RefreshTab();
            };
            head.Children.Add(box);
        }
        else
        {
            var title = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center };
            title.Classes.Add("srow-name");
            head.Children.Add(title);
        }

        var state = Dim(kind != FixKind.Toggle ? "" :
                        !installed ? "no ninja.exe found yet" :
                        partial ? "on in one copy only" : on ? "on" : "off");
        state.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(state, 1);
        head.Children.Add(state);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        void Tool(string label, Func<object> call, string doing)
        {
            var b = new Button
            {
                Content = label,
                Background = Brush.Parse("#2D5A86"),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(12, 4),
                FontSize = 12,
                FontWeight = FontWeight.Bold,
            };
            b.Click += (_, _) =>
            {
                var r = Obj(Call(call, w, doing));
                w.SetStatus(Ok(r) ? doing + ": done."
                                  : r?["error"]?.ToString() ?? (doing + " is not in this build yet."));
                w.RefreshTab();
            };
            buttons.Children.Add(b);
        }

        if (kind == FixKind.Download)
        {
            Tool("Install", () => w.Api.install_fix(id), "install " + name);
            Tool("Uninstall", () => w.Api.uninstall_fix(id), "uninstall " + name);
        }
        else if (kind == FixKind.Tool)
        {
            Tool("Install", () => w.Api.install_fix(id), "install " + name);
            Tool("Open", () => w.Api.open_fix_tool(), "open the tool");
            Tool("Check", () => w.Api.ssao_check(), "check ambient occlusion");
            Tool("Remove", () => w.Api.uninstall_fix(id), "remove " + name);
        }
        Grid.SetColumn(buttons, 3);
        head.Children.Add(buttons);

        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock
        {
            Text = what,
            Foreground = Brush.Parse("#59FFFFFF"),
            FontSize = 11,
            Margin = new Thickness(26, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        return stack;
    }

    // ── ACHIEVEMENTS ─────────────────────────────────────────────────────────────
    static int _achvSlot = -1;
    static string _achvFilter = "All";

    static Control Achievements(MainWindow w)
    {
        var r = Obj(Call(() => w.Api.achievements(_achvSlot), w, "read the achievements"));
        var items = r?["items"]?.AsArray() ?? [];

        // ⚠ THE PLATINUM IS NOT ONE OF THE 35 YOU COLLECT, so the page keeps it out of the
        // count and out of the bar. Counting it would make 100% unreachable.
        var real = items.OfType<JsonObject>().Where(a => a["name"]?.ToString() != "ePLATINUM").ToList();
        int got = real.Count(a => a["Earned"] is JsonValue g && g.TryGetValue<bool>(out var gb) && gb);
        int pct = real.Count > 0 ? (int)Math.Round(got * 100.0 / real.Count) : 0;

        var list = new StackPanel();
        foreach (var it in items.OfType<JsonObject>())
        {
            bool earned = it["Earned"] is JsonValue gv && gv.TryGetValue<bool>(out var g2) && g2;
            if (_achvFilter == "Earned" && !earned) continue;
            if (_achvFilter == "Locked" && earned) continue;
            list.Children.Add(AchvRow(it, earned));
        }
        if (list.Children.Count == 0)
            list.Children.Add(Empty(r?["note"]?.ToString() is { Length: > 0 } note
                ? note : "No save file found yet — play the game once."));

        var body = new DockPanel();
        var head = AchvHead(r, pct, got, real.Count);
        DockPanel.SetDock(head, Dock.Top);
        body.Children.Add(head);
        body.Children.Add(Scroll(list));

        var filters = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var f in new[] { "All", "Earned", "Locked" })
        {
            var name = f;
            filters.Children.Add(Pill(name, _achvFilter == name, () => { _achvFilter = name; w.RefreshTab(); }));
        }

        return Card("ACHIEVEMENTS", body,
            filters,
            Link("Icons folder", () => Call(() => w.Api.open_achievement_icons(), w, "open icons")),
            Link("↻ Refresh", () => w.RefreshTab()),
            SlotPicker(w, r));
    }

    /// <summary>#achv-head: the big percentage, the meter, and the per-tier counts.</summary>
    static Control AchvHead(JsonObject? r, int pct, int got, int total)
    {
        var stack = new StackPanel();

        var big = new WrapPanel();
        big.Children.Add(new TextBlock
        {
            Text = pct + "%",
            FontSize = 26,
            FontWeight = FontWeight.ExtraBold,
            Foreground = Brush.Parse("#EDFFFFFF"),
        });

        var slotName = "";
        var played = "";
        int chosen = r?["slot"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? c : -1;
        foreach (var sl in r?["slots"]?.AsArray() ?? [])
        {
            if (sl is not JsonObject so) continue;
            int idx = so["Index"] is JsonValue xv && xv.TryGetValue<int>(out var x) ? x : -1;
            if (idx != chosen) continue;
            slotName = (so["Name"]?.ToString() ?? "").Trim();
            if (slotName.Length == 0) slotName = "slot " + (idx + 1);
            played = so["played"]?.ToString() ?? "";
        }

        var caption = got + " of " + total + " earned"
                    + (slotName.Length > 0 ? " in " + slotName : "")
                    + (played.Length > 0 ? ", last played " + played : "");
        big.Children.Add(new TextBlock
        {
            Text = caption,
            FontSize = 12,
            Foreground = Brush.Parse("#6BFFFFFF"),
            Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
        });
        stack.Children.Add(big);

        // .achv-meter: 5px, with the bronze-silver-gold gradient the page fills it with
        var fill = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#B4762E"), 0),
                    new GradientStop(Color.Parse("#CFCFD6"), 0.55),
                    new GradientStop(Color.Parse("#E3BB43"), 1),
                },
            },
        };
        var meter = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(3),
            Background = Brush.Parse("#14FFFFFF"),
            Margin = new Thickness(0, 10, 0, 0),
            ClipToBounds = True(),
            Child = fill,
        };
        meter.SizeChanged += (_, e) => fill.Width = Math.Max(0, e.NewSize.Width * pct / 100.0);
        stack.Children.Add(meter);

        // .achv-tiers: Bronze 2/14  Silver 1/12  Gold 1/9
        var tiers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 9, 0, 0) };
        foreach (var tier in new[] { "bronze", "silver", "gold" })
        {
            var all = (r?["items"]?.AsArray() ?? []).OfType<JsonObject>()
                .Where(a => a["name"]?.ToString() != "ePLATINUM"
                         && string.Equals(a["Tier"]?.ToString(), tier, StringComparison.OrdinalIgnoreCase))
                .ToList();
            int mine = all.Count(a => a["Earned"] is JsonValue v && v.TryGetValue<bool>(out var b) && b);
            var line = new WrapPanel();
            line.Children.Add(new TextBlock
            {
                Text = char.ToUpperInvariant(tier[0]) + tier[1..] + " ",
                FontSize = 11,
                Foreground = Brush.Parse("#66FFFFFF"),
            });
            line.Children.Add(new TextBlock
            {
                Text = mine + "/" + all.Count,
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#B8FFFFFF"),
            });
            tiers.Children.Add(line);
        }
        stack.Children.Add(tiers);

        if (r?["note"]?.ToString() is { Length: > 0 } note)
            stack.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = 12,
                Foreground = Brush.Parse("#6BFFFFFF"),
                Margin = new Thickness(0, 9, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });

        return new Border
        {
            BorderBrush = Brush.Parse("#0FFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 12, 16, 14),
            Child = stack,
        };
    }

    static bool True() => true;

    /// <summary>One .achv-row: a 64px badge, the name with its tier chip, the description, a bar.</summary>
    static Control AchvRow(JsonObject it, bool earned)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

        Control badge;
        if (it["icon"]?.ToString() is { Length: > 0 } icon && MainWindow.Decode(icon) is { } bmp)
            badge = new Image { Source = bmp, Width = 64, Height = 64 };
        else
            badge = new Border
            {
                Width = 64,
                Height = 64,
                CornerRadius = new CornerRadius(7),
                Background = Brush.Parse("#0AFFFFFF"),
                Child = new TextBlock
                {
                    Text = it["Glyph"]?.ToString() is { Length: > 0 } gl ? gl : "★",
                    FontSize = 26,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Brush.Parse(TierInk(it["Tier"]?.ToString() ?? "")),
                },
            };
        badge.Margin = new Thickness(0, 0, 15, 0);
        // locked rows desaturate rather than hide, so the list still reads as a set
        if (!earned) badge.Opacity = 0.32;
        grid.Children.Add(badge);

        var nameLine = new WrapPanel();
        nameLine.Children.Add(new TextBlock
        {
            Text = it["Title"]?.ToString() ?? "",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse(earned ? "#EDFFFFFF" : "#7AFFFFFF"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (it["Tier"]?.ToString() is { Length: > 0 } tier)
            nameLine.Children.Add(TierChip(tier));

        var mid = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        mid.Children.Add(nameLine);
        mid.Children.Add(new TextBlock
        {
            Text = it["Desc"]?.ToString() ?? "",
            FontSize = 12,
            Foreground = Brush.Parse("#6BFFFFFF"),
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });

        int have = it["Have"] is JsonValue hv && hv.TryGetValue<int>(out var h) ? h : 0;
        int need = it["Need"] is JsonValue nv && nv.TryGetValue<int>(out var n) ? n : 0;
        if (need > 1)
        {
            var bar = new Border
            {
                Height = 4,
                MaxWidth = 220,
                CornerRadius = new CornerRadius(2),
                Background = Brush.Parse("#14FFFFFF"),
                HorizontalAlignment = HorizontalAlignment.Left,
                ClipToBounds = True(),
            };
            var done = new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = Brush.Parse("#FF4CAF50"),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            bar.Child = done;
            bar.SizeChanged += (_, e) => done.Width = Math.Max(0, e.NewSize.Width * Math.Clamp(have / (double)need, 0, 1));

            var prog = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 8, 0, 0), Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
            prog.Children.Add(bar);
            var count = Dim(have + " / " + need);
            count.Margin = new Thickness(9, 0, 0, 0);
            Grid.SetColumn(count, 1);
            prog.Children.Add(count);
            mid.Children.Add(prog);
        }

        Grid.SetColumn(mid, 1);
        grid.Children.Add(mid);

        return new Border
        {
            BorderBrush = Brush.Parse("#0AFFFFFF"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 13),
            Child = grid,
        };
    }

    /// <summary>.achv-tier: the little uppercase medal chip beside the name.</summary>
    static Control TierChip(string tier)
    {
        var (back, fore) = tier.ToLowerInvariant() switch
        {
            "bronze" => ("#33B4762E", "#FFD79A51"),
            "silver" => ("#29CFCFD6", "#FFCFCFD6"),
            "gold" => ("#2EE3BB43", "#FFE3BB43"),
            "platinum" => ("#2E8EC5E4", "#FF8EC5E4"),
            _ => ("#17FFFFFF", "#80FFFFFF"),
        };
        return new Border
        {
            Background = Brush.Parse(back),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1),
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = tier.ToUpperInvariant(),
                FontSize = 9,
                FontWeight = FontWeight.ExtraBold,
                LetterSpacing = 0.54,
                Foreground = Brush.Parse(fore),
            },
        };
    }

    internal static string TierInk(string tier) => tier.ToLowerInvariant() switch
    {
        "bronze" => "#FFD79A51",
        "silver" => "#FFCFCFD6",
        "gold" => "#FFE3BB43",
        "platinum" => "#FF8EC5E4",
        _ => "#80FFFFFF",
    };

    static ComboBox SlotPicker(MainWindow w, JsonObject? r)
    {
        var slots = new ComboBox { MinWidth = 200, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var rows = new List<string>();
        var indices = new List<int>();
        foreach (var s2 in r?["slots"]?.AsArray() ?? [])
        {
            if (s2 is not JsonObject so) continue;
            int idx = so["Index"] is JsonValue xv && xv.TryGetValue<int>(out var x) ? x : 0;
            bool empty = so["Empty"] is JsonValue emv && emv.TryGetValue<bool>(out var em) && em;
            int got2 = so["Earned"] is JsonValue av && av.TryGetValue<int>(out var ae) ? ae : 0;
            rows.Add(empty ? $"{idx + 1}. empty" : $"{idx + 1}. {(so["Name"]?.ToString() ?? "").Trim()} — {got2}");
            indices.Add(idx);
        }
        slots.ItemsSource = rows;
        int chosen = r?["slot"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? c : -1;
        int pick = indices.IndexOf(chosen);
        if (pick >= 0) slots.SelectedIndex = pick;
        slots.SelectionChanged += (_, _) =>
        {
            if (slots.SelectedIndex >= 0 && slots.SelectedIndex < indices.Count &&
                indices[slots.SelectedIndex] != _achvSlot)
            {
                _achvSlot = indices[slots.SelectedIndex];
                w.RefreshTab();
            }
        };
        return slots;
    }

    // ── UPDATES ─────────────────────────────────────────────────────────────────────────────
    static Control Updates(MainWindow w)
    {
        var body = new StackPanel { Margin = new Thickness(14, 12) };

        var upd = Obj(Call(() => w.Api.update_available(), w, "check for updates"));
        bool has = upd?["has"] is JsonValue hv && hv.TryGetValue<bool>(out var h) && h;
        body.Children.Add(new TextBlock
        {
            Text = has ? $"Version {upd?["latest"]} is available." : "You are up to date.",
            Foreground = Brush.Parse(has ? "#FF8CDC9C" : "#8CFFFFFF"),
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 14),
        });

        var log = Obj(Call(() => w.Api.changelog(), w, "read the changelog"));
        foreach (var e in log?["entries"]?.AsArray() ?? [])
        {
            if (e is not JsonObject entry) continue;
            body.Children.Add(new TextBlock
            {
                Text = "v" + (entry["version"]?.ToString() ?? ""),
                Foreground = Brush.Parse("#E0FFFFFF"),
                FontSize = 13,
                FontWeight = FontWeight.Bold,
                Margin = new Thickness(0, 10, 0, 4),
            });
            foreach (var g in entry["groups"]?.AsArray() ?? [])
            {
                if (g is not JsonObject grp) continue;
                // ⚠ THE KEY IS `group`, NOT `title` - ParseChangelog emits {group, items}, so
                // every heading ("Your mods", "In the game") silently vanished and the bullets of
                // five sections ran together as one list.
                if (grp["group"]?.ToString() is { Length: > 0 } gt)
                    body.Children.Add(new TextBlock
                    {
                        Text = gt,
                        Foreground = Brush.Parse("#66FFFFFF"),
                        FontSize = 11,
                        FontWeight = FontWeight.Bold,
                        Margin = new Thickness(0, 6, 0, 2),
                    });
                foreach (var line in grp["items"]?.AsArray() ?? [])
                {
                    // ⚠ AN ITEM IS {lead, text}, NOT A STRING. Printing the node put the raw
                    // JSON on screen - every bullet read `{ "lead": "...", "text": "..." }`. The
                    // page writes the lead in bold and the rest after it.
                    var lead = line?["lead"]?.ToString() ?? "";
                    var rest = line?["text"]?.ToString() ?? line?.ToString() ?? "";
                    var para = new TextBlock
                    {
                        Foreground = Brush.Parse("#8CFFFFFF"),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(8, 3, 0, 0),
                    };
                    para.Inlines =
                    [
                        new Run("• "),
                    ];
                    // no space before a comma: a lead the sentence continues from reads
                    // "its picture, next to its name", not "its picture , next to its name"
                    if (lead.Length > 0)
                        para.Inlines.Add(new Run(lead + (rest.StartsWith(',') || rest.StartsWith('.')
                                                         || rest.StartsWith(';') || rest.StartsWith(':')
                                                         ? "" : " "))
                        {
                            FontWeight = FontWeight.SemiBold,
                            Foreground = Brush.Parse("#D8FFFFFF"),
                        });
                    para.Inlines.Add(new Run(rest));
                    body.Children.Add(para);
                }
            }
        }

        return Card("UPDATES", Scroll(body),
            Link("↻ Refresh", () => w.RefreshTab()),
            Link("Open changelog/", () => Call(() => w.Api.open_changelog_folder(), w, "open")));
    }

    // ── SOCIALS ─────────────────────────────────────────────────────────────────────────────
    static Control Socials(MainWindow w)
    {
        var body = new StackPanel { Margin = new Thickness(14, 14) };
        body.Children.Add(new TextBlock
        {
            Text = "Mini Ninjas modding lives in these three places.",
            Foreground = Brush.Parse("#8CFFFFFF"),
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 14),
        });

        foreach (var (label, url, what) in new[]
                 {
                     ("Discord", "https://discord.gg/jyeXEbWUTk", "Where questions get answered."),
                     ("GameBanana", "https://gamebanana.com/games/16519", "Mods to download, and where yours can go."),
                     ("YouTube", "https://www.youtube.com/@minininjasmodding", "What the mods look like in motion."),
                 })
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 0, 0, 10) };
            var b = Pill(label, false, () => Call(() => w.Api.open_url(url), w, "open"));
            b.MinWidth = 110;
            row.Children.Add(b);
            var t = Dim(what, 12);
            t.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(t, 1);
            row.Children.Add(t);
            body.Children.Add(row);
        }

        return Card("SOCIALS", Scroll(body));
    }
}
