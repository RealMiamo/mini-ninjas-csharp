using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// What the studio reads out of the game by itself: the ninjas (subjects.json, <see cref="SubjectsBuild"/>),
/// the ground textures and the grasses (ground_palette, <see cref="PaletteBuild"/>). Built in the
/// background the first time they are missing -- the studio needs nothing from the Python one
/// (the author 2026-12-05: "we need C# version too not have any python version dependencies").
/// </summary>
public partial class StudioWindow
{
    Task? _gameDataTask;
    readonly TextBlock _gameDataState = Hint("—");
    readonly Button _gameDataRebuild = Sbtn("Rebuild from the game");

    static string AssetsHere => Path.Combine(Api.AppDir, "game assets");

    /// <summary>Build whatever of the game data is missing (or all of it, <paramref name="force"/>), off the UI thread.</summary>
    void EnsureGameData(bool force = false)
    {
        if (_gameDataTask is not null) return;
        var game = _api.CleanGame();
        if (string.IsNullOrEmpty(game) || !Directory.Exists(Path.Combine(game, "Scenes", "Locations"))) { RefreshGameData(); return; }
        bool ninjas = force || !SubjectsBuild.Current(AssetsHere), palette = force || !PaletteBuild.Have(AssetsHere);
        if (!ninjas && !palette) { RefreshGameData(); return; }
        void Say(string s) => Dispatcher.UIThread.Post(() => SetHint(_gameDataState, s, ""));
        _gameDataRebuild.IsEnabled = false;
        _gameDataTask = Task.Run(() =>
        {
            var done = new List<string>(); var failed = new List<string>();
            if (ninjas)
                try { Say("Reading the ninjas from the game…"); done.Add("the ninjas: " + SubjectsBuild.Build(game, AssetsHere, s => Say("The ninjas: " + s))); }
                catch (Exception e) { App.Log("subjects build", e); failed.Add("the ninjas: " + e.Message); }
            if (palette)
                try { Say("Reading the ground textures and grasses from the game…"); done.Add(PaletteBuild.Build(game, AssetsHere, s => Say("Ground textures: " + s))); }
                catch (Exception e) { App.Log("palette build", e); failed.Add("ground textures: " + e.Message); }
            Dispatcher.UIThread.Post(() =>
            {
                _gameDataTask = null;
                _groundCat = null; _grassCat = null; _grassPicsTried = false;
                if (ninjas) ForgetNinjas();
                if (_mBrowse.SelectedIndex == 0) FillNamed();
                RefreshGameData();
                if (failed.Count > 0) SetHint(_gameDataState, "Could not read " + string.Join("; ", failed), "bad");
                if (done.Count > 0) Toast("Read from the game — " + string.Join(" · ", done));
            });
        });
    }

    /// <summary>The ninjas were read again: let go of the ones already opened, and show the one in view anew.</summary>
    void ForgetNinjas()
    {
        bool shown = _target is { } cur && _mView.HasMesh(TargetKey(cur));
        foreach (var t in PyStudio.Targets) if (_mView.HasMesh(TargetKey(t.Key))) _mView.Forget(TargetKey(t.Key));
        _targetBones.Clear();
        if (shown) _ = SetTargetSafe(_target!);
        bool animated = _rigged.Count > 0;
        foreach (var k in _rigged.Keys) _aView.Forget("anim:" + k);
        _rigged.Clear();
        if (animated) _ = PickNinjaSafe(_aNinja);
    }

    /// <summary>The Settings section: what is here, and a rebuild.</summary>
    Control GameDataSection()
    {
        _gameDataRebuild.Click += (_, _) => EnsureGameData(force: true);
        return new StackPanel
        {
            Children =
            {
                Lab("Game data", 22),
                Hint("The ninjas, the ground textures and the grasses are read from the game folder above, once, by themselves. Rebuild them if the game's files change."),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Avalonia.Thickness(0, 10, 0, 0), Children = { _gameDataRebuild } },
                WithTop(_gameDataState, 8),
            },
        };
    }

    void RefreshGameData()
    {
        if (_gameDataTask is not null) return;
        bool game = Directory.Exists(Path.Combine(_api.GamePath(), "Scenes", "Locations"));
        _gameDataRebuild.IsEnabled = game;
        bool ninjas = PyStudio.HasSubjects(AssetsHere), palette = PaletteBuild.Have(AssetsHere);
        if (ninjas && palette) SetHint(_gameDataState, "✓ the ninjas, the ground textures and the grasses are here.", "ok");
        else if (!game) SetHint(_gameDataState, "Set the game folder first — they are read from it.", "warn");
        else SetHint(_gameDataState, "Missing: " + string.Join(", ", new[] { ninjas ? null : "the ninjas", palette ? null : "ground textures & grasses" }.OfType<string>()) + ".", "warn");
    }
}
