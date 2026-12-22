using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Updating the studio, as the Python studio does it (same GameBanana page, same packages, same
/// ownership record), so Python users reach this version through their own updater and keep
/// updating from here. The version chip in the top bar says when there is something newer;
/// Settings → Updates checks, downloads (verified against the page's size and MD5), shows exactly
/// what will change, and only then installs.
/// </summary>
public partial class StudioWindow
{
    Button? _verChip;
    readonly TextBlock _updState = Hint("—");
    readonly StackPanel _updPlan = new() { Spacing = 3, Margin = new Thickness(0, 8, 0, 0) };
    readonly Button _updCheck = Sbtn("Check for updates"), _updGet = Sbtn("Download & install"), _updFile = Sbtn("Install from file…");
    StudioUpdate.Release? _updLatest;
    string? _updZip;

    /// <summary>At start: sweep the exe an update moved aside, keep the ownership record, and quietly ask GameBanana.</summary>
    void UpdatesAtStart()
    {
        StudioUpdate.SweepRetired(Api.AppDir);
        StudioUpdate.SeedSkeleton(Api.AppDir, Api.CurrentVersion);
        if (!Program.Has("--no-update-check")) _ = CheckUpdates(quiet: true);
    }

    static string UpdatePage() => Api.Setting("studio_gamebanana_page") is { Length: > 0 } p ? p : StudioUpdate.GameBananaPage;

    async Task CheckUpdates(bool quiet)
    {
        if (!quiet) SetHint(_updState, "Asking GameBanana…", "");
        try
        {
            _updLatest = await StudioUpdate.LatestAsync(UpdatePage());
            bool newer = _updLatest is not null && StudioUpdate.IsNewer(_updLatest.Version, Api.CurrentVersion);
            _updGet.IsEnabled = newer;
            if (_verChip?.Content is TextBlock t)
            {
                t.Text = newer ? $"Update to v{_updLatest!.Version}" : "v" + Api.CurrentVersion;
                t.Foreground = newer ? Brush.Parse("#F3A488") : Brush.Parse("#9C8C74");
            }
            SetHint(_updState, newer ? $"Version {_updLatest!.Version} is out ({_updLatest.File}). You have {Api.CurrentVersion}."
                                     : $"You have the newest version ({Api.CurrentVersion}).", newer ? "ok" : "");
        }
        catch (Exception e)
        {
            _updGet.IsEnabled = false;
            if (!quiet) SetHint(_updState, "Couldn't reach GameBanana: " + e.Message, "bad");
        }
    }

    Control UpdatesSection()
    {
        _updGet.IsEnabled = false;
        _updCheck.Click += async (_, _) => await CheckUpdates(quiet: false);
        _updGet.Click += async (_, _) =>
        {
            if (_updLatest is null) return;
            SetHint(_updState, $"Downloading {_updLatest.File}…", "");
            _updGet.IsEnabled = false;
            try { ShowPlan(await StudioUpdate.DownloadAsync(_updLatest)); }
            catch (Exception e) { SetHint(_updState, e.Message, "bad"); _updGet.IsEnabled = true; }
        };
        _updFile.Click += async (_, _) =>
        {
            try
            {
                var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "An update package (.zip)", AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("Update package") { Patterns = ["*.zip"] }],
                });
                if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) ShowPlan(path);
            }
            catch (Exception e) { SetHint(_updState, e.Message, "bad"); }
        };
        return new StackPanel
        {
            Children =
            {
                Lab("Updates"),
                Hint($"This is version {Api.CurrentVersion}. Updates come from the studio's GameBanana page; nothing is changed until you have seen what an update will do. Your levels, mods, projects and game assets are never touched."),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(0, 10, 0, 0), Children = { _updCheck, _updGet, _updFile } },
                WithTop(_updState, 8),
                _updPlan,
            },
        };
    }

    /// <summary>What a package will do, then Install.</summary>
    void ShowPlan(string zip)
    {
        _updPlan.Children.Clear();
        StudioUpdate.Plan p;
        try { p = StudioUpdate.MakePlan(Api.AppDir, zip); }
        catch (Exception e) { SetHint(_updState, e.Message, "bad"); return; }
        _updZip = zip;
        void Line(string text, string color = "#ECE4D5") => _updPlan.Children.Add(new TextBlock { Text = text, FontSize = 11.5, Foreground = Brush.Parse(color), TextWrapping = TextWrapping.Wrap });
        Line($"Update {(p.From.Length > 0 ? p.From : "?")} → {p.To}", "#F3A488");
        if (p.Notes.Length > 0) Line(p.Notes, "#9C8C74");
        foreach (var f in p.Replace) Line("  replace  " + f);
        foreach (var f in p.Add) Line("  add  " + f);
        foreach (var f in p.Delete) Line("  remove  " + f + "  (the new version no longer ships it)");
        foreach (var (f, why) in p.Refused) Line("  REFUSED  " + f + " — " + why, "#E0705A");
        Line($"  {Math.Max(0, p.Keep)} other file(s) beside the studio stay exactly as they are.", "#9C8C74");
        if (p.Refused.Count > 0) { SetHint(_updState, "This package asks to change files that aren't the studio's, so it won't be installed.", "bad"); return; }
        if (p.Add.Count + p.Replace.Count + p.Delete.Count == 0) { SetHint(_updState, "That package has nothing to install.", "warn"); return; }
        var go = new Button { Content = "Install" }; go.Classes.Add("primary");
        go.Click += (_, _) => InstallUpdate();
        _updPlan.Children.Add(WithTop(go, 8));
        SetHint(_updState, "Read the plan, then Install.", "");
    }

    void InstallUpdate()
    {
        if (_updZip is null) return;
        StudioUpdate.Plan p;
        try { p = StudioUpdate.Apply(Api.AppDir, _updZip); }
        catch (Exception e) { SetHint(_updState, "The update failed: " + e.Message, "bad"); return; }
        _updPlan.Children.Clear();
        if (p.Rejected.Length > 0) { SetHint(_updState, p.Rejected, "bad"); return; }
        if (p.Errors.Count > 0) { SetHint(_updState, "Some files could not be written: " + string.Join("; ", p.Errors.Select(e => $"{e.Path}: {e.Error}")), "bad"); return; }
        SetHint(_updState, $"Version {p.To} is installed. Restart the studio to use it.", "ok");
        var restart = new Button { Content = "Restart now" }; restart.Classes.Add("primary");
        restart.Click += async (_, _) =>
        {
            // unsaved work: asked about first (Cancel: no restart)
            if (!await AskSaveFirst()) return;
            try { Process.Start(new ProcessStartInfo(Path.Combine(Api.AppDir, StudioUpdate.ExeName)) { UseShellExecute = true, WorkingDirectory = Api.AppDir }); } catch { }
            Close();
        };
        _updPlan.Children.Add(restart);
    }
}
