using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The ANIMATION tab: the ninjas, and every animation each one has -- straight from the game's
/// files (a level's .ANM: its clip names, the per-character sets, the compressed key streams).
/// Picking a clip plays it on the character, on the character's own bones.
/// </summary>
/// <remarks>
/// (the author 2026-12-01: "now lets add the animations from the game i want the animation tab too first
/// start with displaying the ninjas and click on any animation they have".)
/// <list type="bullet">
/// <item>Until 2026-12-15 only Hiro's skeleton was known, and the others moved on a copy of his bones. Every
/// character's own skeleton, skin and set now comes from the files (GameModels.Target, CharRig).</item>
/// <item>The character is skinned on the CPU each frame and only its vertex buffers go up again
/// (SceneView.UpdatePositions) -- the textures stay put.</item>
/// </list>
/// </remarks>
public partial class StudioWindow
{
    Control? _animView;
    readonly SceneView _aView = new();
    readonly ListBox _aNinjas = new(), _aClips = new();
    readonly TextBox _aSearch = Inp("Search animations…");
    readonly TextBlock _aState = Hint("Reading the game's animations…"), _aClipLab = Lab("Animations"), _aFrame = new() { FontSize = 11.5, Foreground = Brush.Parse("#ECE4D5"), MinWidth = 90, VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel _aDetails = new() { Margin = new Thickness(16) };
    readonly Slider _aSlider = new() { Minimum = 0, Maximum = 1, Width = 320, VerticalAlignment = VerticalAlignment.Center };
    readonly Button _aPlay = new() { Content = "Pause", Width = 64 };
    readonly ComboBox _aSpeed = new() { Width = 80, FontSize = 11.5 };
    readonly CheckBox _aLoop = new() { Content = "loop", IsChecked = true, FontSize = 11.5, MinHeight = 0 };
    readonly DispatcherTimer _aTimer = new() { Interval = TimeSpan.FromMilliseconds(15) };
    readonly Stopwatch _aClock = new();

    SkeletonView? _aBones;
    /// <summary>An animation of a ninja: the level whose file has it, and which one in there.</summary>
    sealed record ClipRef(string Level, int Index, string Name);
    Dictionary<string, List<ClipRef>>? _aSets;                  // every ninja's
    readonly Dictionary<string, AnmFile> _anms = [];            // the level files in use
    readonly Dictionary<(string Ninja, string Level), CharRig> _aRigs = [];
    string _aNinja = "hiro";
    List<ClipRef> _aShown = [];
    ClipRef? _aPicked;
    AnmFile.Clip? _aClip;
    CharRig? _aRig;                     // the picked clip's (which number is which bone is another list in every level)
    float? _aOther;                     // the clip was made for another body (CharRig.OtherBody)
    double _aPhase;                     // where in the clip (frames) when the clock last restarted
    bool _aPlaying, _aScrubbing;

    /// <summary>A character the tab can pose: its parts and its skeleton.</summary>
    sealed record Rigged(ModelData Model, CharRig Rig);
    readonly Dictionary<string, Rigged> _rigged = [];
    string _aShownKey = "";

    // Hiro in a body of the user's own (a model imported onto him in Model Studio): its parts by view key ("anim:hiro+...")
    readonly Dictionary<string, ModelData> _aBodies = [];
    readonly CheckBox _aWear = new() { Content = "Wear your model", IsChecked = true, FontSize = 12 };

    /// <summary>
    /// A ninja's set, and the level whose file has nearly all of it. The rest, mostly story scenes, are a few in each of the others.
    /// </summary>
    static readonly (string Key, string Set, string Level)[] AnimSets =
    [
        ("hiro", "Ninja", "C09_BossFight_Main"),
        ("master", "NinjaMaster", "C01_NinjaVillage_Main"),
        ("futo", "Futo", "C01_NinjaVillage_Main"),
        ("suzume", "Suzume", "C13_The_Big_Jump_Main"),
        ("tora", "Tora", "C13_The_Big_Jump_Main"),
        ("kunoichi", "NinjaGirl", "C13_The_Big_Jump_Main"),
        ("shun", "Sniper", "C13_The_Big_Jump_Main"),
    ];

    /// <summary>Every animation any level has for each ninja. (All 22 files are about a second; they are let go of again, 265 MB.)</summary>
    static Dictionary<string, List<ClipRef>> ReadAnimSets(Dictionary<string, string> levels)
    {
        var by = new Dictionary<(string Set, string Level), List<ClipRef>>();
        foreach (var (level, zip) in levels)
        {
            if (level.Contains("loader", StringComparison.OrdinalIgnoreCase)) continue;       // (a loading screen has none)
            try
            {
                var anm = AnmFile.FromZip(zip);
                // (a set names some clips twice, with the same data; the placeholder is what the game has where nothing was made)
                foreach (var (_, set, _) in AnimSets)
                    by[(set, level)] = [.. (anm.Collections.GetValueOrDefault(set) ?? []).Where(i => !anm.Names[i].StartsWith("_Test/PlaceHolder", StringComparison.Ordinal))
                        .DistinctBy(i => (anm.Names[i], anm.DataOff(i))).Select(i => new ClipRef(level, i, anm.Names[i]))];
            }
            catch (Exception e) { App.Log("anim sets", new Exception(level + ": " + e.Message)); }
        }
        return AnimSets.ToDictionary(a => a.Key, a =>
        {
            var all = new List<ClipRef>(); var seen = new HashSet<string>();
            foreach (var (_, clips) in by.Where(x => x.Key.Set == a.Set).OrderBy(x => x.Key.Level != a.Level).ThenBy(x => x.Key.Level, StringComparer.OrdinalIgnoreCase))
            {
                List<ClipRef> more = [.. clips.Where(c => !seen.Contains(c.Name))];
                all.AddRange(more); seen.UnionWith(more.Select(c => c.Name));
            }
            return all;
        });
    }

    /// <summary>The file of a clip, and the ninja's bones as that file numbers them.</summary>
    async Task<(AnmFile Anm, CharRig Rig)> OpenClips(string ninja, string level, CharBone[] bones)
    {
        var zip = ModelLevels()[level];
        if (!_anms.TryGetValue(level, out var anm))
        {
            anm = await Task.Run(() => AnmFile.FromZip(zip));
            foreach (var old in _anms.Keys.Where(k => AnimSets.All(a => a.Level != k)).ToList()) _anms.Remove(old);       // (12 MB each)
            _anms[level] = anm;
        }
        if (!_aRigs.TryGetValue((ninja, level), out var rig))
        {
            var route = await Task.Run(() => GameLevel.Open(zip).RouteOf(bones));
            if (route is null) App.Log("anim rig", new Exception($"{ninja}: these bones are not in {level}"));
            _aRigs[(ninja, level)] = rig = new CharRig(bones, route ?? []);
        }
        return (anm, rig);
    }

    // Hiro's sword: where the game has it in the picked clip, unless the user wants to see it somewhere else
    List<HiroSword.Step> _aSword = [];
    readonly ComboBox _aSwordAt = new() { FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "As in the game", "In his hand", "In the holster", "Hidden, with the holster" }, SelectedIndex = 0 };
    readonly TextBlock _aSwordNow = Hint("");

    /// <summary>Where the sword and its holster are at a frame.</summary>
    HiroSword.Step SwordAt(double f) => _aSwordAt.SelectedIndex switch
    {
        1 => new(0, HiroSword.Place.RightHand, HiroSword.Place.Back),
        2 => new(0, HiroSword.Place.Back, HiroSword.Place.Back),
        3 => new(0, HiroSword.Place.Gone, HiroSword.Place.Gone),
        _ => _aClip is null || _aSword.Count == 0 ? default : HiroSword.At(_aSword, f),       // (as modelled: on his back)
    };

    static string CollectionOf(string ninja) => AnimSets.First(a => a.Key == ninja).Set;

    Control BuildAnim()
    {
        _aView.Mode = SceneView.CameraMode.Orbit;
        _aView.MirrorZ = true;                  // the game's world is left-handed (as the Level Editor): unmirrored, left and right swap
        foreach (var (key, _, _) in AnimSets)
        {
            var s = PyStudio.Subjects.First(x => x.Key == key);
            _aNinjas.Items.Add(new ListBoxItem
            {
                Tag = key,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = s.Glyph, FontSize = 18, Foreground = Brush.Parse("#F3A488"), VerticalAlignment = VerticalAlignment.Center, Width = 24 },
                        new StackPanel { Children =
                        {
                            new TextBlock { Text = s.Label, FontWeight = FontWeight.SemiBold },
                            new TextBlock { Text = s.Hint, FontSize = 10.5, Foreground = Brush.Parse("#9C8C74") },
                        } },
                    },
                },
            });
        }
        _aNinjas.SelectionChanged += (_, _) => { if (_aNinjas.SelectedItem is ListBoxItem { Tag: string k }) _ = PickNinjaSafe(k); };
        _aClips.SelectionChanged += (_, _) => { int i = _aClips.SelectedIndex; if (i >= 0 && i < _aShown.Count) _ = PickClip(_aShown[i]); };
        _aSwordAt.SelectionChanged += (_, _) => PoseAt(CurrentFrame());
        _aWear.IsCheckedChanged += (_, _) => { if (HiroBody.Named(_aNinja) is not null) _ = ShowCharacter(_aNinja); };
        ToolTip.SetTip(_aWear, "The ninja in the model you imported onto them in Model Studio, as the game will show them");
        ToolTip.SetTip(_aSwordAt, "Where to show the sword while an animation plays");
        _aSearch.TextChanged += (_, _) => FillClips();

        var left = new DockPanel { Margin = new Thickness(12) };
        var top = new StackPanel { Children = { Lab("Ninjas"), _aNinjas, WithTop(_aClipLab, 14), _aSearch, WithTop(_aState, 6) } };
        DockPanel.SetDock(top, Dock.Top);
        left.Children.Add(top);
        _aClips.Margin = new Thickness(0, 6, 0, 0);
        left.Children.Add(_aClips);

        // the transport: play/pause, the frame slider, the frame, speed, loop
        _aPlay.Classes.Add("sbtn");
        _aPlay.Click += (_, _) => SetPlaying(!_aPlaying);
        _aSpeed.ItemsSource = new[] { "0.25×", "0.5×", "1×", "1.5×", "2×" };
        _aSpeed.SelectedIndex = 2;
        _aSpeed.SelectionChanged += (_, _) => RestartClock();
        _aSlider.ValueChanged += (_, e) => { if (_aScrubbing) { _aPhase = e.NewValue; RestartClock(); PoseAt(_aPhase); } };
        _aSlider.PointerPressed += (_, _) => _aScrubbing = true;
        _aSlider.AddHandler(PointerPressedEvent, (_, _) => { _aScrubbing = true; SetPlaying(false); }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _aSlider.AddHandler(PointerReleasedEvent, (_, _) => _aScrubbing = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var bind = Sbtn("Bind pose");
        ToolTip.SetTip(bind, "The character as modelled, no animation");
        bind.Click += (_, _) => { SetPlaying(false); _aClip = null; _aPicked = null; _aRig = null; _aClips.SelectedIndex = -1; PoseAt(0); ShowClipDetails(); };
        var transport = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(8, 4),
                Children = { _aPlay, _aSlider, _aFrame, _aSpeed, _aLoop, bind },
            },
        };
        transport.Classes.Add("float");
        var hint = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(14), IsHitTestVisible = false,
            Child = new TextBlock { Text = "drag: orbit · right-drag: pan · wheel: zoom · double-click: frame", FontSize = 11, Foreground = Brush.Parse("#9C8C74"), Margin = new Thickness(6, 2) },
        };
        hint.Classes.Add("float");
        _aBones = new SkeletonView(_aView);
        var centre = new Grid { Children = { _aView, _aBones, hint, _aBones.Bar, transport } };

        _aTimer.Tick += (_, _) => Tick();
        _aDetails.Children.Add(Lab("Animation"));
        _aDetails.Children.Add(Hint("Pick a ninja, then one of their animations."));
        return Columns(Side(left, true), centre, Side(new ScrollViewer { Content = _aDetails }, false));
    }

    async void AnimActivated()
    {
        Project("Animation", "BROWSING");
        _actions.Children.Clear();
        Status(viewer: "ready", selected: "—", right: "orbit camera");
        _aTimer.Start();
        // test hooks: --anim-ninja KEY, --anim-clip "name part", --anim-frame F (paused there)
        // test hook: --anim-wear <fbx|obj>: the --anim-ninja (else Hiro) wears that model (as if imported onto them in Model Studio)
        if (Program.Arg("--anim-wear") is { } wear && File.Exists(wear) && HiroBody.Named(Program.Arg("--anim-ninja") ?? "hiro") is { } wn && BodyLayer(wn) is null)
            try { await ImportModelFile(PyStudio.Targets.First(x => x.Key == wn.Targets[0]), wear); } catch (Exception e) { App.Log("anim-wear", e); }
        int first = Math.Max(0, Array.FindIndex(AnimSets, a => a.Key == Program.Arg("--anim-ninja")));
        if (_aNinjas.SelectedIndex < 0) _aNinjas.SelectedIndex = first;
        else if (_aSets is null) await PickNinjaSafe(_aNinja);            // (the game folder was not set the first time)
        else { FillClips(); if (HiroBody.Named(_aNinja) is not null) await ShowCharacter(_aNinja); }       // (their body may have changed in Model Studio)
        if (Program.Arg("--anim-clip") is { } cq)
        {
            for (int w = 0; w < 200 && !_rigged.ContainsKey(_aNinja); w++) await Task.Delay(100);
            await Task.Delay(300);
            int at = _aShown.FindIndex(c => c.Name.Contains(cq, StringComparison.OrdinalIgnoreCase));
            if (at >= 0) _aClips.SelectedIndex = at;
            for (int w = 0; w < 100 && at >= 0 && _aClip?.Name != _aShown[at].Name; w++) await Task.Delay(100);
            if (int.TryParse(Program.Arg("--anim-sword"), out var sw)) _aSwordAt.SelectedIndex = sw;
            await Task.Delay(300);
            if (double.TryParse(Program.Arg("--anim-frame"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fr))
            { SetPlaying(false); _aPhase = fr; _aSlider.Value = fr; PoseAt(fr); }
        }
        if (float.TryParse(Program.Arg("--anim-yaw"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var yaw))
            _aView.SetOrbit(yaw, 0.15f);
        if (int.TryParse(Program.Arg("--anim-bone"), out var bone)) _aBones!.Pick(bone);
        if (Program.Has("--sim-anims")) await SimulateAnims();
    }

    /// <summary>--sim-anims: every clip of every ninja, posed at its start, middle and end; the odd ones go to the log.</summary>
    async Task SimulateAnims()
    {
        foreach (var (key, set, _) in AnimSets)
        {
            _aNinjas.SelectedIndex = Array.FindIndex(AnimSets, a => a.Key == key);
            for (int w = 0; w < 600 && !(_aShownKey.Split('+')[0] == "anim:" + key && _rigged.ContainsKey(key) && _aShown.Count > 0); w++) await Task.Delay(100);
            await Task.Delay(300);
            if (!_rigged.TryGetValue(key, out var r)) { App.Log("sim-anims", new Exception(key + ": not there")); continue; }
            var odd = new List<string>(); int other = 0, unread = 0;
            var rest = r.Rig.Bones.Select(b => b.World.Translation).ToArray();
            var sizes = new SortedDictionary<string, int>();
            float tall = rest.Max(p => p.Y) - rest.Min(p => p.Y);
            var places = new SortedDictionary<string, int>();
            foreach (var (level, i, name) in _aShown.OrderBy(x => x.Level))
            {
                var (anm, rig) = await OpenClips(key, level, r.Rig.Bones);
                AnmFile.Clip c;
                try { c = anm.Decode(i); } catch (Exception e) { unread++; odd.Add($"{name}: {e.Message}"); continue; }
                if (key == "hiro")
                {
                    var plan = HiroSword.Plan(anm, rig, c); var p = string.Join(" then ", plan.Select(x => x.Sword)); places[p] = places.GetValueOrDefault(p) + 1;
                    if (plan.Count == 0 || plan[0].From != 0 || plan.Any(x => x.From > c.MaxFrame)) odd.Add($"{name}: the sword's steps {string.Join(", ", plan)} of {c.MaxFrame}");
                }
                var o = rig.OtherBody(c); if (o is { } size) { other++; if (size > 2) odd.Add($"{name}: legs x{size:0.0}"); var l = size.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture); sizes[l] = sizes.GetValueOrDefault(l) + 1; }
                // a track of a clip made for this body that puts its bone somewhere else is on the wrong bone
                if (o is null)
                    foreach (var t in c.Tracks)
                        if (rig.BoneOf(t) is var b && b > 3 && t.Pos.Length > 0 && !r.Rig.Bones[b].Name.Contains("attach") && System.Numerics.Vector3.Distance(t.Pos[0], r.Rig.Bones[b].Rest.Translation) > 2)
                            odd.Add($"{name}: {r.Rig.Bones[b].Name} is {System.Numerics.Vector3.Distance(t.Pos[0], r.Rig.Bones[b].Rest.Translation):0.0} away from its place");
                if (c.Tracks.Any(t => t.Pos.Any(p => !(p.Length() < 5000)))) odd.Add($"{name}: places that make no sense");
                float stretch = 0;
                foreach (float f in (float[])[0, c.MaxFrame / 2f, c.MaxFrame])
                {
                    var w = rig.Pose(c, f, o);
                    // how much a limb's length changes against the model's (a wrong bone order or body shows at once)
                    for (int b = 1; b < w.Length; b++)
                    {
                        int p = r.Rig.Bones[b].Parent; if (p <= 0 || r.Rig.Bones[b].Name is not ("LEFT_CALF" or "RIGHT_CALF" or "LEFT_FOOT" or "RIGHT_FOOT" or "LEFT_FOREARM" or "RIGHT_FOREARM" or "LEFT_HAND" or "RIGHT_HAND" or "HEAD")) continue;
                        stretch = Math.Max(stretch, Math.Abs(System.Numerics.Vector3.Distance(w[b].Translation, w[p].Translation) - System.Numerics.Vector3.Distance(rest[b], rest[p])) / tall);
                    }
                }
                if (stretch > 0.02f) odd.Add($"{name}: a limb {stretch * 100:0}% of the body off{(o is null ? "" : " (another body)")}");
            }
            App.Log("sim-anims", new Exception($"{key} ({set}): {_aShown.Count} clips from {_aShown.Select(x => x.Level).Distinct().Count()} levels, {unread} unread{string.Concat(places.Select(x => $", sword {x.Key}: {x.Value}"))}, {other} made for another body ({string.Join(", ", sizes.Select(x => $"legs x{x.Key}: {x.Value}"))}), {odd.Count} odd" + string.Concat(odd.Take(25).Select(x => Environment.NewLine + "  " + x))));
        }
        Close();
    }

    async Task PickNinjaSafe(string key)
    {
        try { await PickNinja(key); }
        catch (Exception e) { App.Log("anim ninja", e); SetHint(_aState, "Couldn't read that ninja: " + e.Message, "bad"); Status(viewer: "ready"); }
    }

    async Task PickNinja(string key)
    {
        _aNinja = key;
        SetPlaying(false);
        _aClip = null; _aPicked = null; _aRig = null; _aOther = null;
        _aClips.ItemsSource = null; _aShown = [];
        ShowClipDetails();
        if (_aSets is null)
        {
            var levels = ModelLevels();
            SetHint(_aState, "Reading the animations…", "");
            var sets = await Task.Run(() => ReadAnimSets(levels));
            if (sets.Values.Any(s => s.Count > 0)) _aSets ??= sets;
        }
        if (_aNinja != key) return;                     // picked someone else meanwhile
        if (_aSets is null) { SetHint(_aState, "The levels with the animations are not in the game folder — set the game folder in Settings.", "bad"); return; }
        FillClips();
        await ShowCharacter(key);
        if (_aNinja != key) return;
        ShowClipDetails();
        if (_aPicked is { } early && _aClip is null) await PickClip(early);          // (picked before the character was there)
    }

    /// <summary>The clips of the picked ninja's set, filtered by the search.</summary>
    void FillClips()
    {
        if (_aSets is null) return;
        var all = _aSets[_aNinja];
        string q = (_aSearch.Text ?? "").Trim();
        _aShown = [.. all.Where(c => q.Length == 0 || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
        _aClips.ItemsSource = _aShown.Select(c =>
        {
            var (cat, variant) = Split(c.Name);
            var item = new ListBoxItem
            {
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = variant, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = cat, FontSize = 10, Foreground = Brush.Parse("#9C8C74"), TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                },
            };
            ToolTip.SetTip(item, c.Name);
            return item;
        }).ToList();
        _aClipLab.Text = $"ANIMATIONS · {_aShown.Count}";
        SetHint(_aState, $"{CollectionOf(_aNinja)} animation set · {all.Count} clips in the game files", "");
    }

    /// <summary>"Movement/Ninja/Run#forward_02" -> ("Movement / Ninja / Run", "forward 02").</summary>
    static (string Cat, string Variant) Split(string name)
    {
        int h = name.IndexOf('#');
        string path = h >= 0 ? name[..h] : name, v = h >= 0 ? name[(h + 1)..] : name;
        return (path.Replace("/", " / "), v.Replace('_', ' '));
    }

    /// <summary>The character in the view, on its own skeleton.</summary>
    async Task ShowCharacter(string key)
    {
        string mine = "anim:" + key;        // ⚠ the key of THIS load: another pick may change _aShownKey while it runs
        _aShownKey = mine;
        if (!_rigged.ContainsKey(key))
        {
            Status(viewer: "loading…");
            if (_gameDataTask is { } reading)           // the first start: the ninjas are being read from the game right now
            {
                SetHint(_aState, "Reading the ninjas from the game, only this once…", "");
                await reading;
                if (_aShownKey != mine) return;
                FillClips();
            }
            var target = PyStudio.TargetsOf(key).First(); var levels = ModelLevels(); var assets = AssetsHere;
            ModelData? m = null;
            var info0 = await LoadParts(_aView, mine, () => (m = GameModels.Target(assets, levels, target)) is null ? null : GameModels.View(m));
            Status(viewer: "ready");
            if (info0 is null || m is null) { SetHint(_aState, "The ninjas aren't in this studio's assets yet — set the game folder in Settings; they are read from it.", "bad"); return; }
            _rigged[key] = new Rigged(m, new CharRig(m.Bones, []));             // (a clip brings its own: OpenClips)
        }
        if (_aShownKey != mine) return;           // picked someone else meanwhile
        // the ninja in a body of the user's own
        if (_aWear.IsChecked == true && HiroBody.Named(key) is { } bn && BodyLayer(bn) is { } bl)
        {
            string? worn = null;
            try { worn = await WornBody(bl, bn, key); }
            catch (Exception e) { App.Log("anim body", e); Toast($"Your model couldn't be put on {bn.Name}: " + e.Message); }
            if (_aShownKey != mine) return;
            if (worn is not null) _aShownKey = mine = worn;
        }
        if (_aView.Info(mine) is not { } info) return;
        _aBones!.Set(_rigged[key].Rig.Bones, (info.Max - info.Min).Y);
        _aView.ShowSingle(mine);
        _aView.FrameBounds(info.Min, info.Max);
        PoseAt(0);
    }

    /// <summary>
    /// A ninja in a model imported onto them (as the game will have them: the model on their bones; Hiro keeps his sword,
    /// holster and, if kept, backpack), in the view; its key. Made again only when the model changed.
    /// </summary>
    async Task<string?> WornBody(Layer l, BodyNinja n, string anim)
    {
        if (!_rigged.TryGetValue(anim, out var rg) || await HimOf(n) is not { } him) return null;
        string key = $"anim:{anim}+{l.Id}.{l.Stamp}.{l.Matrix().GetHashCode()}.{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(l.TexPng)}";
        if (_aBodies.ContainsKey(key) && _aView.Info(key) is not null) return key;
        foreach (var old in _aBodies.Keys.Where(k => k != key).ToList()) { _aView.Forget(old); _aBodies.Remove(old); }
        var (uv0, png, pack, hiro) = (l.Uv, l.Uv is null ? null : l.TexPng, n.Pack && l.KeepPack, n.Who == "hiro");
        var m = await Task.Run(() =>
        {
            var (pos, idx, bones, w, _) = FitBody(l, him);
            var nrm = HiroBody.Normals(pos, idx);
            float[]? uv = null;
            if (uv0 is not null) { uv = (float[])uv0.Clone(); for (int i = 1; i < uv.Length; i += 2) uv[i] = 1f - uv[i]; }        // (the file's way up to the game's)
            var parts = hiro ? rg.Model.Parts.Where(p => p.Texture is HiroSword.Sword or HiroSword.Holster || (pack && p.Texture == "Pack")).ToList() : [];
            parts.Add(new ModelPart(l.Name, n.Material, pos, [.. nrm.SelectMany(v => new[] { v.X, v.Y, v.Z })], uv, idx, null, png, n.Slot, false, bones, w));
            return new ModelData(l.Name, parts, rg.Model.Bones);
        });
        _aBodies[key] = m;
        return await LoadParts(_aView, key, () => GameModels.View(m)) is null ? null : key;
    }

    async Task PickClip(ClipRef pick)
    {
        _aPicked = pick;
        if (!_rigged.TryGetValue(_aNinja, out var r)) return;           // (not there yet: PickNinja comes back for it)
        try
        {
            string ninja = _aNinja;
            var (anm, rig) = await OpenClips(ninja, pick.Level, r.Rig.Bones);
            if (_aPicked != pick || _aNinja != ninja) return;           // picked another meanwhile
            var clip = anm.Decode(pick.Index);
            _aSword = ninja == "hiro" ? HiroSword.Plan(anm, rig, clip) : [];
            (_aClip, _aRig, _aOther) = (clip, rig, rig.OtherBody(clip));
        }
        catch (Exception e) { Toast("That animation couldn't be read: " + e.Message); App.Log("anim decode", e); return; }
        StartClip();
        ShowClipDetails();
    }

    void StartClip()
    {
        if (_aClip is null) return;
        _aSlider.Maximum = Math.Max(1, _aClip.MaxFrame);
        _aPhase = 0;
        SetPlaying(true);
        PoseAt(0);
    }

    double Speed => _aSpeed.SelectedIndex switch { 0 => 0.25, 1 => 0.5, 3 => 1.5, 4 => 2, _ => 1 };

    void RestartClock() { _aClock.Restart(); }

    void SetPlaying(bool on)
    {
        if (on && _aClip is null) on = false;
        if (!on && _aPlaying) _aPhase = CurrentFrame();
        _aPlaying = on;
        _aPlay.Content = on ? "Pause" : "Play";
        RestartClock();
    }

    double CurrentFrame()
    {
        if (_aClip is null) return 0;
        if (!_aPlaying) return _aPhase;
        double f = _aPhase + _aClock.Elapsed.TotalSeconds * _aClip.Fps * Speed;
        double len = Math.Max(1, _aClip.MaxFrame);
        if (_aLoop.IsChecked == true) f %= len;
        else if (f >= len) { f = len; _aPhase = len; _aPlaying = false; _aPlay.Content = "Play"; }
        return f;
    }

    void Tick()
    {
        if (_mode != "anim" || !_aPlaying || _aClip is null) return;
        double f = CurrentFrame();
        if (!_aScrubbing) { _aScrubbing = false; _aSlider.Value = f; }
        PoseAt(f);
    }

    /// <summary>The shown character posed at frame f of the clip (the bind pose without one): CPU skinning, positions only to the GPU.</summary>
    void PoseAt(double f)
    {
        if (_aClip is not null) f = Math.Clamp(f, 0, Math.Max(0, _aClip.MaxFrame));
        _aFrame.Text = _aClip is null ? "bind pose" : $"frame {f:0.0} / {_aClip.MaxFrame}";
        string who = _aShownKey.StartsWith("anim:") ? _aShownKey[5..].Split('+')[0] : "";
        if (!_rigged.TryGetValue(who, out var rg) || rg.Rig.Bones.Length == 0) return;
        var model = _aBodies.GetValueOrDefault(_aShownKey) ?? rg.Model;          // (Hiro in a body of the user's own)
        var world = (_aRig ?? rg.Rig).Pose(_aClip, f, _aOther);
        // some story scenes take him 15 m away, a fish swims under the floor: here nobody goes further than stays in view
        if (Array.FindIndex(rg.Rig.Bones, b => b.Parent == 0) is >= 0 and var hips)
        {
            var bind = rg.Rig.Bones[hips].World.Translation; var gone = world[hips].Translation - bind;
            float aside = MathF.Sqrt(gone.X * gone.X + gone.Z * gone.Z), room = bind.Y;                 // (their own size: how high the hips are)
            float k = aside > room ? room / aside : 1;
            var shift = new System.Numerics.Vector3(gone.X * k, Math.Clamp(gone.Y, -room * 0.6f, room * 1.2f), gone.Z * k) - gone;
            if (shift != default) for (int b = 0; b < world.Length; b++) world[b].Translation += shift;
        }
        var skin = rg.Rig.Skin(world);
        var at = SwordAt(f);
        float[]? Held(ModelPart p) => who != "hiro" ? null : p.Texture switch
        {
            HiroSword.Sword => HiroSword.Move(p, at.Sword, rg.Rig, world),
            HiroSword.Holster => HiroSword.Move(p, at.Holster, rg.Rig, world),
            _ => null,
        };
        List<float[]?> outp = [.. model.Parts.Select(p => Held(p) ?? (p.Bones is { } b && p.Weights is { } w ? CharRig.Move(p.Pos, b, w, skin) : null))];
        var now = (at.Sword, at.Holster) switch
        {
            (HiroSword.Place.RightHand, HiroSword.Place.LeftHand) => "In his right hand, the holster in his left.",
            (HiroSword.Place.RightHand, _) => "In his hand.",
            (HiroSword.Place.Gone, _) => _aSwordAt.SelectedIndex == 3 ? "Hidden." : "Gone: he is an animal here.",
            _ => "In the holster on his back.",
        };
        if (_aSwordNow.Text != now) _aSwordNow.Text = now;
        _aView.UpdatePositions(_aShownKey, outp);
        _aBones!.Pose(world);
        if (Program.Has("--anim-log"))
        {
            var mn = new System.Numerics.Vector3(float.MaxValue); var mx = new System.Numerics.Vector3(float.MinValue);
            foreach (var o in outp) if (o is not null) for (int i = 0; i + 2 < o.Length; i += 3) { var q = new System.Numerics.Vector3(o[i], o[i + 1], o[i + 2]); mn = System.Numerics.Vector3.Min(mn, q); mx = System.Numerics.Vector3.Max(mx, q); }
            App.Log("anim-pose", new Exception($"{who} f={f:0.0} posed box {mn} .. {mx}"));
        }
    }

    void ShowClipDetails()
    {
        _aDetails.Children.Clear();
        var s = PyStudio.Subjects.First(x => x.Key == _aNinja);
        _aDetails.Children.Add(Lab(s.Label));
        if (_aClip is null) { _aDetails.Children.Add(WithTop(Hint("Pick an animation on the left."), 8)); Sword(); Body(); Bones(); return; }
        var (cat, variant) = Split(_aClip.Name);
        _aDetails.Children.Add(WithTop(Lab("Animation"), 12));
        _aDetails.Children.Add(new TextBlock { Text = variant, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        _aDetails.Children.Add(new TextBlock { Text = cat, FontSize = 11, Foreground = Brush.Parse("#9C8C74"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 10) });
        void Row(string k, string v) => _aDetails.Children.Add(new DockPanel { Margin = new Thickness(0, 2), Children = { new TextBlock { Text = k, Width = 90, Foreground = Brush.Parse("#9C8C74"), FontSize = 11.5, [DockPanel.DockProperty] = Dock.Left }, new TextBlock { Text = v, FontSize = 11.5 } } });
        Row("Frames", $"{_aClip.MaxFrame + 1}");
        Row("Speed", $"{_aClip.Fps} fps");
        Row("Length", $"{(_aClip.MaxFrame + 1) / (double)_aClip.Fps:0.00} s");
        Row("Bones", _rigged.TryGetValue(_aNinja, out var rg) ? $"{_aClip.Tracks.Select((_aRig ?? rg.Rig).BoneOf).Where(b => b > 0).Distinct().Count()} of {rg.Rig.Bones.Length} move" : $"{_aClip.Tracks.Count} move");
        if (rg is not null)
        {
            var (far, turn) = CharRig.Travel(_aClip, _aRig ?? rg.Rig);
            if (far > 1) Row("Travels", $"{far / 100:0.00} m");             // (in the game; here the character stays in view)
            if (turn > 1) Row("Turns", $"{turn:0}°");
        }
        Row("Set", CollectionOf(_aNinja));
        Row("Clip", $"#{_aClip.Index}");
        if (_aPicked is { } from) Row("From", LevelLabel(from.Level));
        if (_aOther is { } legs && Math.Abs(legs - 1) > 0.01f)           // (a clip for the arms alone has no legs to compare)
            _aDetails.Children.Add(WithTop(Hint($"This one was made for a {(legs > 1 ? "smaller" : "bigger")} body, so it is fitted to {s.Label}'s own size here."), 12));
        Sword();
        Body();
        Bones();

        void Sword()
        {
            if (_aNinja != "hiro" || !_rigged.ContainsKey("hiro")) return;
            _aDetails.Children.Add(Lab("Sword", 14));
            _aDetails.Children.Add(_aSwordAt);
            _aDetails.Children.Add(WithTop(_aSwordNow, 6));
        }
        void Body()
        {
            if (HiroBody.Named(_aNinja) is not { } n || !_rigged.ContainsKey(_aNinja) || BodyLayer(n) is not { } bl) return;
            if (_aWear.Parent is Panel had) had.Children.Remove(_aWear);
            _aDetails.Children.Add(Lab($"{n.Name}'s body", 14));
            _aDetails.Children.Add(_aWear);
            _aDetails.Children.Add(WithTop(Hint($"{bl.Name}, imported onto {n.Name} in Model Studio."), 4));
        }
        void Bones() { if (_rigged.ContainsKey(_aNinja)) _aDetails.Children.Add(_aBones!.Panel()); }
    }
}
