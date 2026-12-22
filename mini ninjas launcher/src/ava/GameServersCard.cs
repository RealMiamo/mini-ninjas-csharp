using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MiniNinjas.Launcher;

namespace MiniNinjas.Ava;

/// <summary>
/// The online game servers on the Admin page: how many are in, which level, and who may join (the author 2026-12-16: "i want a
/// admin only access at frist").
/// </summary>
/// <remarks>
/// The card shows only when there is a server. The machine one runs on has no window, so this is where it is run from:
/// what is picked here goes to the launcher's service, and the server does it at its next beat (every 15 seconds).
/// </remarks>
internal static class GameServersCard
{
    /// <summary>The levels to pick from. ⚠ The game's own ones: joining a custom level needs its mod on every PC.</summary>
    static readonly (string Code, string Name)[] Levels =
    [
        ("C01", "C01  Ninja Village"), ("C02", "C02  Leaving Home"), ("C03", "C03  Earth Castle"), ("C04", "C04  Great River Canyon"),
        ("C06", "C06  Bridge Lake"), ("C06_HauntedForrest", "C06  Haunted Forest"), ("C07", "C07  Night Castle"),
        ("C08", "C08  Grassy Hills"), ("C09", "C09  Flooded Valley"), ("C09_WaterCastle", "C09  Water Castle"),
        ("C10", "C10  Winter Range"), ("C11", "C11  Snow Castle"), ("C12", "C12  Snow Canyon"), ("C13", "C13  Volcano's Shadow"),
        ("C13_The_Big_Jump", "C13  The Big Jump"), ("C14", "C14  Final Approach"), ("C15", "C15  Fire Castle"),
    ];

    static string NameOf(string level) => Levels.FirstOrDefault(l => l.Code.Equals(level, StringComparison.OrdinalIgnoreCase)).Name ?? level;

    public static Control Build(MainWindow w)
    {
        var acc = w.Api.Accounts;
        var rows = new StackPanel { Spacing = 8, Margin = new Thickness(14, 10, 14, 12) };
        var note = new TextBlock { FontSize = 12, Foreground = Brush.Parse("#FF8F8F"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        Border card = null!;
        bool asking = false;

        void Problem(string? text)
        {
            note.Text = text ?? "";
            note.IsVisible = note.Text.Length > 0;
        }

        async Task Load()
        {
            if (asking) return;
            asking = true;
            List<GameServerRow>? found;
            string? problem;
            // ⚠ an exception out of an async handler ends the launcher: nothing gets out of here
            try { (found, problem) = await Task.Run(acc.GameServers); }
            catch (Exception e) { (found, problem) = (null, "That did not work: " + e.Message); }
            asking = false;
            if (found is null) { Problem(problem); return; }
            Problem(null);
            rows.Children.Clear();
            foreach (var s in found) rows.Children.Add(Row(s));
            rows.Children.Add(note);
            card.IsVisible = found.Count > 0;
        }

        async Task Change(GameServerRow s, bool? everyone, string? level, string done)
        {
            rows.IsEnabled = false;
            (GameServerRow? now, string? bad) = (null, null);
            try { (now, bad) = await Task.Run(() => acc.ChangeGameServer(s.Id, everyone, level)); }
            catch (Exception e) { bad = "That did not work: " + e.Message; }
            rows.IsEnabled = true;
            if (now is not null) w.SetStatus(done);
            await Load();                   // (as the service has it now, also when it didn't work)
            if (now is null) Problem(bad);
        }

        Control Row(GameServerRow s)
        {
            var dot = new Border
            {
                Width = 9, Height = 9, CornerRadius = new CornerRadius(5), Background = Brush.Parse(s.Up ? "#6FCF4A" : "#59FFFFFF"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0),
            };
            var where = s.Up ? $"{s.Players} of {s.Max} players, on {NameOf(s.Level)}" + (s.WantLevel != s.Level ? $" (going to {NameOf(s.WantLevel)})" : "")
                      : s.Heard == DateTime.MinValue ? "Hasn't started yet" : "Not running. Last heard " + s.Heard.ToLocalTime().ToString("d MMM, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            var text = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = s.Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#E6FFFFFF") },
                    new TextBlock { Text = where, FontSize = 11.5, Foreground = Brush.Parse("#80FFFFFF"), TextTrimming = TextTrimming.CharacterEllipsis },
                },
            };

            var level = new ComboBox { MinWidth = 190, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            // a level that isn't in the list (a custom one) shows as it is called
            List<(string Code, string Name)> choices = [.. Levels];
            int at = choices.FindIndex(l => l.Code.Equals(s.WantLevel, StringComparison.OrdinalIgnoreCase));
            if (at < 0 && s.WantLevel.Length > 0) { choices.Insert(0, (s.WantLevel, s.WantLevel)); at = 0; }
            foreach (var (_, name) in choices) level.Items.Add(name);
            level.SelectedIndex = at;
            ToolTip.SetTip(level, "The level the server is on. Everyone in it goes along.");

            var who = new ComboBox { MinWidth = 120, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Items = { "Admins only", "Everyone" }, SelectedIndex = s.Everyone ? 1 : 0 };
            ToolTip.SetTip(who, "Who sees it in the game and can join.");

            bool setting = false;       // (put back by hand: not a choice)
            void Back(ComboBox box, int to) { setting = true; box.SelectedIndex = to; setting = false; }
            level.SelectionChanged += async (_, _) =>
            {
                if (setting || level.SelectedIndex < 0 || level.SelectedIndex == at) return;
                var (code, name) = choices[level.SelectedIndex];
                if (s.Players > 0 && !await ConfirmDialog.Ask(w, "Change the level?",
                        $"{s.Players} {(s.Players == 1 ? "player is" : "players are")} in there now. They all go to {name.Trim()}.", "Change it"))
                { Back(level, at); return; }
                await Change(s, null, code, $"{s.Name} goes to {name.Trim()} in a moment.");
            };
            who.SelectionChanged += async (_, _) =>
            {
                bool everyone = who.SelectedIndex == 1;
                if (setting || everyone == s.Everyone) return;
                if (everyone && !await ConfirmDialog.Ask(w, "Open it to everyone?", "Every player who is logged in will see this server in the game and can join it.", "Open it"))
                { Back(who, 0); return; }
                if (!everyone && s.Players > 0 && !await ConfirmDialog.Ask(w, "Admins only?", "Everyone in there who isn't an admin is sent out.", "Admins only"))
                { Back(who, 1); return; }
                await Change(s, everyone, null, everyone ? $"{s.Name} is open to everyone." : $"{s.Name} is for admins only.");
            };

            Grid.SetColumn(text, 1);
            Grid.SetColumn(level, 2);
            Grid.SetColumn(who, 3);
            level.Margin = who.Margin = new Thickness(8, 0, 0, 0);
            return new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), Children = { dot, text, level, who } };
        }

        card = Panels.Card("GAME SERVERS", rows, Panels.Link("Refresh", () => _ = Load()));
        card.IsVisible = false;
        card.Margin = new Thickness(0, 0, 0, 10);
        // players come and go while the page is looked at (not while a list is open under the mouse)
        var again = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        again.Tick += (_, _) => { if (!rows.IsPointerOver && rows.IsEnabled) _ = Load(); };
        card.AttachedToVisualTree += (_, _) => again.Start();
        card.DetachedFromVisualTree += (_, _) => again.Stop();
        _ = Load();
        return card;
    }
}
