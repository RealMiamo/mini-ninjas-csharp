using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Launcher;

/// <summary>
/// The tabs that came over from the HTML interface after the first three.
/// </summary>
/// <remarks>
/// Kept beside <see cref="NativeForm"/> rather than inside it because the window file was already
/// the length where finding anything costs more than the code does. Nothing here is new behaviour:
/// every button calls the same <see cref="Api"/> method the page called.
/// </remarks>
public sealed partial class NativeForm
{
    // ── shading presets ─────────────────────────────────────────────────────────────────────
    readonly ListView _presets = new();
    readonly Label _presetInfo = new();
    readonly Button _presetApply = new(), _presetDelete = new(), _presetRefresh = new();
    string _activePreset = "";

    void BuildShading(Panel page)
    {
        page.Controls.Add(new Label
        {
            Text = "Entity lighting presets. Make them with the in-game panel (press C, then the "
                 + "Presets button) or download them from Browse; the one you pick here is what the "
                 + "game starts with.",
            ForeColor = Dim, AutoSize = false, Location = new Point(8, 8), Size = new Size(830, 34),
        });

        _presets.Location = new Point(8, 48);
        _presets.Size = new Size(330, 200);
        _presets.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Bottom;
        _presets.View = View.Details;
        _presets.FullRowSelect = true;
        _presets.MultiSelect = false;
        _presets.HeaderStyle = ColumnHeaderStyle.None;
        _presets.BackColor = Panel;
        _presets.ForeColor = Ink;
        _presets.BorderStyle = BorderStyle.FixedSingle;
        _presets.Columns.Add("Preset", 320);
        _presets.SelectedIndexChanged += (_, _) => ShowPreset();
        page.Controls.Add(_presets);

        _presetInfo.Location = new Point(352, 48);
        _presetInfo.Size = new Size(490, 200);
        _presetInfo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        _presetInfo.ForeColor = Dim;
        page.Controls.Add(_presetInfo);

        Style(_presetApply, "Use this one", new Point(8, 256), 120);
        _presetApply.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _presetApply.Click += (_, _) => PresetAction(apply: true);
        page.Controls.Add(_presetApply);

        Style(_presetDelete, "Delete", new Point(136, 256), 90);
        _presetDelete.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _presetDelete.Click += (_, _) => PresetAction(apply: false);
        page.Controls.Add(_presetDelete);

        Style(_presetRefresh, "Refresh", new Point(234, 256), 90);
        _presetRefresh.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _presetRefresh.Click += (_, _) => ReadShading();
        page.Controls.Add(_presetRefresh);
    }

    JsonObject? _presetData;

    void ReadShading()
    {
        try
        {
            var r = JsonSerializer.SerializeToNode(_api.shader_presets())?.AsObject();
            _presetData = r?["presets"]?.AsObject();
            _activePreset = r?["active"]?.ToString() ?? "";

            _presets.Items.Clear();
            foreach (var n in r?["names"]?.AsArray() ?? [])
            {
                var name = n?.ToString() ?? "";
                if (name.Length == 0) continue;
                // ⚠ the active one is marked in the text, not with a checkbox: a tick box here
                // would read as "several can be on", and only one preset is ever in use.
                var it = new ListViewItem(name == _activePreset ? name + "   ← in use" : name)
                { Tag = name };
                if (name == _activePreset) it.ForeColor = Accent;
                _presets.Items.Add(it);
            }
            if (_presets.Items.Count == 0)
                _presetInfo.Text = "No presets yet.\r\n\r\nSave one from the in-game shading panel, "
                                 + "or get one from the Browse tab.";
            else ShowPreset();
        }
        catch (Exception e) { _presetInfo.Text = "Could not read the presets: " + e.Message; }
    }

    void ShowPreset()
    {
        if (_presets.SelectedItems.Count == 0) { _presetInfo.Text = ""; return; }
        var name = _presets.SelectedItems[0].Tag as string ?? "";
        var row = _presetData?[name] as JsonObject;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(name + (name == _activePreset ? "   (in use)" : ""));
        var author = row?["author"]?.ToString() ?? "";
        var modified = row?["modified_by"]?.ToString() ?? "";
        if (author.Length > 0) sb.AppendLine("by " + author);
        if (modified.Length > 0) sb.AppendLine("changed by " + modified);
        sb.AppendLine();
        if (row?["values"] is JsonObject vals)
            foreach (var kv in vals)
                sb.AppendLine("   " + kv.Key + " = " + kv.Value?.ToString());
        _presetInfo.Text = sb.ToString();
    }

    void PresetAction(bool apply)
    {
        if (_presets.SelectedItems.Count == 0) { Status("Pick a preset first."); return; }
        var name = _presets.SelectedItems[0].Tag as string ?? "";
        try
        {
            object result = apply ? _api.set_shader_preset(name) : _api.delete_shader_preset(name);
            var r = JsonSerializer.SerializeToNode(result)?.AsObject();
            bool ok = r?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            Status(ok ? (apply ? $"'{name}' will be used in the game." : $"'{name}' deleted.")
                      : r?["error"]?.ToString() ?? "That did not work.");
        }
        catch (Exception e) { Status("That did not work: " + e.Message); }
        ReadShading();
    }

    // ── achievements ────────────────────────────────────────────────────────────────────────
    readonly ListView _achv = new();
    readonly Label _achvHead = new();
    readonly ComboBox _achvSlot = new();
    readonly ImageList _achvIcons = new() { ImageSize = new Size(32, 32), ColorDepth = ColorDepth.Depth32Bit };
    bool _achvFilling;

    void BuildAchievements(Panel page)
    {
        _achvHead.Location = new Point(8, 8);
        _achvHead.Size = new Size(560, 20);
        _achvHead.ForeColor = Dim;
        _achvHead.AutoSize = false;
        page.Controls.Add(_achvHead);

        page.Controls.Add(new Label
        {
            Text = "Save slot", ForeColor = Dim, AutoSize = true, Location = new Point(600, 10),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
        });
        _achvSlot.Location = new Point(664, 6);
        _achvSlot.Width = 174;
        _achvSlot.DropDownStyle = ComboBoxStyle.DropDownList;
        _achvSlot.FlatStyle = FlatStyle.Flat;
        _achvSlot.BackColor = Panel;
        _achvSlot.ForeColor = Ink;
        _achvSlot.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _achvSlot.SelectedIndexChanged += (_, _) => { if (!_achvFilling) ReadAchievements(); };
        page.Controls.Add(_achvSlot);

        _achv.Location = new Point(8, 36);
        _achv.Size = new Size(834, 254);
        _achv.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        _achv.View = View.Details;
        _achv.FullRowSelect = true;
        _achv.BackColor = Panel;
        _achv.ForeColor = Ink;
        _achv.BorderStyle = BorderStyle.FixedSingle;
        _achv.SmallImageList = _achvIcons;
        _achv.Columns.Add("", 40);
        _achv.Columns.Add("Achievement", 220);
        _achv.Columns.Add("Tier", 70);
        _achv.Columns.Add("Progress", 90);
        _achv.Columns.Add("What it takes", 400);
        DarkHeader(_achv);
        page.Controls.Add(_achv);
    }

    /// <summary>The same owner-drawn header the mods list uses; a ListView ignores BackColor here.</summary>
    void DarkHeader(ListView lv)
    {
        lv.OwnerDraw = true;
        lv.DrawColumnHeader += (_, e) =>
        {
            using var b = new SolidBrush(Panel);
            e.Graphics.FillRectangle(b, e.Bounds);
            using var pen = new Pen(Color.FromArgb(0x2c, 0x33, 0x3d));
            e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", Font,
                new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height),
                Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        };
        lv.DrawItem += (_, e) => e.DrawDefault = true;
        lv.DrawSubItem += (_, e) => e.DrawDefault = true;
    }

    void ReadAchievements()
    {
        try
        {
            int slot = _achvSlot.SelectedItem is SlotRow s ? s.Index : -1;
            var r = JsonSerializer.SerializeToNode(_api.achievements(slot))?.AsObject();
            if (r is null) return;

            _achvFilling = true;
            if (_achvSlot.Items.Count == 0)
                foreach (var sl in r["slots"]?.AsArray() ?? [])
                {
                    if (sl is not JsonObject o) continue;
                    bool empty = o["Empty"] is JsonValue ev && ev.TryGetValue<bool>(out var e2) && e2;
                    _achvSlot.Items.Add(new SlotRow(
                        o["Index"] is JsonValue iv && iv.TryGetValue<int>(out var i) ? i : 0,
                        (o["Name"]?.ToString() ?? "").Trim(), empty,
                        o["Earned"] is JsonValue av && av.TryGetValue<int>(out var a) ? a : 0));
                }
            int chosen = r["slot"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? c : -1;
            foreach (SlotRow row in _achvSlot.Items)
                if (row.Index == chosen) { _achvSlot.SelectedItem = row; break; }
            _achvFilling = false;

            int earned = r["earned"] is JsonValue e3 && e3.TryGetValue<int>(out var en) ? en : 0;
            int total = r["total"] is JsonValue t3 && t3.TryGetValue<int>(out var tt) ? tt : 0;
            var note = r["note"]?.ToString() ?? "";
            _achvHead.Text = $"{earned} of {total} earned" + (note.Length > 0 ? "   —   " + note : "");

            _achv.BeginUpdate();
            _achv.Items.Clear();
            _achvIcons.Images.Clear();
            foreach (var a in r["items"]?.AsArray() ?? [])
            {
                if (a is not JsonObject o) continue;
                bool got = o["Earned"] is JsonValue gv && gv.TryGetValue<bool>(out var g) && g;
                var key = o["name"]?.ToString() ?? "";
                var it = new ListViewItem(got ? "✓" : "")
                {
                    ForeColor = got ? Ink : Dim,
                };
                // ⚠ ONLY REAL ARTWORK. The PC game ships none; `icon` is filled in only when
                // somebody has dropped an image into achievements/, so most runs have no images
                // at all and the row is text — which is why there is no placeholder here.
                var icon = o["icon"]?.ToString();
                if (!string.IsNullOrEmpty(icon) && Decode(icon!) is { } img)
                {
                    _achvIcons.Images.Add(key, img);
                    it.ImageKey = key;
                }
                it.SubItems.Add(o["Title"]?.ToString() ?? "");
                it.SubItems.Add(o["Tier"]?.ToString() ?? "");
                int have = o["Have"] is JsonValue hv && hv.TryGetValue<int>(out var h) ? h : 0;
                int need = o["Need"] is JsonValue nv && nv.TryGetValue<int>(out var n) ? n : 0;
                it.SubItems.Add(need > 1 ? $"{have} / {need}" : got ? "done" : "");
                it.SubItems.Add(o["Desc"]?.ToString() ?? "");
                _achv.Items.Add(it);
            }
            _achv.EndUpdate();
        }
        catch (Exception e)
        {
            _achvFilling = false;
            _achvHead.Text = "Could not read the achievements: " + e.Message;
        }
    }

    sealed record SlotRow(int Index, string Name, bool Empty, int Earned)
    {
        public override string ToString() =>
            Empty ? $"{Index + 1}. empty" : $"{Index + 1}. {Name} — {Earned}";
    }

    /// <summary>A data: URI from the backend, as an Image. Null for anything unreadable.</summary>
    static Image? Decode(string dataUri)
    {
        try
        {
            int comma = dataUri.IndexOf(',');
            if (comma < 0) return null;
            var bytes = Convert.FromBase64String(dataUri[(comma + 1)..]);
            using var ms = new MemoryStream(bytes);
            return Image.FromStream(ms);
        }
        catch { return null; }
    }
}
