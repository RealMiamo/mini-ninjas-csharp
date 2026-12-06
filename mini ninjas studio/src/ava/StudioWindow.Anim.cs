using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The ANIMATION tab: the ninjas, and every animation each one has -- straight from the game's
/// files (C01's .ANM: its clip names, the per-skeleton collections, the compressed key streams).
/// Picking a clip plays it on the character.
/// </summary>
/// <remarks>
/// (the author 2026-12-01: "now lets add the animations from the game i want the animation tab too first
/// start with displaying the ninjas and click on any animation they have".)
/// <list type="bullet">
/// <item>Playback is the file-based pipeline (AnmFile + HiroRig): it matches the Python
/// anm_fk_export.py palettes to 1e-5. Hiro is the only ninja whose skin weights and skeleton
/// constants are known so far; the others list their clips and show their model, and a clip can be
/// previewed on Hiro meanwhile.</item>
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

    AnmFile? _anm;
    HiroRig? _rig;
    string _aNinja = "hiro";
    List<int> _aClipIdx = [];
    AnmFile.Clip? _aClip;
    double _aPhase;                     // where in the clip (frames) when the clock last restarted
    bool _aPlaying, _aScrubbing;
    List<PyStudio.SkinPart>? _hiroSkin;

    /// <summary>One drawn part as the skinning needs it: bind positions, 4 skeleton bones + weights a vertex.</summary>
    sealed class RigPart { public float[] Pos = []; public int[] Bones = []; public float[] W = []; public bool Skinned; }

    /// <summary>A posable character: its parts, and (for a ninja wearing Hiro's bones) the fit between its size and Hiro's.</summary>
    sealed class Rigged
    {
        public List<RigPart> Parts = [];
        public System.Numerics.Vector3 MinT, SizeT, MinH, SizeH;
        public bool Fitted;
        public System.Numerics.Vector3 ToHiro(System.Numerics.Vector3 p) => MinH + (p - MinT) / SizeT * SizeH;
        public System.Numerics.Vector3 FromHiro(System.Numerics.Vector3 p) => MinT + (p - MinH) / SizeH * SizeT;
    }
    readonly Dictionary<string, Rigged> _rigged = [];
    string _aShownKey = "";

    static readonly (string Key, string Collection)[] AnimSets =
    [
        ("hiro", "Ninja"), ("master", "NinjaMaster"), ("futo", "Futo"),
        ("suzume", "Ninja"), ("tora", "Ninja"), ("kunoichi", "Ninja"), ("shun", "Ninja"),
    ];

    string CollectionOf(string ninja) => AnimSets.FirstOrDefault(a => a.Key == ninja).Collection ?? "Ninja";

    Control BuildAnim()
    {
        _aView.Mode = SceneView.CameraMode.Orbit;
        _aView.MirrorZ = true;                  // the game's world is left-handed (as the Level Editor): unmirrored, left and right swap
        foreach (var (key, coll) in AnimSets)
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
                            new TextBlock { Text = key == "hiro" ? "his own bones" : $"{coll} set · on Hiro's bones", FontSize = 10.5, Foreground = Brush.Parse("#9C8C74") },
                        } },
                    },
                },
            });
        }
        _aNinjas.SelectionChanged += (_, _) => { if (_aNinjas.SelectedItem is ListBoxItem { Tag: string k }) _ = PickNinja(k); };
        _aClips.SelectionChanged += (_, _) => { int i = _aClips.SelectedIndex; if (i >= 0 && i < _aClipIdx.Count) PickClip(_aClipIdx[i]); };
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
        bind.Click += (_, _) => { SetPlaying(false); _aClip = null; _aClips.SelectedIndex = -1; PoseAt(0); ShowClipDetails(); };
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
        var centre = new Grid { Children = { _aView, hint, transport } };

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
        if (_anm is null)
        {
            SetHint(_aState, "Reading the game's animations…", "");
            try
            {
                var zip = FindC01();
                if (zip is null) { SetHint(_aState, "C01 (the Ninja Village) is not in the game folder — set the game folder in Settings.", "bad"); return; }
                (_anm, _rig) = await Task.Run(() =>
                {
                    var anm = AnmFile.FromZip(zip);
                    using var z = System.IO.Compression.ZipFile.OpenRead(zip);
                    var e = z.Entries.First(x => x.FullName.EndsWith(".prm", StringComparison.OrdinalIgnoreCase));
                    using var st = e.Open(); using var ms = new MemoryStream(); st.CopyTo(ms);
                    return (anm, new HiroRig(ms.ToArray()));
                });
            }
            catch (Exception ex) { App.Log("anim load", ex); SetHint(_aState, "Couldn't read the animations: " + ex.Message, "bad"); return; }
        }
        if (_aNinjas.SelectedIndex < 0) _aNinjas.SelectedIndex = 0;
        else FillClips();
        _aTimer.Start();
        // test hooks: --anim-ninja KEY, --anim-clip "name part", --anim-frame F (paused there)
        if (Program.Arg("--anim-ninja") is { } nk && AnimSets.Any(a => a.Key == nk)) { _aNinjas.SelectedIndex = Array.FindIndex(AnimSets, a => a.Key == nk); await Task.Delay(1500); }
        if (Program.Arg("--anim-clip") is { } cq)
        {
            for (int w = 0; w < 50 && _hiroSkin is null; w++) await Task.Delay(100);
            int at = _aClipIdx.FindIndex(i => _anm!.Names[i].Contains(cq, StringComparison.OrdinalIgnoreCase));
            if (at >= 0) _aClips.SelectedIndex = at;
            await Task.Delay(600);
            if (double.TryParse(Program.Arg("--anim-frame"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fr))
            { SetPlaying(false); _aPhase = fr; _aSlider.Value = fr; PoseAt(fr); }
        }
        if (float.TryParse(Program.Arg("--anim-yaw"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var yaw))
            _aView.SetOrbit(yaw, 0.15f);
    }

    string? FindC01()
    {
        foreach (var root in new[] { _api.GamePath(), LevelBuild.PlayDir(Api.AppDir, _api.GamePath()) ?? "" })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var f = Path.Combine(root, "Scenes", "Locations", "C01", "C01_NinjaVillage_Main.zip");
            if (File.Exists(f)) return f;
        }
        return null;
    }

    async Task PickNinja(string key)
    {
        _aNinja = key;
        SetPlaying(false);
        _aClip = null;
        FillClips();
        await ShowCharacter(key);
        ShowClipDetails();
    }

    /// <summary>The clips of the picked ninja's set, filtered by the search.</summary>
    void FillClips()
    {
        if (_anm is null) return;
        var coll = CollectionOf(_aNinja);
        var all = _anm.Collections.GetValueOrDefault(coll) ?? [];
        string q = (_aSearch.Text ?? "").Trim();
        _aClipIdx = [.. all.Where(i => !_anm.Names[i].StartsWith("_Test/") && (q.Length == 0 || _anm.Names[i].Contains(q, StringComparison.OrdinalIgnoreCase)))
                            .OrderBy(i => _anm.Names[i], StringComparer.OrdinalIgnoreCase)];
        _aClips.ItemsSource = _aClipIdx.Select(i =>
        {
            var (cat, variant) = Split(_anm.Names[i]);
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
            ToolTip.SetTip(item, _anm.Names[i]);
            return item;
        }).ToList();
        _aClipLab.Text = $"ANIMATIONS · {_aClipIdx.Count}";
        SetHint(_aState, $"{coll} animation set · {all.Count} clips in the game files", "");
    }

    /// <summary>"Movement/Ninja/Run#forward_02" -> ("Movement / Ninja / Run", "forward 02").</summary>
    static (string Cat, string Variant) Split(string name)
    {
        int h = name.IndexOf('#');
        string path = h >= 0 ? name[..h] : name, v = h >= 0 ? name[(h + 1)..] : name;
        return (path.Replace("/", " / "), v.Replace('_', ' '));
    }

    /// <summary>The character in the view: Hiro skinned (posable), the others as their static model.</summary>
    async Task ShowCharacter(string key)
    {
        string mine = "anim:" + key;        // ⚠ the key of THIS load: another pick may change _aShownKey while it runs
        _aShownKey = mine;
        if (key == "hiro")
        {
            if (_hiroSkin is null)
            {
                var t = PyStudio.Targets.First(x => x.Key == "hiro");
                _hiroSkin = await Task.Run(() => PyStudio.SkinParts(Api.AssetsPath, t));
                if (_hiroSkin is null) { Toast("Hiro's model isn't in this studio's assets — set the game folder in Settings; the ninjas are read from it."); return; }
                var parts = await Task.Run(() =>
                {
                    var cache = new Dictionary<byte[], (byte[] Rgba, int W, int H)?>(ReferenceEqualityComparer.Instance);
                    return _hiroSkin.Select(sp =>
                    {
                        var p = sp.Mesh;
                        (byte[] Rgba, int W, int H)? tx = null;
                        if (p.Png is { } png) { if (!cache.TryGetValue(png, out tx)) cache[png] = tx = DecodePng(png); }
                        return new SceneView.Part(p.Group, p.Pos, p.Idx, p.Uv, tx?.Rgba, tx?.W ?? 0, tx?.H ?? 0, p.Cut);
                    }).ToList();
                });
                _aView.AddParts("anim:hiro", parts);
            }
            if (!_rigged.ContainsKey("hiro") && _hiroSkin is not null && _rig is not null) _rigged["hiro"] = HiroRigged();
        }
        else
        {
            await LoadParts(_aView, mine, () => _api.SubjectParts(key));
            if (!_rigged.ContainsKey(key))
            {
                await LoadHiroRig();
                if (_rigged.TryGetValue("hiro", out var hiro))
                {
                    Status(viewer: "rigging…");
                    float neckY = _rig!.BindJoint(4).Y, headY = _rig.BindJoint(5).Y;
                    var r = await Task.Run(() => TransferRig(hiro, _api.SubjectParts(key), neckY, headY));
                    if (r is not null) _rigged[key] = r;
                    Status(viewer: "ready");
                }
            }
        }
        if (_aShownKey != mine) return;           // picked someone else meanwhile
        if (_aView.Info(mine) is { } info)
        {
            _aView.ShowSingle(mine);
            _aView.FrameBounds(info.Min, info.Max);
        }
    }

    /// <summary>Hiro's skin and rig loaded (without showing him) -- the other ninjas borrow his bones.</summary>
    async Task LoadHiroRig()
    {
        if (_rigged.ContainsKey("hiro") || _rig is null) return;
        var t = PyStudio.Targets.First(x => x.Key == "hiro");
        _hiroSkin ??= await Task.Run(() => PyStudio.SkinParts(Api.AssetsPath, t));
        if (_hiroSkin is not null) _rigged["hiro"] = HiroRigged();
    }

    /// <summary>Hiro's own skin: his palette slots turned into skeleton bones.</summary>
    Rigged HiroRigged()
    {
        var r = new Rigged();
        foreach (var sp in _hiroSkin!)
        {
            var rp = new RigPart { Pos = sp.Mesh.Pos, Bones = new int[sp.Slots.Length], W = sp.Weights, Skinned = sp.Palette.Length > 0 && _rig!.SlotMaps.ContainsKey(sp.Palette) };
            if (rp.Skinned)
            {
                var map = _rig!.SlotMaps[sp.Palette];
                for (int i = 0; i < sp.Slots.Length; i++) rp.Bones[i] = map.TryGetValue(sp.Slots[i], out int b) ? b : -1;
            }
            r.Parts.Add(rp);
        }
        return r;
    }

    /// <summary>
    /// Another ninja on HIRO'S BONES (the author 2026-12-01: "add hiros bones then"): their model is fitted
    /// onto Hiro's (bounding boxes matched, feet on the floor), and every vertex takes the bone
    /// weights of the nearest points of Hiro's skin, blended by distance (top 4 bones kept). Posing
    /// happens in Hiro's space and is mapped back to the ninja's own size. An approximation until
    /// their own skeletons are decoded.
    /// </summary>
    static Rigged? TransferRig(Rigged hiro, List<MeshPart>? target, float neckY = float.MaxValue, float headY = float.MaxValue)
    {
        if (target is null || target.Count == 0) return null;
        // Hiro's skin as reference points: his BODY (the Hiro-textured skinned parts), each with its bone weights
        var refP = new List<System.Numerics.Vector3>(); var refB = new List<int[]>(); var refW = new List<float[]>();
        var hMin = new System.Numerics.Vector3(float.MaxValue); var hMax = new System.Numerics.Vector3(float.MinValue);
        foreach (var rp in hiro.Parts.Where(p => p.Skinned).Take(4))
            for (int v = 0; v < rp.Pos.Length / 3; v++)
            {
                var p = new System.Numerics.Vector3(rp.Pos[v * 3], rp.Pos[v * 3 + 1], rp.Pos[v * 3 + 2]);
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
                refP.Add(p); refB.Add(rp.Bones[(v * 4)..(v * 4 + 4)]); refW.Add(rp.W[(v * 4)..(v * 4 + 4)]);
                hMin = System.Numerics.Vector3.Min(hMin, p); hMax = System.Numerics.Vector3.Max(hMax, p);
            }
        if (refP.Count == 0) return null;
        var tMin = new System.Numerics.Vector3(float.MaxValue); var tMax = new System.Numerics.Vector3(float.MinValue);
        foreach (var m in target)
            for (int v = 0; v < m.Pos.Length / 3; v++)
            {
                var p = new System.Numerics.Vector3(m.Pos[v * 3], m.Pos[v * 3 + 1], m.Pos[v * 3 + 2]);
                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)) { tMin = System.Numerics.Vector3.Min(tMin, p); tMax = System.Numerics.Vector3.Max(tMax, p); }
            }
        var r = new Rigged { Fitted = true, MinT = tMin, SizeT = System.Numerics.Vector3.Max(tMax - tMin, new(1e-3f)), MinH = hMin, SizeH = System.Numerics.Vector3.Max(hMax - hMin, new(1e-3f)) };
        const int K = 6;
        var bestD = new float[K]; var bestI = new int[K];
        var acc = new Dictionary<int, float>();
        foreach (var m in target)
        {
            int nv = m.Pos.Length / 3;
            var rp = new RigPart { Pos = m.Pos, Bones = new int[nv * 4], W = new float[nv * 4], Skinned = true };
            for (int v = 0; v < nv; v++)
            {
                var p = r.ToHiro(new System.Numerics.Vector3(m.Pos[v * 3], m.Pos[v * 3 + 1], m.Pos[v * 3 + 2]));
                for (int k = 0; k < K; k++) { bestD[k] = float.MaxValue; bestI[k] = -1; }
                for (int i = 0; i < refP.Count; i++)
                {
                    float d = System.Numerics.Vector3.DistanceSquared(p, refP[i]);
                    if (d >= bestD[K - 1]) continue;
                    int at = K - 1;
                    while (at > 0 && bestD[at - 1] > d) { bestD[at] = bestD[at - 1]; bestI[at] = bestI[at - 1]; at--; }
                    bestD[at] = d; bestI[at] = i;
                }
                acc.Clear();
                for (int k = 0; k < K; k++)
                {
                    if (bestI[k] < 0) continue;
                    float wk = 1f / (bestD[k] + 1e-2f);
                    var bb = refB[bestI[k]]; var ww = refW[bestI[k]];
                    for (int j = 0; j < 4; j++) if (ww[j] > 0 && bb[j] >= 0) acc[bb[j]] = acc.GetValueOrDefault(bb[j]) + wk * ww[j];
                }
                // the HEAD is rigid: a face that sticks out past Hiro's found his chin and neck as its
                // nearest skin and bent with the torso. Above his head joint everything follows the
                // head bone; between neck and head joints it blends in.
                if (p.Y > neckY && headY > neckY)
                {
                    float hw = Math.Clamp((p.Y - neckY) / (headY - neckY), 0f, 1f);
                    float tot = acc.Values.Sum();
                    if (tot > 0) foreach (var key in acc.Keys.ToList()) acc[key] = acc[key] / tot * (1 - hw);
                    acc[5] = acc.GetValueOrDefault(5) + hw;
                }
                var top = acc.OrderByDescending(kv => kv.Value).Take(4).ToList();
                float sum = top.Sum(kv => kv.Value);
                for (int j = 0; j < 4; j++)
                {
                    rp.Bones[v * 4 + j] = j < top.Count ? top[j].Key : -1;
                    rp.W[v * 4 + j] = j < top.Count && sum > 0 ? top[j].Value / sum : (j == 0 ? 1 : 0);
                }
            }
            r.Parts.Add(rp);
        }
        return r;
    }

    void PickClip(int index)
    {
        if (_anm is null) return;
        try { _aClip = _anm.Decode(index); }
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
        string who = _aShownKey.StartsWith("anim:") ? _aShownKey[5..] : "";
        if (_rig is null || !_rigged.TryGetValue(who, out var rg)) return;
        var skin = _rig.Skin(_aClip, f);
        if (rg.Fitted)
        {
            // ⚠ RIGID on a fitted rig: posing in Hiro's space and stretching back by an uneven
            // scale (Futo is 2.4x Hiro's width, 1.3x his height) SHEARED the limbs. Instead each
            // bone's joint is moved onto the ninja's proportions (bind and animated), and the
            // bone turns the points around that fitted joint by its real rotation:
            //   p' = Jt + R (p - J0),  J0 = fit(bind joint), Jt = fit(animated joint)
            var fitted = new float[skin.Length][];
            for (int b = 0; b < skin.Length; b++)
            {
                var m = skin[b];
                var tb = _rig.BindJoint(b);
                var tw = new System.Numerics.Vector3(
                    m[0] * tb.X + m[1] * tb.Y + m[2] * tb.Z + m[3],
                    m[4] * tb.X + m[5] * tb.Y + m[6] * tb.Z + m[7],
                    m[8] * tb.X + m[9] * tb.Y + m[10] * tb.Z + m[11]);
                var j0 = rg.FromHiro(tb); var jt = rg.FromHiro(tw);
                var t = jt - new System.Numerics.Vector3(m[0] * j0.X + m[1] * j0.Y + m[2] * j0.Z, m[4] * j0.X + m[5] * j0.Y + m[6] * j0.Z, m[8] * j0.X + m[9] * j0.Y + m[10] * j0.Z);
                fitted[b] = [m[0], m[1], m[2], t.X, m[4], m[5], m[6], t.Y, m[8], m[9], m[10], t.Z];
            }
            skin = fitted;
        }
        var outp = new List<float[]?>(rg.Parts.Count);
        foreach (var rp in rg.Parts)
        {
            if (!rp.Skinned) { outp.Add(null); continue; }
            var src = rp.Pos;
            var dst = new float[src.Length];
            int nv = src.Length / 3;
            for (int v = 0; v < nv; v++)
            {
                var p = new System.Numerics.Vector3(src[v * 3], src[v * 3 + 1], src[v * 3 + 2]);
                float x = p.X, y = p.Y, z = p.Z, ox = 0, oy = 0, oz = 0;
                for (int j = 0; j < 4; j++)
                {
                    float w = rp.W[v * 4 + j];
                    if (w == 0) continue;
                    int bone = rp.Bones[v * 4 + j];
                    if (bone < 0 || bone >= skin.Length) { ox += w * x; oy += w * y; oz += w * z; continue; }
                    var m = skin[bone];
                    ox += w * (m[0] * x + m[1] * y + m[2] * z + m[3]);
                    oy += w * (m[4] * x + m[5] * y + m[6] * z + m[7]);
                    oz += w * (m[8] * x + m[9] * y + m[10] * z + m[11]);
                }
                dst[v * 3] = ox; dst[v * 3 + 1] = oy; dst[v * 3 + 2] = oz;
            }
            outp.Add(dst);
        }
        _aView.UpdatePositions(_aShownKey, outp);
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
        if (_aNinja != "hiro")
            _aDetails.Children.Add(Hint($"{s.Label} moves on HIRO'S BONES: their model is fitted onto Hiro's size and each point copies the bone weights of the nearest part of Hiro's skin. Their own skeleton isn't decoded yet, so this is a close approximation, not the game's exact rig."));
        if (_aClip is null || _anm is null) { _aDetails.Children.Add(WithTop(Hint("Pick an animation on the left."), 8)); return; }
        var (cat, variant) = Split(_aClip.Name);
        _aDetails.Children.Add(WithTop(Lab("Animation"), 12));
        _aDetails.Children.Add(new TextBlock { Text = variant, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        _aDetails.Children.Add(new TextBlock { Text = cat, FontSize = 11, Foreground = Brush.Parse("#9C8C74"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 10) });
        void Row(string k, string v) => _aDetails.Children.Add(new DockPanel { Margin = new Thickness(0, 2), Children = { new TextBlock { Text = k, Width = 90, Foreground = Brush.Parse("#9C8C74"), FontSize = 11.5, [DockPanel.DockProperty] = Dock.Left }, new TextBlock { Text = v, FontSize = 11.5 } } });
        Row("Frames", $"{_aClip.MaxFrame + 1}");
        Row("Speed", $"{_aClip.Fps} fps");
        Row("Length", $"{(_aClip.MaxFrame + 1) / (double)_aClip.Fps:0.00} s");
        Row("Bones", $"{_aClip.Tracks.Count} animated");
        Row("Set", CollectionOf(_aNinja));
        Row("Clip", $"#{_aClip.Index}");
        _aDetails.Children.Add(WithTop(Hint("Read straight from the game's C01 animation file — the same decode verified frame-for-frame against the game."), 12));
    }
}
