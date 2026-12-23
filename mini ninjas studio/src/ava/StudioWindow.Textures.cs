using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Textures (PNG → RGBA for the viewport) and Model Studio's TARGET mode: a subject's parts by texture
/// group, one brought forward with the rest faded, and its texture shown and saveable.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "we are also missing the target mode and textures".) Textures come from the Python
/// studio's data: a ninja's from subjects.json (PNG data URIs per texture name), a prop's from its
/// entity folder (tex*.png per mesh.obj part). Decoded with Avalonia's own Skia decoder -- nothing extra.
/// </remarks>
public partial class StudioWindow
{
    /// <summary>The PNGs of what is on show in Model Studio, by group (for the target panel).</summary>
    readonly Dictionary<string, byte[]> _shownPng = [];

    /// <summary>A PNG as straight RGBA rows (top row first), or null if it cannot be decoded.</summary>
    static (byte[] Rgba, int W, int H)? DecodePng(byte[]? png)
    {
        if (png is null || png.Length < 8) return null;
        try
        {
            using var ms = new MemoryStream(png);
            using var bmp = new Bitmap(ms);
            int w = bmp.PixelSize.Width, h = bmp.PixelSize.Height;
            if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;
            var buf = new byte[w * h * 4];
            unsafe { fixed (byte* p = buf) bmp.CopyPixels(new PixelRect(0, 0, w, h), (IntPtr)p, buf.Length, w * 4); }
            bool bgra = bmp.Format is not { } f || f != PixelFormats.Rgba8888;
            bool premul = bmp.AlphaFormat is AlphaFormat.Premul;
            for (int i = 0; i < buf.Length; i += 4)
            {
                byte a = buf[i + 3];
                if (bgra) (buf[i], buf[i + 2]) = (buf[i + 2], buf[i]);
                if (premul && a > 0 && a < 255)
                {
                    buf[i] = (byte)Math.Min(255, buf[i] * 255 / a);
                    buf[i + 1] = (byte)Math.Min(255, buf[i + 1] * 255 / a);
                    buf[i + 2] = (byte)Math.Min(255, buf[i + 2] * 255 / a);
                }
            }
            return (buf, w, h);
        }
        catch { return null; }
    }

    /// <summary>Textured parts off a worker (reading and decoding both), handed to the view under a key.</summary>
    internal async Task<SceneView.MeshInfo?> LoadParts(SceneView view, string key, Func<List<MeshPart>?> read, Dictionary<string, byte[]>? keepPng = null)
    {
        if (view.HasMesh(key) && keepPng is null) return view.Info(key);
        var parts = await Task.Run<(List<SceneView.Part> list, List<MeshPart> src)?>(() =>
        {
            var src = read();
            if (src is null) return null;
            var cache = new Dictionary<byte[], (byte[] Rgba, int W, int H)?>(ReferenceEqualityComparer.Instance);
            var list = new List<SceneView.Part>();
            foreach (var p in src)
            {
                (byte[] Rgba, int W, int H)? t = null;
                if (p.Png is { } png) { if (!cache.TryGetValue(png, out t)) cache[png] = t = DecodePng(png); }
                // a pass the game blends by vertex alpha (snow over bark) is drawn so, after the solid ones
                float[]? col = null;
                if (p.Alpha is { } va) { col = new float[va.Length * 4]; for (int k = 0; k < va.Length; k++) { col[k * 4] = col[k * 4 + 1] = col[k * 4 + 2] = 1; col[k * 4 + 3] = va[k]; } }
                list.Add(new SceneView.Part(p.Group, p.Pos, p.Idx, p.Uv, t?.Rgba, t?.W ?? 0, t?.H ?? 0, p.Cut, col, Blend: col is not null));
            }
            return (list, src);
        });
        if (parts is null) return null;
        if (keepPng is not null)
        {
            keepPng.Clear();
            // (the game's own picture, not the black one Suzume wears her sign in: PyStudio.BlackOn)
            foreach (var p in parts.Value.src) if ((p.GamePng ?? p.Png) is { } png && p.Group.Length > 0) keepPng.TryAdd(p.Group, png);
        }
        return view.HasMesh(key) ? view.Info(key) : view.AddParts(key, parts.Value.list);
    }

    // ── target mode ─────────────────────────────────────────────────────────────────────────

    /// <summary>A friendlier name for a part group: a ninja's texture name, or a prop's partN.</summary>
    static string GroupName(string subjectLabel, string g) => g switch
    {
        "Hiro" => "Body", "Master" or "Futo" or "Suzume" or "Tora" or "Kunoichi" or "Shun" => "Body",
        "KunoichiSpearHandle" => "Spear handle", "KunoichiSpear" => "Spear blade",
        "ShunBow" => "Bow", "ShunBow2" => "Bow string", "Hammer2" => "Weapon",
        _ when g.StartsWith("part") && int.TryParse(g[4..], out int n) => $"Part {n + 1}",
        _ => g.Replace('_', ' '),                     // (a button takes the underscore for a keyboard shortcut)
    };

    /// <summary>The target panel under a picked model: Everything + one chip per group, and the target's texture.</summary>
    void ShowTargets(string title, SceneView.MeshInfo info)
    {
        _mView.FocusGroup = null;
        var groups = info.Groups;
        if (groups.Count < 1) return;
        _mDetails.Children.Add(Lab("Parts", 18));
        var chips = new WrapPanel();
        var texBox = new StackPanel();
        Button? on = null;
        void Pick(Button b, string? g)
        {
            if (on is not null) on.Classes.Set("on", false);
            on = b; b.Classes.Set("on", true);
            _mView.FocusGroup = g;
            _mView.Refresh();
            texBox.Children.Clear();
            if (g is null)
            {
                texBox.Children.Add(Hint($"Everything — {groups.Count} part(s). Pick one to bring it forward and see its texture."));
                return;
            }
            Status(selected: $"{title} › {GroupName(title, g)}");
            if (_shownPng.TryGetValue(g, out var png)) ShowTexture(texBox, GroupName(title, g), png);
            else texBox.Children.Add(Hint("No texture for this part."));
        }
        var all = new Button { Content = "Everything" }; all.Classes.Add("chip");
        all.Click += (_, _) => Pick(all, null);
        chips.Children.Add(all);
        foreach (var g in groups)
        {
            var b = new Button { Content = GroupName(title, g) }; b.Classes.Add("chip");
            ToolTip.SetTip(b, g);
            string grp = g;
            b.Click += (_, _) => Pick(b, grp);
            chips.Children.Add(b);
        }
        _mDetails.Children.Add(chips);
        _mDetails.Children.Add(WithTop(texBox, 8));
        Pick(all, null);
    }

    void ShowTexture(StackPanel box, string name, byte[] png)
    {
        try
        {
            using var ms = new MemoryStream(png);
            var bmp = new Bitmap(ms);
            box.Children.Add(Lab("Texture", 4));
            box.Children.Add(new Border
            {
                BorderBrush = Brush.Parse("#392F22"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Background = Brush.Parse("#15120D"), Padding = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Left,
                Child = new Image { Source = bmp, MaxWidth = 272, MaxHeight = 272, Stretch = Stretch.Uniform },
            });
            box.Children.Add(WithTop(Hint($"{name} · {bmp.PixelSize.Width} × {bmp.PixelSize.Height}"), 6));
            var save = Sbtn("Save texture as PNG…");
            save.Click += async (_, _) =>
            {
                try
                {
                    var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    {
                        Title = "Save texture", SuggestedFileName = name.Replace(' ', '_') + ".png", DefaultExtension = "png",
                        FileTypeChoices = [new FilePickerFileType("PNG image") { Patterns = ["*.png"] }],
                    });
                    if (f?.TryGetLocalPath() is { } path) { await File.WriteAllBytesAsync(path, png); Toast("Saved " + Path.GetFileName(path)); }
                }
                catch (Exception e) { Toast("could not save it: " + e.Message); }
            };
            box.Children.Add(WithTop(save, 8));
        }
        catch { box.Children.Add(Hint("The texture could not be shown.")); }
    }
}
