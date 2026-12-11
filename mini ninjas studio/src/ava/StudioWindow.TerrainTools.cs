using System.Numerics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The Level Editor's TOOLBAR and ground tools, as the Python editor's leBar has them: one row of
/// tool buttons (✥ select, ⟳ turn, ⛰ sculpt, 🖌 paint, 🛤 path, 💧 water, 🌿 grass, 🚩 zones) and,
/// beside them, the SETTINGS of whichever tool is in hand -- inline in the bar, never a window.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "you didnt add the rest of the tools like i asked you too for the level editor.
/// the terrain tool is also not working and its not supposed too look like that" / "the tool is
/// supposed too add toolbar settings not an open window too change".)
/// <list type="bullet">
/// <item>Brushes (sculpt / paint / grass) stroke on a 55 ms timer while the button is held, like
/// lvlSculptStroke -- holding still keeps raising -- with Python's full strength. Sculpt: drag raises,
/// Shift lowers, Alt smooths, Ctrl levels to where the stroke began. A ring at the brush size (and
/// half of it) follows the cursor over the ground.</item>
/// <item>Paint = one layer per texture with a 0-255 weight per grid corner; weights compete
/// (lvlPaintDab). Path / water / zones = points laid on the ground; drag a point to move it,
/// Backspace takes the picked (or last) one away.</item>
/// <item>Everything is kept in the Python scene document's own fields (terrain.layers / paths /
/// water / grass / ground / tint / uv / bounds_*, doc.zones), so a .mnstudio round-trips.</item>
/// </list>
/// </remarks>
public partial class StudioWindow
{
    // ── state ───────────────────────────────────────────────────────────────────────────────

    string _tool = "select";
    string _sculptMode = "raise";
    float _brushR = 700, _brushS = 60, _paintR = 700, _paintFlow = 40, _grassR = 600;
    bool _brushBelow, _stroking;
    float? _levelTarget;
    string? _strokeBefore;
    Button? _tSelect;
    readonly Dictionary<string, Button> _toolBtns = [];
    readonly Dictionary<string, Control> _toolGroups = [];
    readonly DispatcherTimer _strokeTimer = new() { Interval = TimeSpan.FromMilliseconds(55) };
    Point _strokePt;
    KeyModifiers _strokeMods;
    Vector3? _brushAt;
    JsonArray? _zones;
    int _layerSel = -1, _pathSel = -1, _waterSel = -1, _zoneSel = -1, _grassSel = -1, _ptSel = -1;
    bool _growFront;            // a path grows from its FIRST point (its start was the end clicked last)
    bool _ptDragging, _ptMoved;
    bool _showBounds;
    bool _barSync;

    // the bar's live widgets
    readonly TextBlock _sculptInfo = BarText(""), _selInfo = BarText("Select and move — click, or drag a box"), _paintInfo = BarText(""),
        _pathInfo = BarText(""), _waterInfo = BarText(""), _grassInfo = BarText(""), _zoneInfo = BarText("");
    readonly Image _groundImg = new() { Width = 22, Height = 22 }, _paintImg = new() { Width = 22, Height = 22 }, _pathImg = new() { Width = 22, Height = 22 };
    readonly TextBlock _groundName = BarText("Ground…"), _paintName = BarText("Texture…"), _pathName = BarText("Texture…");
    readonly Border _tintSw = new() { Width = 26, Height = 22, CornerRadius = new CornerRadius(5), BorderBrush = Brush.Parse("#392F22"), BorderThickness = new Thickness(1) };
    NumericUpDown? _gRot, _gTile, _bReach, _bUp, _lRot, _lTile, _wY, _wDepth, _zW, _zH, _zD, _zY;
    Slider? _pathW, _pathF;
    TextBlock? _pathWOut, _pathFOut;
    CheckBox? _zAuto;
    readonly ComboBox _waterMat = new() { Width = 170, FontSize = 11.5 }, _grassKind = new() { Width = 240, FontSize = 11.5, MaxDropDownHeight = 520 };

    static TextBlock BarText(string t) => new() { Text = t, FontSize = 11.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center };

    // ── the catalogues (ground_palette, built from the game by PaletteBuild: every ground texture in the game, with a picture) ──

    sealed record GroundTex(string Name, string Short, string Level, int Index, int Txid, int[] Tint, JsonObject Entry, string Png);
    static List<GroundTex>? _groundCat;
    static List<(string Name, string Material, JsonObject Raw)>? _grassCat;
    static List<string>? _waterCat;
    static readonly Dictionary<string, (byte[] Rgba, int W, int H)?> _texRgba = [];
    static readonly Dictionary<string, Bitmap?> _texThumb = [];

    List<GroundTex> GroundCat()
    {
        if (_groundCat is not null) return _groundCat;
        var list = new List<GroundTex>();
        try
        {
            var dir = _api.GroundPaletteDir();
            if (dir is not null && JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "..", "ground_palette.json"))) is JsonObject d)
                foreach (var n in d["all"] as JsonArray ?? [])
                {
                    if (n is not JsonObject e) continue;
                    var src = (e["kinds"]?["base"] ?? e["kinds"]?["overlay"]) as JsonObject;
                    string sh = src?["short"]?.ToString() ?? "";
                    if (sh.Length == 0) continue;
                    var t = e["tint"] as JsonArray;
                    list.Add(new GroundTex(e["name"]?.ToString() ?? sh, sh, e["level"]?.ToString() ?? "", (int)Num0(e["index"]), (int)Num0(e["txid"]),
                        t is { Count: 3 } ? [(int)Num0(t[0]), (int)Num0(t[1]), (int)Num0(t[2])] : [255, 255, 255], e, Path.Combine(dir, sh + ".png")));
                }
            if (dir is not null && JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "grass_catalogue.json"))) is JsonObject g)
                _grassCat = [.. (g["kinds"] as JsonArray ?? []).OfType<JsonObject>().Select(k => (k["name"]?.ToString() ?? "", k["material"]?.ToString() ?? "", k))];
        }
        catch (Exception e) { App.Log("ground catalogue", e); }
        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return _groundCat = list;
    }

    List<(string Name, string Material, JsonObject Raw)> GrassCat() { GroundCat(); return _grassCat ??= []; }

    /// <summary>The template level's water looks (water.water_materials): its /Water/ materials, foam and falls left out.</summary>
    List<string> WaterCat()
    {
        if (_waterCat is not null) return _waterCat;
        var list = new List<string>();
        try
        {
            if (LevelBuild.FindBase(_api.GamePath()) is { } zip)
            {
                using var z = System.IO.Compression.ZipFile.OpenRead(zip);
                var e = z.Entries.First(x => x.FullName.EndsWith(".mat", StringComparison.OrdinalIgnoreCase));
                using var s = e.Open(); using var ms = new MemoryStream(); s.CopyTo(ms);
                var mat = ms.ToArray();
                var tbl = Mat.Table(mat);
                for (int i = 0; i < tbl.Length; i++)
                {
                    if (tbl[i] == 0) continue;
                    var nm = Mat.Name(mat, i);
                    if (nm.Length == 0) continue;
                    var sh = nm.Split('/')[^1];
                    if (!nm.Contains("/Water/") || !nm.StartsWith("Locations/") || sh.Contains("WaterLine") || sh.Contains("Foam") || sh.Contains("Fall") || sh.Contains("Alpha")) continue;
                    if (!list.Contains(sh)) list.Add(sh);
                }
            }
        }
        catch (Exception e) { App.Log("water looks", e); }
        if (list.Count == 0) list.Add("C02_Water_Lake_360_PS3");
        return _waterCat = list;
    }

    static (byte[] Rgba, int W, int H)? TexRgba(string png)
    {
        if (_texRgba.TryGetValue(png, out var t)) return t;
        try { t = File.Exists(png) ? DecodePng(File.ReadAllBytes(png)) : null; } catch { t = null; }
        return _texRgba[png] = t;
    }

    static Bitmap? TexThumb(string png)
    {
        if (_texThumb.TryGetValue(png, out var b)) return b;
        try { using var fs = File.OpenRead(png); b = Bitmap.DecodeToWidth(fs, 48); } catch { b = null; }
        return _texThumb[png] = b;
    }

    /// <summary>A grass's picture: the one decoded from the game WITH its transparency, else the plain one (no alpha).</summary>
    string GrassPng(string kind)
    {
        var dir = _api.GroundPaletteDir() ?? "";
        var real = Path.Combine(dir, kind + ".alpha.png");
        return File.Exists(real) ? real : Path.Combine(dir, kind + ".png");
    }

    void FillGrassKinds()
    {
        var keep = (_grassKind.SelectedItem as ComboBoxItem)?.Tag as string;
        _barSync = true;
        _grassKind.ItemsSource = GrassCat().Select(k => new ComboBoxItem
        {
            Tag = k.Name,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(4), ClipToBounds = true, Background = Brush.Parse("#2F2718"),
                                 Child = new Image { Source = GrassThumb(k.Name), Stretch = Stretch.UniformToFill } },
                    new TextBlock { Text = Pretty(k.Name.Replace("Plant_", "").Replace("_Scatter", "")), VerticalAlignment = VerticalAlignment.Center, Foreground = Brush.Parse("#ECE4D5") },
                },
            },
        }).ToList();
        _barSync = false;
        if (keep is not null) { _barSync = true; _grassKind.SelectedItem = (_grassKind.ItemsSource as List<ComboBoxItem>)?.FirstOrDefault(c => (string?)c.Tag == keep); _barSync = false; }
        SyncBar();
    }

    bool _grassPicsTried;

    /// <summary>
    /// Every grass's picture decoded from the level that ships it, with its real transparency, and
    /// kept beside the others as &lt;kind&gt;.alpha.png. The Python studio's pictures are flattened to
    /// RGB, and four grasses have none at all (the author 2026-12-01: "some of the grass images are
    /// missing"). Each level's .TEX is read once, off the UI thread; the picker and the blades are
    /// refreshed when it is done.
    /// </summary>
    async Task EnsureGrassPictures()
    {
        if (_grassPicsTried) return;
        _grassPicsTried = true;
        var dir = _api.GroundPaletteDir();
        if (dir is null) return;
        var todo = GrassCat().Where(k => !File.Exists(Path.Combine(dir, k.Name + ".alpha.png"))).ToList();
        if (todo.Count == 0) return;
        var shipped = PlaceAsset.ShippedLevels(_api.GamePath());
        int made = await Task.Run(() =>
        {
            int n = 0;
            foreach (var grp in todo.GroupBy(k => k.Raw["level"]?.ToString() ?? ""))
            {
                if (!shipped.TryGetValue(grp.Key, out var src)) continue;
                byte[] tex;
                try { tex = src.Tex; } catch { continue; }
                foreach (var k in grp)
                {
                    try
                    {
                        if (TexDecode.Decode(tex, (int)Num0(k.Raw["txid"])) is not { } t) continue;
                        var img = new MiniNinjas.Mods.Rgba(t.W, t.H);
                        t.Rgba.CopyTo(img.Pixels, 0);
                        File.WriteAllBytes(Path.Combine(dir, k.Name + ".alpha.png"), MiniNinjas.Mods.Png.Encode(img));
                        n++;
                    }
                    catch (Exception e) { App.Log("grass picture " + k.Name, e); }
                }
            }
            return n;
        });
        if (made == 0) return;
        foreach (var k in todo) { _texThumb.Remove(Path.Combine(dir, k.Name + ".png")); _grassTex.Remove(k.Name); }
        FillGrassKinds();
        RefreshOverlay();
    }

    Bitmap? GrassThumb(string kind) => File.Exists(GrassPng(kind)) ? TexThumb(GrassPng(kind)) : null;

    static (byte[] Rgba, int W, int H)? _tuft;
    static readonly Dictionary<string, (byte[] Rgba, int W, int H)> _grassTex = [];

    /// <summary>
    /// The catalogue's grass pictures are saved WITHOUT alpha -- the see-through part is plain black
    /// -- so drawn as they are, every card was a black square with leaves on it. A picture with no
    /// transparency of its own gets it from its darkness: black is see-through, and the cut-off
    /// ramps in over the darkest shades.
    /// </summary>
    static (byte[] Rgba, int W, int H) KeyBlack((byte[] Rgba, int W, int H) t)
    {
        var px = t.Rgba;
        bool opaque = true;
        for (int i = 3; i < px.Length; i += 4) if (px[i] < 250) { opaque = false; break; }
        if (!opaque) return t;
        px = (byte[])px.Clone();
        for (int i = 0; i < px.Length; i += 4)
        {
            int m = Math.Max(px[i], Math.Max(px[i + 1], px[i + 2]));
            px[i + 3] = (byte)Math.Clamp((m - 12) * 6, 0, 255);
        }
        return (px, t.W, t.H);
    }

    /// <summary>
    /// The colour of a cut-out's leaves pushed out into its see-through pixels: those are BLACK, and
    /// filtering blends them into every edge, so the blades had dark fringes.
    /// </summary>
    static (byte[] Rgba, int W, int H) Bleed((byte[] Rgba, int W, int H) t)
    {
        var px = (byte[])t.Rgba.Clone();
        int w = t.W, h = t.H;
        var solid = new bool[w * h];
        for (int i = 0; i < w * h; i++) solid[i] = px[i * 4 + 3] >= 110;
        for (int pass = 0; pass < 8; pass++)
        {
            var next = (bool[])solid.Clone();
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (solid[i]) continue;
                    int r = 0, g = 0, b = 0, n = 0;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx < 0 || yy < 0 || xx >= w || yy >= h || !solid[yy * w + xx]) continue;
                            int o = (yy * w + xx) * 4; r += px[o]; g += px[o + 1]; b += px[o + 2]; n++;
                        }
                    if (n == 0) continue;
                    px[i * 4] = (byte)(r / n); px[i * 4 + 1] = (byte)(g / n); px[i * 4 + 2] = (byte)(b / n);
                    next[i] = true;
                }
            solid = next;
        }
        return (px, w, h);
    }

    /// <summary>The blade texture for a grass kind (its catalogue picture), else a drawn tuft of blades.</summary>
    (byte[] Rgba, int W, int H) GrassTex(string kind)
    {
        if (_grassTex.TryGetValue(kind, out var have)) return have;
        if (File.Exists(GrassPng(kind)) && TexRgba(GrassPng(kind)) is { } got) return _grassTex[kind] = Bleed(KeyBlack(got));
        if (_tuft is { } tf) return tf;
        const int W = 64, H = 64;
        var px = new byte[W * H * 4];
        var rnd = new Random(7);
        for (int b = 0; b < 14; b++)
        {
            double x0 = 6 + rnd.NextDouble() * (W - 12), lean = (rnd.NextDouble() - 0.5) * 18, top = 8 + rnd.NextDouble() * 26;
            for (int y = (int)top; y < H; y++)
            {
                double t = (H - y) / (double)(H - top), x = x0 + lean * t * t, half = 2.2 * (1 - t) + 0.4;
                for (int xi = (int)(x - half); xi <= (int)(x + half); xi++)
                {
                    if (xi < 0 || xi >= W) continue;
                    int o = (y * W + xi) * 4; byte g = (byte)(150 + 90 * t);
                    px[o] = (byte)(g * 0.75); px[o + 1] = g; px[o + 2] = (byte)(g * 0.55); px[o + 3] = 255;
                }
            }
        }
        _tuft = (px, W, H);
        return _tuft.Value;
    }

    GroundTex? TexByName(string? name) =>
        name is null ? null : GroundCat().FirstOrDefault(g => g.Name == name || g.Short == name || TextureStem(g.Short) == TextureStem(name));

    /// <summary>level_editor.texture_stem: one name for a texture whichever material wears it.</summary>
    static string TextureStem(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s, "_alpha", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, "_(all|ml|solid|noalpha|alphaopaque|transonopaque)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(s, "_(all|ml)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    static readonly int[] GrassTint = [75, 93, 33];

    /// <summary>The terrain's base texture: what was chosen, else the template's (Plant_Grass_White -- a white texture the tint turns green).</summary>
    GroundTex? GroundOf() => TexByName((_terrain?["ground"] as JsonObject)?["name"]?.ToString() ?? "Plant_Grass_White");

    /// <summary>level_editor.terrain_tint: what the user set, else the ground's own, else green for a white ground.</summary>
    int[] TerrainTint()
    {
        if (_terrain?["tint"] is JsonArray { Count: 3 } t) return [(int)Num0(t[0]), (int)Num0(t[1]), (int)Num0(t[2])];
        if (_terrain?["ground"] is JsonObject g && g["tint"] is JsonArray { Count: 3 } gt) return [(int)Num0(gt[0]), (int)Num0(gt[1]), (int)Num0(gt[2])];
        var nm = ((_terrain?["ground"] as JsonObject)?["name"]?.ToString() ?? "").ToLowerInvariant();
        return nm.Length == 0 || nm.Contains("_white") ? GrassTint : [255, 255, 255];
    }

    static JsonObject SourceOf(GroundTex g) => new()
    {
        ["name"] = g.Name, ["level"] = g.Level, ["index"] = g.Index, ["txid"] = g.Txid,
        ["tint"] = new JsonArray(g.Tint[0], g.Tint[1], g.Tint[2]), ["custom"] = false, ["kinds"] = g.Entry["kinds"]?.DeepClone(),
    };

    // ── the toolbar ─────────────────────────────────────────────────────────────────────────

    /// <summary>The bar over the viewport: undo/redo, the tools, and the held tool's settings.</summary>
    Control BuildLevelBar()
    {
        Button Tool(string key, string glyph, string tip, Action click)
        {
            var b = new Button { Content = glyph };
            b.Classes.Add("tool");
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => click();
            if (key.Length > 0) _toolBtns[key] = b;
            return b;
        }
        Border Sep() => new() { Width = 1, Height = 20, Background = Brush.Parse("#392F22"), Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };

        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                Tool("", "↶", "Undo (Ctrl+Z)", Undo), Tool("", "↷", "Redo (Ctrl+Y)", Redo), Sep(),
                (_tSelect = Tool("select", "✥", "Select and move — click picks, drag a box for several, drag an arrow to move (Esc)", () => { SetTool("select"); SetTurnTool(false); })),
                (_tTurn = Tool("", "⟳", "Rotate (R) — drag a ring round, either way: green turns, red / blue tilt props · Shift+R turns 15°", () => { SetTool("select"); SetTurnTool(!_gizmoRing); })),
                Tool("sculpt", "⛰", "Shape the ground — drag raises, Shift lowers, Alt smooths, Ctrl levels", () => SetTool("sculpt")),
                Tool("paint", "🖌", "Paint a second ground texture — drag paints, Shift erases", () => SetTool("paint")),
                Tool("path", "🛤", "Draw a path — click to lay points, drag a point to move it; the texture follows the line", () => SetTool("path")),
                Tool("water", "💧", "Water — click the ground to lay the shoreline points; the middle fills with water at the height you set", () => SetTool("water")),
                Tool("grass", "🌿", "Grow grass — drag plants the game's own grass on the cells under the brush, Shift clears it", () => SetTool("grass")),
                Tool("zone", "🚩", "Trigger zones — lay points round a shape; at three it closes, and the area inside is the zone", () => SetTool("zone")),
                Tool("", "⌖", "Frame the scene (F)", FrameScene), Sep(),
            },
        };
        _tSelect!.Classes.Add("on");
        _toolGroups["select"] = GrpSelect();
        _toolGroups["sculpt"] = GrpSculpt();
        _toolGroups["paint"] = GrpPaint();
        _toolGroups["path"] = GrpPath();
        _toolGroups["water"] = GrpWater();
        _toolGroups["grass"] = GrpGrass();
        _toolGroups["zone"] = GrpZone();
        var opts = new Panel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var (k, g) in _toolGroups) { g.IsVisible = k == "select"; opts.Children.Add(g); }
        var bar = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 10, 10, 0),
            Child = new WrapPanel { Margin = new Thickness(4, 3), Children = { tools, opts } },
            MaxWidth = 4000,
        };
        bar.Classes.Add("float");
        _strokeTimer.Tick += (_, _) => StrokeTick();
        return bar;
    }

    /// <summary>A tool's settings: one row that wraps onto a second when the viewport is narrow.</summary>
    static WrapPanel Grp(params Control[] cs)
    {
        var s = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in cs) { c.VerticalAlignment = VerticalAlignment.Center; c.Margin = new Thickness(3, 2); s.Children.Add(c); }
        return s;
    }

    static Border BarSep() => new() { Width = 1, Height = 20, Background = Brush.Parse("#392F22"), Margin = new Thickness(4, 0) };

    NumericUpDown Nb(double v, double min, double max, double step, double width, Action<double> set, string tip = "")
    {
        var n = new NumericUpDown { Value = (decimal)v, Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)step, Width = width, FormatString = "0", ShowButtonSpinner = false, FontSize = 11.5, Height = 26, MinHeight = 26, Padding = new Thickness(4, 0), VerticalContentAlignment = VerticalAlignment.Center };
        if (tip.Length > 0) ToolTip.SetTip(n, tip);
        n.ValueChanged += (_, e) => { if (!_barSync && e.NewValue is { } d) set((double)d); };
        return n;
    }

    (Slider, TextBlock) Sl(double min, double max, double step, double v, Action<double> set, Func<double, string>? fmt = null)
    {
        fmt ??= x => $"{x:0}";
        var o = BarText(fmt(v)); o.MinWidth = 32;
        var s = new Slider { Minimum = min, Maximum = max, Value = v, SmallChange = step, TickFrequency = step, IsSnapToTickEnabled = true, Width = 110, Margin = new Thickness(0, -8) };
        s.ValueChanged += (_, e) => { o.Text = fmt(e.NewValue); if (!_barSync) set(e.NewValue); };
        return (s, o);
    }

    static Button Mini(string text, string tip, Action click)
    {
        var b = Sbtn(text); ToolTip.SetTip(b, tip); b.Click += (_, _) => click(); return b;
    }

    /// <summary>A texture swatch that opens a picker of every ground texture in the game, as pictures.</summary>
    Button Swatch(Image img, TextBlock name, string tip, Action<GroundTex> pick)
    {
        var b = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { img, name } }, Padding = new Thickness(4, 2), Height = 28 };
        b.Classes.Add("sbtn");
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) =>
        {
            var grid = new WrapPanel { Width = 520 };
            var fly = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
            foreach (var g in GroundCat())
            {
                var cell = new Button
                {
                    Width = 62, Height = 76, Padding = new Thickness(2), Margin = new Thickness(2),
                    Content = new StackPanel
                    {
                        Children =
                        {
                            new Image { Source = TexThumb(g.Png), Width = 54, Height = 54 },
                            new TextBlock { Text = Pretty(g.Name), FontSize = 9, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 56 },
                        },
                    },
                };
                ToolTip.SetTip(cell, $"{Pretty(g.Name)}\n{g.Level}");
                var gg = g;
                cell.Click += (_, _) => { fly.Hide(); pick(gg); };
                grid.Children.Add(cell);
            }
            fly.Content = new ScrollViewer { MaxHeight = 420, Content = grid };
            fly.ShowAt(b);
        };
        return b;
    }

    static string Pretty(string n) =>
        System.Text.RegularExpressions.Regex.Replace(n, "_(ALL|Ninja|Alpha)(?=_|$)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Replace('_', ' ').Trim();

    Control GrpSelect()
    {
        var gb = Swatch(_groundImg, _groundName, "The terrain's base texture — the paint goes over it", g =>
        {
            if (_terrain is null) { Toast("This level has no terrain."); return; }
            Remember();
            _terrain["ground"] = SourceOf(g);
            _terrain.Remove("tint");                                    // a new ground starts from its own colour
            EnsureHeights();
            TerrainEdited();
        });
        _gRot = Nb(0, -360, 360, 15, 52, _ => UvSet(), "Ground texture angle (degrees)");
        _gTile = Nb(400, 25, 20000, 25, 58, _ => UvSet(), "Size of one texture repeat, in world units — the village ground repeats about every 400");
        var tint = new Button { Content = _tintSw, Padding = new Thickness(2), Height = 28 };
        tint.Classes.Add("sbtn");
        ToolTip.SetTip(tint, "Ground colour — the game multiplies the texture by this; its grass is a white texture tinted green");
        tint.Click += (_, _) => TintFlyout(tint);
        _bReach = Nb(4000, 0, 60000, 500, 66, v => BoundsSet(), "World units past the terrain edge that still count as inside the level. Past this the engine draws nothing — the player included.");
        _bUp = Nb(8000, 500, 60000, 500, 66, v => BoundsSet(), "How high the level reaches above the ground");
        var show = new CheckBox { Content = "show", FontSize = 11.5, MinHeight = 0 };
        ToolTip.SetTip(show, "Draw the edge of the level in the viewer");
        show.IsCheckedChanged += (_, _) => { _showBounds = show.IsChecked == true; RefreshOverlay(); };
        return Grp(BarText("Ground"), gb, BarText("↻"), _gRot, BarText("tile"), _gTile, tint, BarSep(),
                   BarText("Reach"), _bReach, BarText("up"), _bUp, show, BarSep(), _selInfo);
    }

    void TintFlyout(Button anchor)
    {
        if (_terrain is null) { Toast("This level has no terrain."); return; }
        var cur = TerrainTint();
        var fly = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var r = Nb(cur[0], 0, 255, 1, 52, _ => { }); var g = Nb(cur[1], 0, 255, 1, 52, _ => { }); var b = Nb(cur[2], 0, 255, 1, 52, _ => { });
        void Apply(int[] t, bool remember = true)
        {
            if (remember) Remember();
            _terrain!["tint"] = new JsonArray(t[0], t[1], t[2]);
            _barSync = true; r.Value = t[0]; g.Value = t[1]; b.Value = t[2]; _barSync = false;
            TerrainEdited();
        }
        foreach (var n in new[] { r, g, b }) n.ValueChanged += (_, _) => { if (!_barSync) Apply([(int)(r.Value ?? 0), (int)(g.Value ?? 0), (int)(b.Value ?? 0)]); };
        var presets = new WrapPanel { MaxWidth = 260 };
        var seen = new HashSet<string>();
        var choices = new List<int[]> { GrassTint, new[] { 255, 255, 255 } };
        if (GroundOf() is { } gr)
        {
            choices.Add(gr.Tint);
            foreach (var t in gr.Entry["tints"] as JsonArray ?? []) if (t?["rgb"] is JsonArray { Count: 3 } rgb) choices.Add([(int)Num0(rgb[0]), (int)Num0(rgb[1]), (int)Num0(rgb[2])]);
        }
        foreach (var t in choices)
        {
            if (!seen.Add(string.Join(",", t))) continue;
            var sw = new Button { Width = 26, Height = 22, Margin = new Thickness(2), Background = new SolidColorBrush(Color.FromRgb((byte)t[0], (byte)t[1], (byte)t[2])) };
            ToolTip.SetTip(sw, $"{t[0]}, {t[1]}, {t[2]}");
            var tt = t;
            sw.Click += (_, _) => Apply(tt);
            presets.Children.Add(sw);
        }
        fly.Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                BarText("The colours this texture wears across the game's levels"), presets,
                Grp(BarText("R"), r, BarText("G"), g, BarText("B"), b),
            },
        };
        fly.ShowAt(anchor);
    }

    Control GrpSculpt()
    {
        var (rs, ro) = Sl(100, 2500, 50, _brushR, v => { _brushR = (float)v; RefreshRing(); });
        var (ss, so) = Sl(5, 300, 5, _brushS, v => _brushS = (float)v);
        var below = new CheckBox { Content = "below ground", FontSize = 11.5, MinHeight = 0, IsChecked = _brushBelow };
        ToolTip.SetTip(below, "Let the brush dig BELOW the ground's base level. With this off, the deepest the brush goes is the default ground.");
        below.IsCheckedChanged += (_, _) => _brushBelow = below.IsChecked == true;
        return Grp(BarText("Size"), rs, ro, BarText("Force"), ss, so, BarSep(),
                   Mini("▭ Flatten", "Return every corner to the flat slab", FlattenTerrain), below, _sculptInfo);
    }

    Control GrpPaint()
    {
        var sw = Swatch(_paintImg, _paintName, "Choose the texture to paint with — each texture is its own layer", g =>
        {
            if (_terrain is null) return;
            var layers = Arr(_terrain, "layers");
            int i = layers.OfType<JsonObject>().ToList().FindIndex(l => l["name"]?.ToString() == g.Name);
            if (i < 0)
            {
                Remember();
                var side = PyStudio.Grid(_terrain).Cells + 1;
                layers.Add(new JsonObject { ["name"] = g.Name, ["source"] = SourceOf(g), ["tint"] = null, ["uv"] = null, ["alphas"] = new JsonArray(Enumerable.Repeat(0, side * side).Select(_ => (JsonNode?)0).ToArray()) });
                i = layers.Count - 1;
            }
            _layerSel = i;
            SyncBar();
        });
        var (rs, ro) = Sl(100, 2500, 50, _paintR, v => { _paintR = (float)v; RefreshRing(); });
        _lRot = Nb(0, -360, 360, 15, 52, _ => LayerUvSet(), "Layer texture angle (degrees)");
        _lTile = Nb(400, 25, 20000, 25, 56, _ => LayerUvSet(), "One repeat, in world units");
        var (fs, fo) = Sl(5, 100, 5, _paintFlow, v => _paintFlow = (float)v);
        return Grp(sw, BarText("Size"), rs, ro, BarText("↻"), _lRot, BarText("tile"), _lTile, BarText("Flow"), fs, fo, BarSep(),
                   Mini("✕ Clear", "Remove every painted stroke", () => { if (_terrain?["layers"] is JsonArray { Count: > 0 }) { Remember(); _terrain.Remove("layers"); _layerSel = -1; TerrainEdited(); } }), _paintInfo);
    }

    Control GrpPath()
    {
        var sw = Swatch(_pathImg, _pathName, "The texture this path is made of", g =>
        {
            if (CurPath() is not { } p) { NewPath(); p = CurPath()!; }
            Remember();
            p["source"] = SourceOf(g); p["name"] = g.Name;
            TerrainEdited();
        });
        (_pathW, _pathWOut) = Sl(40, 1500, 10, 300, v => { if (CurPath() is { } p) { p["width"] = v; TerrainEdited(remember: false); } });
        (_pathF, _pathFOut) = Sl(0, 90, 5, 35, v => { if (CurPath() is { } p) { p["feather"] = Math.Round(v / 100, 2); TerrainEdited(remember: false); } }, x => $"{x:0}%");
        return Grp(sw, BarText("Width"), _pathW, _pathWOut, BarText("Edge"), _pathF, _pathFOut, BarSep(),
                   Mini("＋ New", "Start another path", NewPath), Mini("✕ Delete", "Delete the selected path", () => DeleteCur("paths", ref _pathSel)), _pathInfo);
    }

    Control GrpWater()
    {
        _waterMat.SelectionChanged += (_, _) => { if (!_barSync && CurWater() is { } w && _waterMat.SelectedItem is string m) { Remember(); w["material"] = m; TerrainEdited(remember: false); } };
        _wY = Nb(0, -100000, 100000, 5, 70, v => { if (CurWater() is { } w) { Remember(); w["y"] = Math.Round(v); TerrainEdited(remember: false); } }, "World height of the surface — sculpt a hollow first, then set this to the shoreline");
        _wDepth = Nb(300, 50, 20000, 50, 60, v => { if (CurWater() is { } w) { Remember(); w["depth"] = Math.Max(50, v); TerrainEdited(remember: false); } }, "How far below the surface counts as water");
        return Grp(BarText("Look"), _waterMat, BarText("Height"), _wY, BarText("Depth"), _wDepth, BarSep(),
                   Mini("＋ New", "Start another pool", () => NewWater(null)), Mini("✕ Delete", "Remove the selected water", () => DeleteCur("water", ref _waterSel)), _waterInfo);
    }

    Control GrpGrass()
    {
        _grassKind.SelectionChanged += (_, _) =>
        {
            if (_barSync || _terrain is null || _grassKind.SelectedItem is not ComboBoxItem { Tag: string kind }) return;
            var arr = Arr(_terrain, "grass");
            int i = arr.OfType<JsonObject>().ToList().FindIndex(g => g["kind"]?.ToString() == kind);
            if (i < 0) { arr.Add(new JsonObject { ["kind"] = kind, ["cells"] = new JsonArray(), ["seed"] = 1 }); i = arr.Count - 1; }
            _grassSel = i;
            SyncBar();
        };
        var (rs, ro) = Sl(100, 2500, 50, _grassR, v => { _grassR = (float)v; RefreshRing(); });
        return Grp(BarText("Grass"), _grassKind, BarText("Size"), rs, ro, BarSep(),
                   Mini("✕ Clear", "Remove every blade of this grass type", () => { if (CurGrass() is { } g) { Remember(); g["cells"] = new JsonArray(); TerrainEdited(remember: false); } }), _grassInfo);
    }

    Control GrpZone()
    {
        void Size() { if (CurZone() is { } z) { Remember(); z["size"] = new JsonArray((double)(_zW!.Value ?? 600), (double)(_zH!.Value ?? 1000), (double)(_zD!.Value ?? 600)); TerrainEdited(remember: false); } }
        _zW = Nb(600, 50, 100000, 50, 62, _ => Size(), "Width (X)");
        _zH = Nb(1000, 50, 100000, 50, 62, _ => Size(), "Height (Y) — how tall the trigger is; the game's own run 300 to 8900, about 1000 typical");
        _zD = Nb(600, 50, 100000, 50, 62, _ => Size(), "Depth (Z)");
        _zAuto = new CheckBox { Content = "level height", FontSize = 11.5, MinHeight = 0, IsChecked = true };
        ToolTip.SetTip(_zAuto, "A drawn zone spans the whole level's height, so nobody can walk over or under it. Untick to set your own floor and height.");
        _zAuto.IsCheckedChanged += (_, _) => { if (!_barSync && CurZone() is { } z) { Remember(); z["height_auto"] = _zAuto.IsChecked == true; TerrainEdited(remember: false); } };
        _zY = Nb(0, -100000, 100000, 10, 70, v => { if (CurZone() is { } z) { Remember(); z["y"] = v; TerrainEdited(remember: false); } }, "World height the boxes stand on — only with 'level height' off");
        return Grp(BarText("Spot size"), _zW, _zH, _zD, _zAuto, BarText("Floor"), _zY, BarSep(),
                   Mini("＋ New", "Start another zone", NewZone), Mini("✕ Delete", "Remove the selected zone", DeleteZone), _zoneInfo);
    }

    // ── picking a tool ──────────────────────────────────────────────────────────────────────

    static readonly HashSet<string> GroundTools = ["sculpt", "paint", "path", "water", "grass", "zone"];

    void SetTool(string tool)
    {
        if (tool != "select" && tool == _tool) tool = "select";            // clicking the lit tool puts the mouse back
        if (GroundTools.Contains(tool) && _terrain is null)
        {
            Toast(_levelName is null ? "Start or open a level first." : "This level has no terrain — add one from the palette (▦ Terrain) first.");
            return;
        }
        if (_ghost is not null) StopPlacing();
        _tool = tool;
        foreach (var (k, b) in _toolBtns) b.Classes.Set("on", k == tool && !(k == "select" && _gizmoRing));
        foreach (var (k, g) in _toolGroups) g.IsVisible = k == tool;
        if (GroundTools.Contains(tool)) EnsureHeights();
        if (tool == "water" && _waterMat.ItemCount == 0) { _waterMat.ItemsSource = WaterCat(); }
        if (tool == "grass" && _grassKind.ItemCount == 0) { FillGrassKinds(); _ = EnsureGrassPictures(); }
        _brushAt = null;
        SyncBar();
        RefreshOverlay(); RefreshRing();
        Status(right: tool switch
        {
            "sculpt" => "sculpting — drag raises · Shift lowers · Alt smooths · Ctrl levels · Esc stops",
            "paint" => "painting — drag paints · Shift erases",
            "path" => "path — click the ground to lay points · drag a point to move it · Backspace removes",
            "water" => "water — click the ground to lay shoreline points · drag one to move it · Backspace removes",
            "grass" => "grass — drag plants · Shift clears; it grows for real when you build",
            "zone" => "trigger zones — click the ground to lay points; at three they close into a shape",
            _ => "fly camera",
        });
    }

    /// <summary>The bar's values from the document (after a tool, an undo or a selection change).</summary>
    void SyncBar()
    {
        _barSync = true;
        try
        {
            var gt = GroundOf();
            _groundImg.Source = gt is null ? null : TexThumb(gt.Png);
            _groundName.Text = gt is null ? "Ground…" : Pretty(gt.Name);
            var tint = TerrainTint();
            _tintSw.Background = new SolidColorBrush(Color.FromRgb((byte)tint[0], (byte)tint[1], (byte)tint[2]));
            var uv = _terrain?["uv"] as JsonObject;
            if (_gRot is not null) _gRot.Value = (decimal)Num0(uv?["rot"]);
            if (_gTile is not null) _gTile.Value = (decimal)Num0(uv?["tile"], 400);
            if (_bReach is not null) _bReach.Value = (decimal)Num0(_terrain?["bounds_margin"], 4000);
            if (_bUp is not null) _bUp.Value = (decimal)Num0(_terrain?["bounds_height"], 8000);
            UpdateSculptInfo();

            var layers = _terrain?["layers"] as JsonArray;
            if (layers is null || _layerSel >= layers.Count) _layerSel = (layers?.Count ?? 0) - 1;
            var L = _layerSel >= 0 ? layers![_layerSel] as JsonObject : null;
            var lt = TexByName(L?["name"]?.ToString());
            _paintImg.Source = lt is null ? null : TexThumb(lt.Png);
            _paintName.Text = L is null ? "Texture…" : Pretty(L["name"]?.ToString() ?? "");
            if (_lRot is not null) _lRot.Value = (decimal)Num0((L?["uv"] as JsonObject)?["rot"]);
            if (_lTile is not null) _lTile.Value = (decimal)Num0((L?["uv"] as JsonObject)?["tile"], 400);
            _paintInfo.Text = layers is { Count: > 0 } ? $"{layers.Count} layer{(layers.Count == 1 ? "" : "s")}" : "pick a texture, then drag on the ground";

            var paths = _terrain?["paths"] as JsonArray;
            if (paths is null || _pathSel >= paths.Count) _pathSel = (paths?.Count ?? 0) - 1;
            var P = CurPath();
            var pt = TexByName((P?["source"] as JsonObject)?["name"]?.ToString() ?? P?["name"]?.ToString());
            _pathImg.Source = pt is null ? null : TexThumb(pt.Png);
            _pathName.Text = pt is null ? "Texture…" : Pretty(pt.Name);
            if (P is not null && _pathW is not null && _pathF is not null)
            {
                _pathW.Value = Num0(P["width"], 300); _pathWOut!.Text = $"{_pathW.Value:0}";
                _pathF.Value = Math.Round(Num0(P["feather"], 0.35) * 100); _pathFOut!.Text = $"{_pathF.Value:0}%";
            }
            _pathInfo.Text = paths is { Count: > 0 } ? $"{_pathSel + 1} of {paths.Count}" + (P is not null ? $" · {Pts(P).Count} pts" : "") : "no paths yet — click the ground";

            var waters = _terrain?["water"] as JsonArray;
            if (waters is null || _waterSel >= waters.Count) _waterSel = (waters?.Count ?? 0) - 1;
            var W = CurWater();
            if (W is not null)
            {
                _waterMat.SelectedItem = (_waterMat.ItemsSource as List<string>)?.FirstOrDefault(m => m == W["material"]?.ToString());
                if (_wY is not null) _wY.Value = (decimal)Num0(W["y"]);
                if (_wDepth is not null) _wDepth.Value = (decimal)Num0(W["depth"], 300);
            }
            _waterInfo.Text = waters is { Count: > 0 } ? $"{_waterSel + 1} of {waters.Count}" + (W is not null ? $" · {Pts(W).Count} pts" : "") : "no water yet — click the ground";

            var grass = _terrain?["grass"] as JsonArray;
            if (grass is null || _grassSel >= grass.Count) _grassSel = (grass?.Count ?? 0) - 1;
            var G = CurGrass();
            if (_grassKind.ItemsSource is List<ComboBoxItem> kinds)
                _grassKind.SelectedItem = kinds.FirstOrDefault(k => (string?)k.Tag == G?["kind"]?.ToString()) ?? (G is null ? kinds.FirstOrDefault() : null);
            int cells = grass?.OfType<JsonObject>().Sum(g => (g["cells"] as JsonArray)?.Count ?? 0) ?? 0;
            _grassInfo.Text = cells > 0 ? $"{cells} cells of grass" : "drag on the ground to plant";

            if (_zones is null || _zoneSel >= _zones.Count) _zoneSel = (_zones?.Count ?? 0) - 1;
            var Z = CurZone();
            if (Z is not null)
            {
                var sz = Z["size"] as JsonArray;
                _zW!.Value = (decimal)Num0(sz?[0], 600); _zH!.Value = (decimal)Num0(sz?[1], 1000); _zD!.Value = (decimal)Num0(sz?[2], 600);
                _zAuto!.IsChecked = Z["height_auto"]?.GetValue<bool>() != false;
                _zY!.Value = (decimal)Num0(Z["y"]);
            }
            _zoneInfo.Text = _zones is { Count: > 0 } ? $"{_zoneSel + 1} of {_zones.Count}" + (Z is not null ? $" · {Pts(Z).Count} pts" : "") : "no zones yet — click the ground";
        }
        finally { _barSync = false; }
    }

    // ── document helpers ───────────────────────────────────────────────────────────────────

    static JsonArray Arr(JsonObject o, string key)
    {
        if (o[key] is JsonArray a) return a;
        var n = new JsonArray(); o[key] = n; return n;
    }

    JsonObject? CurPath() => _terrain?["paths"] is JsonArray a && _pathSel >= 0 && _pathSel < a.Count ? a[_pathSel] as JsonObject : null;
    JsonObject? CurWater() => _terrain?["water"] is JsonArray a && _waterSel >= 0 && _waterSel < a.Count ? a[_waterSel] as JsonObject : null;
    JsonObject? CurGrass() => _terrain?["grass"] is JsonArray a && _grassSel >= 0 && _grassSel < a.Count ? a[_grassSel] as JsonObject : null;
    JsonObject? CurZone() => _zones is { } a && _zoneSel >= 0 && _zoneSel < a.Count ? a[_zoneSel] as JsonObject : null;

    static List<Vector2> Pts(JsonObject o) =>
        [.. (o["points"] as JsonArray ?? []).OfType<JsonArray>().Where(q => q.Count >= 2).Select(q => new Vector2((float)Num0(q[0]), (float)Num0(q[1])))];

    static void SetPts(JsonObject o, List<Vector2> pts) =>
        o["points"] = new JsonArray([.. pts.Select(p => (JsonNode?)new JsonArray(Math.Round(p.X, 1), Math.Round(p.Y, 1)))]);

    static string NewId(string kind) => kind + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    void NewPath()
    {
        if (_terrain is null) return;
        Remember();
        var a = Arr(_terrain, "paths");
        var cur = CurPath();
        // a first path wears the game's own dirt track, not a blank ribbon
        var dirt = cur is null ? GroundCat().FirstOrDefault(g => g.Name.StartsWith("Dirt_Generic", StringComparison.OrdinalIgnoreCase)) ?? GroundCat().FirstOrDefault(g => g.Name.Contains("Dirt")) : null;
        a.Add(new JsonObject
        {
            ["id"] = NewId("path"), ["name"] = cur?["name"]?.DeepClone() ?? (dirt?.Name ?? "Path " + (a.Count + 1)), ["source"] = cur?["source"]?.DeepClone() ?? (dirt is null ? null : SourceOf(dirt)), ["tint"] = null,
            ["width"] = cur?["width"]?.DeepClone() ?? 300, ["feather"] = cur?["feather"]?.DeepClone() ?? 0.35, ["tile"] = null, ["points"] = new JsonArray(),
        });
        _pathSel = a.Count - 1; _ptSel = -1; _growFront = false;
        TerrainEdited(remember: false);
    }

    void NewWater(float? y)
    {
        if (_terrain is null) return;
        Remember();
        var a = Arr(_terrain, "water");
        var mat = _waterMat.SelectedItem as string ?? WaterCat().FirstOrDefault() ?? "";
        a.Add(new JsonObject
        {
            ["id"] = NewId("water"), ["name"] = "Water " + (a.Count + 1), ["points"] = new JsonArray(),
            ["y"] = Math.Round(y ?? (double)(_wY?.Value ?? 0)), ["depth"] = (double)(_wDepth?.Value ?? 300), ["material"] = mat,
        });
        _waterSel = a.Count - 1; _ptSel = -1;
        TerrainEdited(remember: false);
    }

    void NewZone()
    {
        Remember();
        _zones ??= [];
        _zones.Add(new JsonObject
        {
            ["id"] = NewId("zone"), ["name"] = "Zone " + (_zones.Count + 1), ["points"] = new JsonArray(), ["y"] = 0,
            ["size"] = new JsonArray(600, 1000, 600), ["targets"] = new JsonArray(), ["height_auto"] = true, ["video"] = null,
        });
        _zoneSel = _zones.Count - 1; _ptSel = -1;
        TerrainEdited(remember: false);
    }

    void DeleteCur(string key, ref int sel)
    {
        if (_terrain?[key] is not JsonArray a || sel < 0 || sel >= a.Count) return;
        Remember();
        a.RemoveAt(sel);
        sel = a.Count - 1; _ptSel = -1;
        TerrainEdited(remember: false);
    }

    void DeleteZone()
    {
        if (_zones is null || _zoneSel < 0 || _zoneSel >= _zones.Count) return;
        Remember();
        _zones.RemoveAt(_zoneSel);
        _zoneSel = _zones.Count - 1; _ptSel = -1;
        TerrainEdited(remember: false);
    }

    void UvSet()
    {
        if (_terrain is null || _barSync) return;
        Remember();
        _terrain["uv"] = new JsonObject { ["rot"] = ((double)(_gRot?.Value ?? 0) % 360 + 360) % 360, ["tile"] = Math.Clamp((double)(_gTile?.Value ?? 400), 25, 20000) };
        TerrainEdited(remember: false);
    }

    void LayerUvSet()
    {
        if (_terrain?["layers"] is not JsonArray a || _layerSel < 0 || _layerSel >= a.Count || a[_layerSel] is not JsonObject L) return;
        Remember();
        L["uv"] = new JsonObject { ["rot"] = ((double)(_lRot?.Value ?? 0) % 360 + 360) % 360, ["tile"] = Math.Clamp((double)(_lTile?.Value ?? 400), 25, 20000) };
        TerrainEdited(remember: false);
    }

    void BoundsSet()
    {
        if (_terrain is null || _barSync) return;
        Remember();
        _terrain["bounds_margin"] = Math.Clamp((double)(_bReach?.Value ?? 4000), 0, 60000);
        _terrain["bounds_height"] = Math.Clamp((double)(_bUp?.Value ?? 8000), 500, 60000);
        _levelDirty = true; ShowLevelState();
        RefreshOverlay();
    }

    /// <summary>After any ground edit: redraw the terrain and its overlays, mark the level changed, refresh the bar.</summary>
    void TerrainEdited(bool remember = false)
    {
        if (remember) Remember();
        RebuildTerrain();
        Redraw();
        _levelDirty = true; ShowLevelState();
        SyncBar();
    }

    // ── the mouse while a ground tool is held ──────────────────────────────────────────────

    bool BrushTool => _tool is "sculpt" or "paint" or "grass";
    bool PointTool => _tool is "path" or "water" or "zone";

    void ToolPress(Point p, KeyModifiers mods)
    {
        if (_terrain is null) { _lView.BeginOrbit(p); return; }
        if (BrushTool)
        {
            if (_lView.Ground(p) is not { } g) { _lView.BeginOrbit(p); return; }
            _strokeBefore = Snapshot();
            _stroking = true;
            _strokePt = p; _strokeMods = mods;
            _levelTarget = TerrainHeight(g.X, g.Z) is { } y ? y - PyStudio.Grid(_terrain).Y : null;
            StrokeAt(g);
            _strokeTimer.Start();
            return;
        }
        if (PointTool)
        {
            var obj = _tool switch { "path" => CurPath(), "water" => CurWater(), _ => CurZone() };
            // a point under the cursor -- of ANY path / pool / zone -- picks it (and its owner) up
            {
                var all = (_tool switch { "path" => _terrain?["paths"] as JsonArray, "water" => _terrain?["water"] as JsonArray, _ => _zones }) ?? [];
                int bestO = -1, best = -1; double bd = 12;
                for (int oi = 0; oi < all.Count; oi++)
                {
                    if (all[oi] is not JsonObject o) continue;
                    var pts = Pts(o);
                    for (int i = 0; i < pts.Count; i++)
                        if (_lView.ToScreen(PointWorld(pts[i])) is { } s && Math.Abs(s.X - p.X) + Math.Abs(s.Y - p.Y) is var dd && (dd < bd || (dd == bd && oi == SelOf(_tool))))
                        { bd = dd; best = i; bestO = oi; }
                }
                if (best >= 0)
                {
                    if (_tool == "path") _pathSel = bestO; else if (_tool == "water") _waterSel = bestO; else _zoneSel = bestO;
                    obj = all[bestO] as JsonObject;
                    int cnt = Pts(obj!).Count;
                    // a path's END decides where the next point goes (the author 2026-12-01: "when i click on a path
                    // end i want the next tile too come from that path end")
                    if (best == 0 && cnt > 1) _growFront = true;
                    else if (best == cnt - 1) _growFront = false;
                    _strokeBefore = Snapshot();
                    _ptSel = best; _ptDragging = true; _ptMoved = false;
                    RefreshOverlay(); SyncBar();
                    return;
                }
            }
            if (_lView.Ground(p) is not { } g) { _lView.BeginOrbit(p); return; }
            _strokeBefore = Snapshot();
            if (obj is null)
            {
                if (_tool == "path") NewPath(); else if (_tool == "water") NewWater(g.Y); else NewZone();
                _undo.Pop();                                               // one undo step for the click, not two
                obj = _tool switch { "path" => CurPath(), "water" => CurWater(), _ => CurZone() };
            }
            var list = Pts(obj!);
            if (_tool == "path" && _growFront && list.Count > 0) { list.Insert(0, new Vector2(g.X, g.Z)); _ptSel = 0; }
            else { list.Add(new Vector2(g.X, g.Z)); _ptSel = list.Count - 1; }
            SetPts(obj!, list);
            _ptDragging = true; _ptMoved = true;
            TerrainEdited();
        }
    }

    void ToolDrag(Point p)
    {
        if (_stroking) { _strokePt = p; if (_lView.Ground(p) is { } g) { _brushAt = g; RefreshRing(); } return; }
        if (!_ptDragging || _lView.Ground(p) is not { } gp) return;
        var obj = _tool switch { "path" => CurPath(), "water" => CurWater(), _ => CurZone() };
        if (obj is null) return;
        var list = Pts(obj);
        if (_ptSel < 0 || _ptSel >= list.Count) return;
        list[_ptSel] = new Vector2(gp.X, gp.Z);
        SetPts(obj, list);
        _ptMoved = true;
        RebuildTerrain(); Redraw();
    }

    void ToolRelease()
    {
        if (_stroking)
        {
            _stroking = false;
            _strokeTimer.Stop();
            if (_strokeBefore is not null) { _undo.Push(_strokeBefore); _redo.Clear(); }
            _strokeBefore = null;
            _levelDirty = true;
            ShowLevelState(); SyncBar();
            return;
        }
        if (_ptDragging)
        {
            _ptDragging = false;
            if (_ptMoved && _strokeBefore is not null) { _undo.Push(_strokeBefore); _redo.Clear(); _levelDirty = true; ShowLevelState(); }
            _strokeBefore = null;
            SyncBar();
        }
    }

    void ToolHover(Point p)
    {
        if (!BrushTool) return;
        _brushAt = _lView.Ground(p);
        RefreshRing();
    }

    void StrokeTick()
    {
        if (!_stroking || _lView.Ground(_strokePt) is not { } g) return;
        StrokeAt(g);
    }

    void StrokeAt(Vector3 g)
    {
        _brushAt = g;
        bool any = _tool switch
        {
            "paint" => PaintDab(g, _strokeMods.HasFlag(KeyModifiers.Shift) ? -1 : 1),
            "grass" => GrassDab(g, _strokeMods.HasFlag(KeyModifiers.Shift) ? -1 : 1),
            _ => DabCore(g, _strokeMods),
        };
        if (any) { RebuildTerrain(); Redraw(); }
        RefreshRing();
    }

    /// <summary>Backspace / Enter: the picked point (else the last) of the current path, water or zone goes.</summary>
    bool RemovePoint()
    {
        if (!PointTool) return false;
        var obj = _tool switch { "path" => CurPath(), "water" => CurWater(), _ => CurZone() };
        if (obj is null) return false;
        var list = Pts(obj);
        if (list.Count == 0) return false;
        Remember();
        int k = _ptSel >= 0 && _ptSel < list.Count ? _ptSel : list.Count - 1;
        list.RemoveAt(k);
        SetPts(obj, list);
        _ptSel = Math.Min(k, list.Count - 1);
        TerrainEdited();
        return true;
    }

    int SelOf(string tool) => tool switch { "path" => _pathSel, "water" => _waterSel, _ => _zoneSel };

    Vector3 PointWorld(Vector2 q) => new(q.X, (TerrainHeight(q.X, q.Y) ?? _lView.GroundY) + 4, q.Y);

    // ── the brushes ─────────────────────────────────────────────────────────────────────────

    void UpdateSculptInfo()
    {
        if (_terrain is null) { _sculptInfo.Text = ""; return; }
        var g = PyStudio.Grid(_terrain);
        _sculptInfo.Text = $"↕ {g.H.Min():0} – {g.H.Max():0} cm · {g.Cells}×{g.Cells} grid";
    }

    /// <summary>A never-sculpted terrain gets its height grid when a ground tool is first picked up -- flat at its ground, so nothing moves.</summary>
    void EnsureHeights()
    {
        if (_terrain is null) return;
        int cells = (int)Num0(_terrain["cells"], 32); if (cells < 1) cells = 32;
        int side = cells + 1;
        if (_terrain["heights"] is JsonArray { } hs && hs.Count == side * side) return;
        double h = Num0(_terrain["h"]);
        _terrain["cells"] = cells;
        _terrain["heights"] = new JsonArray(Enumerable.Repeat(0, side * side).Select(_ => (JsonNode?)h).ToArray());
        _grid = null;
    }

    float GroundFloor() => (float)Num0(_terrain?["h"]);

    /// <summary>
    /// A new footprint (resize_terrain_doc): the grid gets the resolution of its new size
    /// (terrain_cells_for), and the shape, the paint and the grass are re-gridded so they STAY where
    /// they are in the world -- a bigger terrain gains flat ground round the edge (at its own floor,
    /// not a step down to 0 as the Python fill made), a smaller one is cropped. The centre stays put.
    /// (the author 2026-12-01: "let me adjust the terrain size again".)
    /// </summary>
    int _anchorX, _anchorZ;          // which side stays put when expanding: -1 low, 0 middle, +1 high
    double _expandM = 10;

    /// <summary>
    /// Expand / shrink controls for the terrain panel: an anchor (the side that stays put, as a
    /// canvas resize has it), an amount in metres, and Grow / Shrink.
    /// </summary>
    Control ExpandPanel()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("28,28,28"), RowDefinitions = new RowDefinitions("26,26,26"), HorizontalAlignment = HorizontalAlignment.Left };
        var cells = new List<(int X, int Z, Button B)>();
        void Mark() { foreach (var (x, z, b) in cells) b.Classes.Set("on", x == _anchorX && z == _anchorZ); }
        string[] glyph = ["↖", "↑", "↗", "←", "●", "→", "↙", "↓", "↘"];
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
            {
                int ax = c - 1, az = 1 - r;                 // top row = +Z, left column = -X
                var b = new Button { Content = glyph[r * 3 + c], Width = 26, Height = 24, Padding = new Thickness(0), FontSize = 11, HorizontalContentAlignment = HorizontalAlignment.Center };
                b.Classes.Add("chip");
                ToolTip.SetTip(b, ax == 0 && az == 0 ? "Grow evenly on every side" : $"Keep the {(az > 0 ? "+Z " : az < 0 ? "−Z " : "")}{(ax > 0 ? "+X " : ax < 0 ? "−X " : "")}side where it is — the new ground goes on the opposite side");
                b.Click += (_, _) => { _anchorX = ax; _anchorZ = az; Mark(); };
                Grid.SetRow(b, r); Grid.SetColumn(b, c);
                grid.Children.Add(b); cells.Add((ax, az, b));
            }
        Mark();
        var amt = NumBox(5m); amt.Value = (decimal)_expandM; amt.Minimum = 1; amt.Maximum = 1000; amt.MinWidth = 0; amt.Width = 90;
        amt.ValueChanged += (_, e) => { if (e.NewValue is { } v) _expandM = (double)v; };
        var grow = Sbtn("＋ Grow"); grow.Click += (_, _) => ExpandTerrain(+1);
        var shrink = Sbtn("− Shrink"); shrink.Click += (_, _) => ExpandTerrain(-1);
        ToolTip.SetTip(grow, "Add flat ground at the edges, in whole grid cells: what is already there is not moved or resampled");
        ToolTip.SetTip(shrink, "Cut whole grid cells off the edges");
        return new StackPanel
        {
            Margin = new Thickness(0, 10, 0, 0),
            Children =
            {
                Lab("Expand"),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children =
                {
                    grid,
                    new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children =
                    {
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { amt, new TextBlock { Text = "m", VerticalAlignment = VerticalAlignment.Center, FontSize = 11.5 } } },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { grow, shrink } },
                    } },
                } },
                WithTop(Hint("The arrow picks the side that stays put. The grid can only grow on both axes at once, so the terrain gets wider AND longer."), 6),
            },
        };
    }

    /// <summary>
    /// Grow (dir +1) or shrink (-1) the terrain by whole cells at its CURRENT cell size, so every
    /// corner already there keeps its height, paint and grass exactly -- nothing is resampled
    /// (the author 2026-12-01: "let me expand the terrain with out streching current terrain"). The grid
    /// is one cell count for both axes, so cells are added to X and Z together; the anchor decides
    /// which sides they go on, and the centre moves to keep the anchored side where it was.
    /// </summary>
    static int? _solidCells;

    /// <summary>The biggest grid the template level can build solid everywhere (TerrainPass.SolidCells), read once.</summary>
    async Task<int> SolidCellsLimit()
    {
        if (_solidCells is { } c) return c;
        try
        {
            var playDir = LevelBuild.PlayDir(Api.AppDir, _api.GamePath());
            var baseZip = LevelBuild.FindBase(playDir ?? "") ?? LevelBuild.FindBase(_api.GamePath());
            if (baseZip is not null && await Task.Run(() => LevelBuild.SolidCells(baseZip)) is { } n) return (_solidCells = n).Value;
        }
        catch (Exception e) { App.Log("solid cells", e); }
        return TerrainPass.MaxCells;
    }

    async void ExpandTerrain(int dir)
    {
        if (_terrain is null) return;
        int limit = dir > 0 ? await SolidCellsLimit() : TerrainPass.MaxCells;
        EnsureHeights();
        var (n, x0, z0, w, d, y0, H) = PyStudio.Grid(_terrain);
        double sx = w / n, sz = d / n;
        int k = Math.Max(1, (int)Math.Round(_expandM * 100 / Math.Min(sx, sz))) * dir;
        int m = n + k;
        if (m < 4) { Toast("The terrain can't get any smaller."); return; }
        if (m > limit)
        {
            // grow as far as the level can still carry solid ground, else say why not
            int room = limit - n;
            if (room <= 0) { Toast($"This terrain is already the biggest this level can make walkable everywhere ({limit}×{limit} cells, {sx * limit / 100:0} × {sz * limit / 100:0} m at this cell size)."); return; }
            k = room; m = limit;
            Toast($"Grown as far as the level allows: {limit}×{limit} cells is the most it can make walkable everywhere.");
        }
        // how many of the new (or cut) cells go on the LOW side of each axis
        int Low(int anchor) => anchor < 0 ? 0 : anchor > 0 ? k : (int)Math.Floor(k / 2.0);
        int ox = Low(_anchorX), oz = Low(_anchorZ);
        Remember();
        int side = n + 1, ms = m + 1;
        double floor = Num0(_terrain["h"]);
        double[] Move(double[] f, double fill)
        {
            var o = new double[ms * ms];
            for (int iz = 0; iz < ms; iz++)
                for (int ix = 0; ix < ms; ix++)
                {
                    int jx = ix - ox, jz = iz - oz;
                    o[iz * ms + ix] = jx >= 0 && jx <= n && jz >= 0 && jz <= n ? f[jz * side + jx] : fill;
                }
            return o;
        }
        _terrain["heights"] = new JsonArray([.. Move([.. H.Select(v => (double)v)], floor).Select(v => (JsonNode?)Math.Round(v, 2))]);
        if (_terrain["layers"] is JsonArray layers)
        {
            var keep = new JsonArray();
            foreach (var L in layers.OfType<JsonObject>().ToList())
            {
                if (L["alphas"] is not JsonArray al || al.Count != side * side) continue;
                var na = Move([.. al.Select(x => Num0(x))], 0).Select(v => (int)v).ToArray();
                if (na.All(a => a == 0)) continue;
                var c = (JsonObject)L.DeepClone(); c["alphas"] = new JsonArray([.. na.Select(a => (JsonNode?)a)]);
                keep.Add(c);
            }
            _terrain["layers"] = keep;
        }
        if (_terrain["grass"] is JsonArray grass)
            foreach (var G in grass.OfType<JsonObject>())
            {
                var now = new List<int>();
                foreach (var c in (G["cells"] as JsonArray ?? []).Select(x => (int)Num0(x)))
                {
                    int ix = c % n + ox, iz = c / n + oz;
                    if (ix >= 0 && ix < m && iz >= 0 && iz < m) now.Add(iz * m + ix);
                }
                G["cells"] = new JsonArray([.. now.OrderBy(x => x).Select(x => (JsonNode?)x)]);
            }
        double nw = sx * m, nd = sz * m;
        double nx0 = x0 - ox * sx, nz0 = z0 - oz * sz;
        var pos = _terrain["pos"] as JsonArray;
        _terrain["pos"] = new JsonArray(Math.Round(nx0 + nw / 2, 2), pos?[1]?.DeepClone() ?? y0, Math.Round(nz0 + nd / 2, 2));
        _terrain["cells"] = m;
        _terrain["w"] = Math.Round(nw, 2); _terrain["d"] = Math.Round(nd, 2);
        _grid = null;
        TerrainEdited();
        ShowProps(); RefreshTree();
        Toast($"Terrain {nw / 100:0.#} × {nd / 100:0.#} m · {m}×{m} cells{(dir > 0 ? $" (+{k} on each axis)" : "")}");
    }

    void ResizeTerrain(double w, double d, double? h)
    {
        if (_terrain is null) return;
        w = Math.Clamp(Math.Round(w, 1), 100, 200000); d = Math.Clamp(Math.Round(d, 1), 100, 200000);
        double ow = Num0(_terrain["w"], 5000), od = Num0(_terrain["d"], 5000);
        bool footprint = Math.Abs(w - ow) > 0.05 || Math.Abs(d - od) > 0.05;
        bool thick = h is { } hh && Math.Abs(hh - Num0(_terrain["h"])) > 0.05;
        if (!footprint && !thick) return;
        Remember();
        if (h is { } nh) _terrain["h"] = Math.Round(Math.Max(0, nh), 1);
        if (footprint)
        {
            int oc = (int)Num0(_terrain["cells"], 32); if (oc < 1) oc = 32;
            int nc = TerrainPass.CellsFor(w, d);
            int oside = oc + 1;
            double[] Field(double[] f, double fill)
            {
                int m = nc, ms = m + 1;
                var o = new double[ms * ms];
                for (int iz = 0; iz < ms; iz++)
                    for (int ix = 0; ix < ms; ix++)
                    {
                        double x = -w / 2 + w * ix / m, z = -d / 2 + d * iz / m;
                        double u = (x + ow / 2) / ow * oc, v = (z + od / 2) / od * oc;
                        if (u < -1e-6 || u > oc + 1e-6 || v < -1e-6 || v > oc + 1e-6) { o[iz * ms + ix] = fill; continue; }
                        u = Math.Clamp(u, 0, oc); v = Math.Clamp(v, 0, oc);
                        int ix0 = Math.Min((int)u, oc - 1), iz0 = Math.Min((int)v, oc - 1);
                        double tx = u - ix0, tz = v - iz0;
                        double a = f[iz0 * oside + ix0], b = f[iz0 * oside + ix0 + 1], c = f[(iz0 + 1) * oside + ix0], e = f[(iz0 + 1) * oside + ix0 + 1];
                        o[iz * ms + ix] = (a + (b - a) * tx) + ((c + (e - c) * tx) - (a + (b - a) * tx)) * tz;
                    }
                return o;
            }
            if (_terrain["heights"] is JsonArray hs && hs.Count == oside * oside)
                _terrain["heights"] = new JsonArray([.. Field([.. hs.Select(x => Num0(x))], Num0(_terrain["h"])).Select(v => (JsonNode?)Math.Round(v, 2))]);
            if (_terrain["layers"] is JsonArray layers)
            {
                var keep = new JsonArray();
                foreach (var L in layers.OfType<JsonObject>().ToList())
                {
                    if (L["alphas"] is not JsonArray al || al.Count != oside * oside) continue;
                    var na = Field([.. al.Select(x => Num0(x))], 0).Select(v => Math.Clamp((int)Math.Round(v), 0, 255)).ToArray();
                    if (na.All(a => a == 0)) continue;
                    var c = (JsonObject)L.DeepClone(); c["alphas"] = new JsonArray([.. na.Select(a => (JsonNode?)a)]);
                    keep.Add(c);
                }
                _terrain["layers"] = keep;
            }
            // grass is per CELL: each new cell takes the grass of the old cell under its middle
            if (_terrain["grass"] is JsonArray grass)
                foreach (var G in grass.OfType<JsonObject>())
                {
                    var old = (G["cells"] as JsonArray ?? []).Select(c => (int)Num0(c)).ToHashSet();
                    var now = new List<int>();
                    for (int iz = 0; iz < nc; iz++)
                        for (int ix = 0; ix < nc; ix++)
                        {
                            double x = -w / 2 + w * (ix + 0.5) / nc, z = -d / 2 + d * (iz + 0.5) / nc;
                            int ox = (int)Math.Floor((x + ow / 2) / ow * oc), oz = (int)Math.Floor((z + od / 2) / od * oc);
                            if (ox >= 0 && ox < oc && oz >= 0 && oz < oc && old.Contains(oz * oc + ox)) now.Add(iz * nc + ix);
                        }
                    G["cells"] = new JsonArray([.. now.Select(c => (JsonNode?)c)]);
                }
            _terrain["cells"] = nc;
            _terrain["w"] = w; _terrain["d"] = d;
        }
        _grid = null;
        TerrainEdited();
        ShowProps(); RefreshTree();
        Toast($"Terrain {w / 100:0.#} × {d / 100:0.#} m");
    }

    /// <summary>One sculpt dab (kept for the test hooks): Shift lowers, Alt smooths, Ctrl levels.</summary>
    void Dab(Vector3 at, KeyModifiers mods) { if (DabCore(at, mods)) { RebuildTerrain(); Redraw(); } }

    /// <summary>lvlSculptDab: smoothstep falloff at the brush size, full force (Python's own numbers).</summary>
    bool DabCore(Vector3 at, KeyModifiers mods)
    {
        if (_terrain is null) return false;
        var (cells, x0, z0, w, d, _, H) = PyStudio.Grid(_terrain);
        string mode = mods.HasFlag(KeyModifiers.Control) ? "level" : mods.HasFlag(KeyModifiers.Alt) ? "smooth" : mods.HasFlag(KeyModifiers.Shift) ? "lower" : _sculptMode;
        int side = cells + 1;
        float R = _brushR, amt = _brushS, floor = GroundFloor();
        var touched = new List<(int K, float Fall)>();
        float sum = 0;
        for (int iz = 0; iz < side; iz++)
            for (int ix = 0; ix < side; ix++)
            {
                float px = x0 + w * ix / cells, pz = z0 + d * iz / cells;
                float dist = MathF.Sqrt((px - at.X) * (px - at.X) + (pz - at.Z) * (pz - at.Z));
                if (dist > R) continue;
                float f = dist / R, fall = 1 - f * f * (3 - 2 * f);
                int k = iz * side + ix;
                touched.Add((k, fall)); sum += H[k];
            }
        if (touched.Count == 0) return false;
        float avg = sum / touched.Count;
        foreach (var (k, fall) in touched)
        {
            switch (mode)
            {
                case "level": H[k] += ((_levelTarget ?? H[k]) - H[k]) * fall; break;
                case "smooth": H[k] += (avg - H[k]) * fall * 0.5f; break;
                case "lower": H[k] -= amt * fall; break;
                default: H[k] += amt * fall; break;
            }
            if (!_brushBelow && H[k] < floor) H[k] = floor;
        }
        _terrain["cells"] = cells;
        _terrain["heights"] = new JsonArray(H.Select(v => (JsonNode?)Math.Round(v, 2)).ToArray());
        _grid = null;
        return true;
    }

    void FlattenTerrain()
    {
        if (_terrain is null) return;
        Remember();
        EnsureHeights();
        var g = PyStudio.Grid(_terrain);
        _terrain["heights"] = new JsonArray(g.H.Select(_ => (JsonNode?)(double)GroundFloor()).ToArray());
        TerrainEdited();
    }

    /// <summary>lvlPaintDab: weights per corner, and what this layer gains the others give up (heaviest first).</summary>
    bool PaintDab(Vector3 at, int dir)
    {
        if (_terrain?["layers"] is not JsonArray layers || _layerSel < 0 || _layerSel >= layers.Count || layers[_layerSel] is not JsonObject L)
        {
            if (dir > 0) Toast("Pick a texture to paint with first (the swatch in the bar).");
            _stroking = false; _strokeTimer.Stop();
            return false;
        }
        var (cells, x0, z0, w, d, _, _) = PyStudio.Grid(_terrain);
        int side = cells + 1;
        float[] A(JsonObject l)
        {
            var a = (l["alphas"] as JsonArray)?.Select(v => (float)Num0(v)).ToArray();
            return a is not null && a.Length == side * side ? a : new float[side * side];
        }
        var mine = A(L);
        var others = layers.OfType<JsonObject>().Where(o => o != L).Select(o => (O: o, A: A(o))).ToList();
        float R = _paintR, flow = _paintFlow * 2.55f;
        bool any = false;
        for (int iz = 0; iz < side; iz++)
            for (int ix = 0; ix < side; ix++)
            {
                float px = x0 + w * ix / cells, pz = z0 + d * iz / cells;
                float dist = MathF.Sqrt((px - at.X) * (px - at.X) + (pz - at.Z) * (pz - at.Z));
                if (dist > R) continue;
                float f = dist / R, fall = 1 - f * f * (3 - 2 * f);
                int k = iz * side + ix;
                float was = mine[k];
                mine[k] = Math.Clamp(was + dir * flow * fall, 0, 255);
                float gained = mine[k] - was;
                if (gained > 0)
                {
                    float owe = gained;
                    foreach (var o in others.OrderByDescending(o => o.A[k]))
                    {
                        if (owe <= 0) break;
                        float take = MathF.Min(o.A[k], owe);
                        o.A[k] -= take; owe -= take;
                    }
                }
                any = true;
            }
        if (!any) return false;
        L["alphas"] = new JsonArray(mine.Select(v => (JsonNode?)(int)MathF.Round(v)).ToArray());
        foreach (var (o, a) in others) o["alphas"] = new JsonArray(a.Select(v => (JsonNode?)(int)MathF.Round(v)).ToArray());
        return true;
    }

    /// <summary>lvlGrassDab: the cells whose middles are under the brush join this grass (and leave any other); Shift clears.</summary>
    bool GrassDab(Vector3 at, int dir)
    {
        if (_terrain is null) return false;
        var arr = Arr(_terrain, "grass");
        if (CurGrass() is null && dir > 0)
        {
            var kind = (_grassKind.SelectedItem as ComboBoxItem)?.Tag as string ?? GrassCat().FirstOrDefault().Name;
            if (string.IsNullOrEmpty(kind)) { Toast("No grass types yet — set the game folder in Settings; they are read from it."); return false; }
            arr.Add(new JsonObject { ["kind"] = kind, ["cells"] = new JsonArray(), ["seed"] = 1 });
            _grassSel = arr.Count - 1;
        }
        var (n, x0, z0, w, d, _, _) = PyStudio.Grid(_terrain);
        var sets = arr.OfType<JsonObject>().Select(g => (G: g, S: (g["cells"] as JsonArray ?? []).Select(c => (int)Num0(c)).ToHashSet())).ToList();
        var mine = CurGrass();
        float R = _grassR;
        int ix0 = Math.Max(0, (int)MathF.Floor((at.X - R - x0) / w * n)), ix1 = Math.Min(n - 1, (int)MathF.Ceiling((at.X + R - x0) / w * n));
        int iz0 = Math.Max(0, (int)MathF.Floor((at.Z - R - z0) / d * n)), iz1 = Math.Min(n - 1, (int)MathF.Ceiling((at.Z + R - z0) / d * n));
        bool any = false;
        for (int iz = iz0; iz <= iz1; iz++)
            for (int ix = ix0; ix <= ix1; ix++)
            {
                float px = x0 + w * (ix + 0.5f) / n, pz = z0 + d * (iz + 0.5f) / n;
                if (MathF.Sqrt((px - at.X) * (px - at.X) + (pz - at.Z) * (pz - at.Z)) > R) continue;
                int k = iz * n + ix;
                foreach (var (g, s) in sets)
                {
                    if (dir > 0 && g == mine) { if (s.Add(k)) any = true; }
                    else if (s.Remove(k)) any = true;
                }
            }
        if (!any) return false;
        foreach (var (g, s) in sets) g["cells"] = new JsonArray([.. s.OrderBy(x => x).Select(x => (JsonNode?)x)]);
        return true;
    }

    // ── drawing: the textured terrain, its overlays, the ring ──────────────────────────────

    const string OverlayKey = "lv-overlay", RingKey2 = "lv-ring";

    /// <summary>lvlUvMap: a world-size tile, turned about the middle, V stretched by the texture's aspect.</summary>
    static float[] UvFor(int cells, float w, JsonObject? uv, float aspect)
    {
        int side = cells + 1;
        double a = Num0(uv?["rot"]) * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a);
        double t = uv?["tile"] is { } tl ? w / Math.Max(1, Num0(tl)) : uv?["tiles"] is { } ts ? Num0(ts) : w / 400.0;
        var o = new float[side * side * 2];
        for (int iz = 0; iz < side; iz++)
            for (int ix = 0; ix < side; ix++)
            {
                double fx = (double)ix / cells - 0.5, fz = (double)iz / cells - 0.5;
                double ru = fx * c - fz * s, rv = fx * s + fz * c;
                int k = iz * side + ix;
                o[k * 2] = (float)(ru * t + t / 2); o[k * 2 + 1] = (float)((rv * t + t / 2) * aspect);
            }
        return o;
    }

    static readonly byte[] White2 = [255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255];

    /// <summary>The terrain as the game draws it: the ground texture tiled, times the tint (its vertex colour).</summary>
    SceneView.Part TerrainPart((float[] Positions, int[] Indices) tm)
    {
        var (cells, _, _, w, _, _, _) = PyStudio.Grid(_terrain!);
        var tex = GroundOf() is { } g ? TexRgba(g.Png) : null;
        var t = TerrainTint();
        int nv = tm.Positions.Length / 3;
        var col = new float[nv * 4];
        for (int i = 0; i < nv; i++) { col[i * 4] = t[0] / 255f; col[i * 4 + 1] = t[1] / 255f; col[i * 4 + 2] = t[2] / 255f; col[i * 4 + 3] = 1; }
        float aspect = tex is { } tx ? (float)tx.W / tx.H : 1;
        var uv = UvFor(cells, w, _terrain!["uv"] as JsonObject, aspect);
        return new SceneView.Part("terrain", tm.Positions, tm.Indices, uv, tex?.Rgba ?? White2, tex?.W ?? 2, tex?.H ?? 2, false, col);
    }

    /// <summary>Everything drawn over the terrain: paint layers, paths, water, grass, zones, the level's edge.</summary>
    void RefreshOverlay()
    {
        var parts = new List<SceneView.Part>();
        if (_terrain is not null)
        {
            try
            {
                var (cells, x0, z0, w, d, y0, H) = PyStudio.Grid(_terrain);
                int side = cells + 1;
                Vector3 Corner(int ix, int iz, float lift) => new(x0 + w * ix / cells, y0 + H[iz * side + ix] + lift, z0 + d * iz / cells);

                // paint layers: the same grid a hair up, each corner's weight as its alpha
                int li = 0;
                foreach (var L in (_terrain["layers"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    li++;
                    var al = (L["alphas"] as JsonArray)?.Select(v => (float)Num0(v)).ToArray();
                    if (al is null || al.Length != side * side || al.All(v => v <= 0)) continue;
                    var gt = TexByName((L["source"] as JsonObject)?["name"]?.ToString() ?? L["name"]?.ToString());
                    var tex = gt is null ? null : TexRgba(gt.Png);
                    var tint = (L["tint"] ?? (L["source"] as JsonObject)?["tint"]) is JsonArray { Count: 3 } tt ? new[] { (float)Num0(tt[0]), (float)Num0(tt[1]), (float)Num0(tt[2]) } : [255f, 255f, 255f];
                    var pos = new float[side * side * 3]; var col = new float[side * side * 4];
                    for (int iz = 0; iz < side; iz++)
                        for (int ix = 0; ix < side; ix++)
                        {
                            int k = iz * side + ix; var c = Corner(ix, iz, 1.5f + li * 0.5f);
                            pos[k * 3] = c.X; pos[k * 3 + 1] = c.Y; pos[k * 3 + 2] = c.Z;
                            col[k * 4] = tint[0] / 255f; col[k * 4 + 1] = tint[1] / 255f; col[k * 4 + 2] = tint[2] / 255f; col[k * 4 + 3] = al[k] / 255f;
                        }
                    var idx = new List<int>();
                    for (int iz = 0; iz < cells; iz++)
                        for (int ix = 0; ix < cells; ix++)
                        {
                            int a = iz * side + ix, b = a + 1, c = a + side, e = c + 1;
                            if (al[a] + al[b] + al[c] + al[e] <= 0) continue;
                            idx.AddRange([a, c, b, b, c, e]);
                        }
                    float aspect = tex is { } tx ? (float)tx.W / tx.H : 1;
                    parts.Add(new SceneView.Part("", pos, [.. idx], UvFor(cells, w, L["uv"] as JsonObject ?? _terrain["uv"] as JsonObject, aspect), tex?.Rgba ?? White2, tex?.W ?? 2, tex?.H ?? 2, false, col, Blend: true));
                }

                // grass: the game's blades on every planted cell (lvlGrassRefresh -- nine crossed cards a
                // cell, 120 x 95, scattered by the cell's own hash so they stay put while you paint)
                // (the author 2026-12-01: "i also want the grass too show up instead of a green highlighter")
                foreach (var G in (_terrain["grass"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var cs = (G["cells"] as JsonArray ?? []).Select(c => (int)Num0(c)).Where(c => c >= 0 && c < cells * cells).ToList();
                    if (cs.Count == 0) continue;
                    string kind = G["kind"]?.ToString() ?? "";
                    var tex = GrassTex(kind);
                    float[] tint = kind.Length == 0 || kind.Contains("White", StringComparison.OrdinalIgnoreCase) || kind.Contains("Basic", StringComparison.OrdinalIgnoreCase)
                        ? [0.42f, 0.72f, 0.28f, 1] : [1f, 1f, 1f, 1];
                    const float BW = 120, BH = 95; const int PER = 9;
                    var pos = new List<float>(cs.Count * PER * 24); var uv = new List<float>(cs.Count * PER * 16);
                    var col = new List<float>(cs.Count * PER * 32); var idx = new List<int>(cs.Count * PER * 12);
                    foreach (var k in cs)
                    {
                        int ix = k % cells, iz = k / cells;
                        uint h = unchecked((uint)k * 2654435761u);
                        for (int j2 = 0; j2 < PER; j2++)
                        {
                            h ^= h << 13; h ^= h >> 17; h ^= h << 5;
                            float fx = (h & 0xffff) / 65536f, fz = ((h >> 16) & 0xffff) / 65536f, ang = ((h >> 8) & 0xff) / 255f * MathF.PI;
                            float wx = x0 + w * (ix + fx) / cells, wz = z0 + d * (iz + fz) / cells;
                            float wy = (TerrainHeight(wx, wz) ?? y0) - 2, sc = 0.8f + ((h >> 3) & 0xff) / 255f * 0.5f, top = wy + BH * sc;
                            for (int q = 0; q < 2; q++)
                            {
                                float t = ang + q * MathF.PI / 2, dx = MathF.Cos(t) * BW * sc / 2, dz = MathF.Sin(t) * BW * sc / 2;
                                int o = pos.Count / 3;
                                pos.AddRange([wx - dx, wy, wz - dz, wx + dx, wy, wz + dz, wx - dx, top, wz - dz, wx + dx, top, wz + dz]);
                                uv.AddRange([0, 1, 1, 1, 0, 0, 1, 0]);
                                for (int v = 0; v < 4; v++) col.AddRange(tint);
                                idx.AddRange([o, o + 1, o + 2, o + 1, o + 3, o + 2]);
                            }
                        }
                    }
                    parts.Add(new SceneView.Part("", [.. pos], [.. idx], [.. uv], tex.Rgba, tex.W, tex.H, true, [.. col]));
                }

                // paths: a ribbon along the points, its edges fading
                int pi = 0;
                foreach (var P in (_terrain["paths"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    bool sel = pi++ == _pathSel;
                    var pts = Pts(P);
                    if (pts.Count >= 2) parts.Add(PathRibbon(P, pts));
                    if (sel || _tool == "path") parts.Add(Markers(pts, sel ? _ptSel : -1, sel ? [1f, 0.8f, 0.3f, 1] : [0.7f, 0.6f, 0.4f, 1], line: true, closed: false));
                }

                // water: the shoreline filled flat at its height
                int wi = 0;
                foreach (var Wt in (_terrain["water"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    bool sel = wi++ == _waterSel;
                    var pts = Pts(Wt);
                    float y = (float)Num0(Wt["y"]);
                    if (pts.Count >= 3 && Polygon(pts, y, [0.18f, 0.42f, 0.66f, sel ? 0.62f : 0.5f]) is { } poly) parts.Add(poly);
                    if (sel || _tool == "water") parts.Add(Markers(pts, sel ? _ptSel : -1, sel ? [0.45f, 0.8f, 1f, 1] : [0.3f, 0.55f, 0.75f, 1], line: true, closed: true));
                }
            }
            catch (Exception e) { App.Log("overlay", e); }
        }
        // zones (they live on the scene, not the terrain)
        int zi = 0;
        foreach (var Z in (_zones ?? []).OfType<JsonObject>())
        {
            bool sel = zi++ == _zoneSel;
            var pts = Pts(Z);
            if (pts.Count >= 3)
            {
                float y = pts.Max(q => TerrainHeight(q.X, q.Y) ?? _lView.GroundY) + 8;
                if (Polygon(pts, y, [0.85f, 0.25f, 0.2f, sel ? 0.4f : 0.28f]) is { } poly) parts.Add(poly);
            }
            else if (pts.Count > 0)
            {
                var sz = Z["size"] as JsonArray;
                float hw = (float)Num0(sz?[0], 600) / 2, hd = (float)Num0(sz?[2], 600) / 2, hh = (float)Num0(sz?[1], 1000);
                foreach (var q in pts)
                {
                    float gy = TerrainHeight(q.X, q.Y) ?? _lView.GroundY;
                    parts.Add(BoxPart(new Vector3(q.X - hw, gy, q.Y - hd), new Vector3(q.X + hw, gy + hh, q.Y + hd), [0.85f, 0.25f, 0.2f, 0.25f]));
                }
            }
            if (sel || _tool == "zone") parts.Add(Markers(pts, sel ? _ptSel : -1, sel ? [1f, 0.4f, 0.3f, 1] : [0.75f, 0.3f, 0.25f, 1], line: true, closed: pts.Count >= 3));
        }
        // the level's edge (Reach / up), when asked for
        if (_showBounds && _terrain is not null)
        {
            var (_, x0, z0, w, d, y0, H) = PyStudio.Grid(_terrain);
            float m = (float)Num0(_terrain["bounds_margin"], 4000), up = (float)Num0(_terrain["bounds_height"], 8000);
            var a = new Vector3(x0 - m, y0 + H.Min() - 500, z0 - m); var b = new Vector3(x0 + w + m, y0 + H.Max() + up, z0 + d + m);
            parts.Add(Edges(a, b, [0.95f, 0.55f, 0.2f, 1]));
        }
        _lView.AddParts(OverlayKey, parts);
        _lView.Refresh();
    }

    /// <summary>The brush ring (lvlSculptRing): the brush size and half of it, lying on the ground under the cursor.</summary>
    void RefreshRing()
    {
        var parts = new List<SceneView.Part>();
        if (BrushTool && _brushAt is { } at && _terrain is not null)
        {
            float R = _tool switch { "paint" => _paintR, "grass" => _grassR, _ => _brushR };
            float[] c = _tool switch { "paint" => [0.55f, 0.75f, 1f, 1], "grass" => [0.55f, 1f, 0.45f, 1], _ => [1f, 0.82f, 0.3f, 1] };
            foreach (var r in new[] { R, R * 0.5f }) parts.Add(Circle(at, r, MathF.Max(6, R * 0.012f), c));
        }
        _lView.AddParts(RingKey2, parts);
        _lView.Refresh();
    }

    SceneView.Part Circle(Vector3 at, float r, float thick, float[] c)
    {
        const int n = 72;
        var pos = new List<float>(); var idx = new List<int>(); var col = new List<float>();
        for (int i = 0; i <= n; i++)
        {
            float a = i * MathF.PI * 2 / n, cx = MathF.Cos(a), sz = MathF.Sin(a);
            foreach (var rr in new[] { r - thick / 2, r + thick / 2 })
            {
                float x = at.X + cx * rr, z = at.Z + sz * rr;
                pos.AddRange([x, (TerrainHeight(x, z) ?? at.Y) + 6, z]);
                col.AddRange(c);
            }
            if (i < n) { int o = i * 2; idx.AddRange([o, o + 2, o + 1, o + 1, o + 2, o + 3]); }
        }
        return new SceneView.Part("", [.. pos], [.. idx], null, null, 0, 0, false, [.. col], Unlit: true, OnTop: true);
    }

    /// <summary>A post at every point (the picked one brighter), joined by a line along the ground.</summary>
    SceneView.Part Markers(List<Vector2> pts, int picked, float[] c, bool line, bool closed)
    {
        var pos = new List<float>(); var idx = new List<int>(); var col = new List<float>();
        void Box(Vector3 a, Vector3 b, float[] cc)
        {
            int o = pos.Count / 3;
            for (int i = 0; i < 8; i++) { pos.AddRange([(i & 1) == 0 ? a.X : b.X, (i & 2) == 0 ? a.Y : b.Y, (i & 4) == 0 ? a.Z : b.Z]); col.AddRange(cc); }
            foreach (var k in new[] { 0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3 }) idx.Add(o + k);
        }
        for (int i = 0; i < pts.Count; i++)
        {
            var p = PointWorld(pts[i]);
            float s = i == picked ? 26 : 18;
            Box(p - new Vector3(s, 0, s), p + new Vector3(s, 70, s), i == picked ? [1f, 1f, 1f, 1] : c);
        }
        if (line && pts.Count >= 2)
        {
            int segs = closed ? pts.Count : pts.Count - 1;
            for (int i = 0; i < segs; i++)
            {
                var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                var dir = b - a; float len = dir.Length(); if (len < 1) continue;
                var nrm = new Vector2(-dir.Y, dir.X) / len * 5;
                int steps = Math.Max(1, (int)(len / 120));
                for (int sgm = 0; sgm < steps; sgm++)
                {
                    var p0 = a + dir * sgm / steps; var p1 = a + dir * (sgm + 1) / steps;
                    float y0 = PointWorld(p0).Y + 4, y1 = PointWorld(p1).Y + 4;
                    int o = pos.Count / 3;
                    pos.AddRange([p0.X - nrm.X, y0, p0.Y - nrm.Y, p0.X + nrm.X, y0, p0.Y + nrm.Y, p1.X - nrm.X, y1, p1.Y - nrm.Y, p1.X + nrm.X, y1, p1.Y + nrm.Y]);
                    for (int k = 0; k < 4; k++) col.AddRange(c);
                    idx.AddRange([o, o + 2, o + 1, o + 1, o + 2, o + 3]);
                }
            }
        }
        return new SceneView.Part("", [.. pos], [.. idx], null, null, 0, 0, false, [.. col], Unlit: true, OnTop: true);
    }

    /// <summary>A path's ribbon exactly as the build makes it (<see cref="GroundPass.Ribbon"/>): the texture runs along it, and it lies on the ground.</summary>
    SceneView.Part PathRibbon(JsonObject P, List<Vector2> pts)
    {
        var empty = new SceneView.Part("", [], [], null, null, 0, 0, false);
        if (_terrain is null) return empty;
        float width = (float)Num0(P["width"], 300); if (width <= 0) width = 300;
        double feather = P["feather"] is null ? 0.35 : Num0(P["feather"]);
        var gt = TexByName((P["source"] as JsonObject)?["name"]?.ToString() ?? P["name"]?.ToString());
        var tex = gt is null ? null : TexRgba(gt.Png);
        double aspect = tex is { } tx ? tx.W / (double)Math.Max(1, tx.H) : 1;
        double tile = Num0(P["tile"]) is var tl && tl > 0 ? tl : width * aspect;
        var tint = (P["tint"] ?? (P["source"] as JsonObject)?["tint"]) is JsonArray { Count: 3 } tt ? new[] { (float)Num0(tt[0]) / 255, (float)Num0(tt[1]) / 255, (float)Num0(tt[2]) / 255 } : [1f, 1f, 1f];
        var (cells, x0, z0, w, d, _, _) = PyStudio.Grid(_terrain);
        double Ground(double x, double z) => TerrainHeight(Math.Clamp((float)x, x0, x0 + w), Math.Clamp((float)z, z0, z0 + d)) ?? _lView.GroundY;
        if (GroundPass.Ribbon([.. pts.Select(p => ((double)p.X, (double)p.Y))], width, feather, tile, Math.Min(w, d) / cells / 3.0, Ground) is not { } rb) return empty;
        var pos = new float[rb.Verts.Count * 3]; var uv = new float[rb.Verts.Count * 2]; var col = new float[rb.Verts.Count * 4];
        for (int i = 0; i < rb.Verts.Count; i++)
        {
            var v = rb.Verts[i];
            pos[i * 3] = (float)v.X; pos[i * 3 + 1] = (float)v.Y; pos[i * 3 + 2] = (float)v.Z;
            uv[i * 2] = (float)v.U; uv[i * 2 + 1] = (float)v.V;
            col[i * 4] = tint[0]; col[i * 4 + 1] = tint[1]; col[i * 4 + 2] = tint[2]; col[i * 4 + 3] = v.Alpha / 255f;
        }
        var idx = new int[rb.Tris.Count * 3];
        for (int i = 0; i < rb.Tris.Count; i++) { var (a, b, c) = rb.Tris[i]; idx[i * 3] = a; idx[i * 3 + 1] = b; idx[i * 3 + 2] = c; }
        return new SceneView.Part("", pos, idx, uv, tex?.Rgba ?? White2, tex?.W ?? 2, tex?.H ?? 2, false, col, Blend: true);
    }

    /// <summary>A flat polygon at a height (ear clipping -- a shoreline can be any shape).</summary>
    static SceneView.Part? Polygon(List<Vector2> pts, float y, float[] c)
    {
        var tris = EarClip(pts);
        if (tris.Count == 0) return null;
        var pos = new List<float>(); var col = new List<float>();
        foreach (var p in pts) { pos.AddRange([p.X, y, p.Y]); col.AddRange(c); }
        return new SceneView.Part("", [.. pos], [.. tris], null, null, 0, 0, false, [.. col], Blend: true, Unlit: true);
    }

    static List<int> EarClip(List<Vector2> pts)
    {
        var res = new List<int>();
        int n = pts.Count;
        if (n < 3) return res;
        double area = 0;
        for (int i = 0; i < n; i++) { var a = pts[i]; var b = pts[(i + 1) % n]; area += a.X * b.Y - b.X * a.Y; }
        var V = Enumerable.Range(0, n).ToList();
        if (area < 0) V.Reverse();
        static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        int guard = 0;
        while (V.Count > 3 && guard++ < 5000)
        {
            bool cut = false;
            for (int i = 0; i < V.Count; i++)
            {
                int ia = V[(i + V.Count - 1) % V.Count], ib = V[i], ic = V[(i + 1) % V.Count];
                var A = pts[ia]; var B = pts[ib]; var C = pts[ic];
                if (Cross(A, B, C) <= 0) continue;
                bool inside = false;
                foreach (var k in V)
                {
                    if (k == ia || k == ib || k == ic) continue;
                    var P = pts[k];
                    if (Cross(A, B, P) >= 0 && Cross(B, C, P) >= 0 && Cross(C, A, P) >= 0) { inside = true; break; }
                }
                if (inside) continue;
                res.AddRange([ia, ib, ic]);
                V.RemoveAt(i);
                cut = true;
                break;
            }
            if (!cut) break;                               // self-crossing: what is left is not filled
        }
        if (V.Count == 3) res.AddRange([V[0], V[1], V[2]]);
        // both faces: seen from below (the camera dips under water) too
        int m = res.Count;
        for (int i = 0; i < m; i += 3) res.AddRange([res[i], res[i + 2], res[i + 1]]);
        return res;
    }

    static SceneView.Part BoxPart(Vector3 a, Vector3 b, float[] c)
    {
        var pos = new List<float>(); var col = new List<float>(); var idx = new List<int>();
        for (int i = 0; i < 8; i++) { pos.AddRange([(i & 1) == 0 ? a.X : b.X, (i & 2) == 0 ? a.Y : b.Y, (i & 4) == 0 ? a.Z : b.Z]); col.AddRange(c); }
        int[] f = [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3];
        foreach (var k in f) idx.Add(k);
        foreach (var k in f.Reverse()) idx.Add(k);
        return new SceneView.Part("", [.. pos], [.. idx], null, null, 0, 0, false, [.. col], Blend: true, Unlit: true);
    }

    /// <summary>The twelve edges of a box as thin bars.</summary>
    static SceneView.Part Edges(Vector3 a, Vector3 b, float[] c)
    {
        var pos = new List<float>(); var col = new List<float>(); var idx = new List<int>();
        float t = MathF.Max(8, (b.X - a.X) * 0.0015f);
        void Bar(Vector3 p, Vector3 q)
        {
            var lo = Vector3.Min(p, q) - new Vector3(t); var hi = Vector3.Max(p, q) + new Vector3(t);
            int o = pos.Count / 3;
            for (int i = 0; i < 8; i++) { pos.AddRange([(i & 1) == 0 ? lo.X : hi.X, (i & 2) == 0 ? lo.Y : hi.Y, (i & 4) == 0 ? lo.Z : hi.Z]); col.AddRange(c); }
            foreach (var k in new[] { 0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3 }) idx.Add(o + k);
        }
        var c8 = Enumerable.Range(0, 8).Select(i => new Vector3((i & 1) == 0 ? a.X : b.X, (i & 2) == 0 ? a.Y : b.Y, (i & 4) == 0 ? a.Z : b.Z)).ToArray();
        foreach (var (i, j) in new[] { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6), (5, 7), (0, 4), (1, 5), (2, 6), (3, 7) }) Bar(c8[i], c8[j]);
        return new SceneView.Part("", [.. pos], [.. idx], null, null, 0, 0, false, [.. col], Unlit: true);
    }
}
