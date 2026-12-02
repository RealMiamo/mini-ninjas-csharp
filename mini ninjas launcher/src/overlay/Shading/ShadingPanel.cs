using MiniNinjas.Overlay.Console;

namespace MiniNinjas.Overlay.Shading;

/// <summary>
/// The live shading panel: sliders, and presets to save and recall them.
/// </summary>
/// <remarks>
/// The overlay is text-only (ID3DXFont), so every slider is a row of characters that the mouse can
/// click and drag — the same approach the JS console takes, for the same reason.
/// <para>
/// ⚠ THE DEFAULTS ARE SAMPLED VALUES, NOT GUESSES. Each one is what the engine actually had in the
/// register at the draw, so a slider sitting at its default writes nothing at all and the scene is
/// bit-identical to vanilla. Specular spread 100 is a razor-tight highlight, which on low-poly
/// characters snaps facet to facet — that is the "polygon shaped" lighting, and lowering it is the
/// fix.
/// </para>
/// <para>
/// ⚠ A SLIDER AT ITS DEFAULT IS NOT AN OVERRIDE. Writing an override that equals the game's own
/// value still takes the register over and keeps it, so "off" would then do nothing. Defaults
/// therefore CLEAR the override rather than writing it.
/// </para>
/// </remarks>
internal static class ShadingPanel
{
    public sealed class Param
    {
        public string Key = "";          // what the value is stored under (may differ from Name)
        public string Name = "";         // the HLSL constant
        public string Label = "";
        public float Min, Max, Def;
        public bool All4, Scale, Rgb, WOnly, YOnly, Any, World, GlossMask;
        public string? Requires;
        public string Hint = "";
    }

    static Param P(string name, string label, float min, float max, float def, string hint,
                   bool all4 = false, bool scale = false, bool rgb = false, bool wOnly = false,
                   bool yOnly = false, bool any = false, bool world = false, bool gloss = false,
                   string? requires = null, string? key = null) => new()
    {
        Key = key ?? name, Name = name, Label = label, Min = min, Max = max, Def = def,
        All4 = all4, Scale = scale, Rgb = rgb, WOnly = wOnly, YOnly = yOnly, Any = any,
        World = world, GlossMask = gloss, Requires = requires, Hint = hint,
    };

    // ⚠ EVERY COMMENT ON THESE WAS EARNED BY READING THE BYTECODE, not by trusting the name.
    // vReflectionLevel appears in ONE shader of 241 - the one that also declares samplerEnvironment
    // and vBumpScale, i.e. the WATER material - so there is no world-wide reflection knob.
    // v4LightMapColor is the lightmap endpoint of a blend on world shaders, so scaling it is
    // effectively world light intensity. g_vBoneShadowMultiplier scales the shader's FINAL output
    // colour, so despite its name it is character brightness, not a self-shadow control.
    public static readonly Param[] Params =
    [
        P("v4SpecularPower", "Specular spread", 1, 100, 100, "pow() exponent - lower = broader", all4: true),
        P("vSpecularLevel", "Specular level", 0, 4, 2, "highlight brightness"),
        P("fRimLightPower", "Rim spread", 1, 32, 16, "rim pow() exponent"),
        P("fRimLightStrength", "Rim strength", 0, 4, 1, "edge light intensity"),
        P("g_vBoneShadowMultiplier", "Self-shadow", 0, 2, 1, "character brightness / shading depth"),
        P("v4SpecularColor", "Entity reflect", 0, 3, 1, "how strongly characters reflect", scale: true, rgb: true),
        P("vReflectionLevel", "Water reflect", 0, 3, 1, "reflections on water only", scale: true, world: true),
        P("v4DiffuseColor", "World light", 0, 3, 1, "terrain / prop brightness", scale: true, rgb: true, world: true),
        P("ALPHAREF_GLOSS", "Wet look", 0, 255, 0, "gloss over the whole character", gloss: true),
        // ⚠ THIS IS SCENE-WIDE HERE, NOT CHARACTERS-ONLY. The JS console confined every
        // non-world parameter to character draws; this port writes to whatever shader declares the
        // name, so fog reaches the whole scene. Kept deliberately - it is the more useful control -
        // and the label says so rather than claiming "entity".
        P("vFogSettings", "Fog", 0, 3, 1, "fog across the scene", scale: true, yOnly: true, any: true),
        P("v4DiffuseColor", "Glow strength", 0, 4, 1, "bloom/glow feed", scale: true, rgb: true, world: true,
          requires: "vTweenFactor", key: "glowStrength"),
        P("v4LightColor", "Weapon lights", 0, 4, 1, "dynamic light on weapons / rigid props",
          scale: true, rgb: true, world: true, key: "lightWorld"),
        P("v4Opacity", "Foliage alpha", 0, 3, 1, "foliage density; also terrain blend",
          scale: true, wOnly: true, world: true),
        P("v4IlluminationColor", "Emissive", 0, 4, 1, "sword + sheath here; differs per level",
          scale: true, rgb: true, world: true),
    ];

    public static bool Open;
    static readonly Dictionary<string, float> _val = new(StringComparer.Ordinal);
    static readonly Dictionary<string, Dictionary<string, float>> _presets = new(StringComparer.OrdinalIgnoreCase);
    static string? _active;
    static int _sel;                     // which row the keyboard is on
    static int _dragRow = -1;
    static int _hotPreset = -1;
    static bool _wasDown;

    const int PanelX = 60, BarX = 60 + 150, BarCells = 24;
    const int RowH = 22, FirstRowY = 100;
    const int PresetRowH = 18, MaxPresetRows = 8;

    // ⚠ ONE SOURCE FOR THE PRESET LAYOUT. Drawing and clicking both need these rows, and
    // working them out twice is how a list ends up looking right but clicking one row too high.
    static List<string> PresetRows()
    {
        var l = new List<string> { "Default" };
        l.AddRange(PresetNames);
        return [.. l.Take(MaxPresetRows)];
    }

    static int PresetTopY => FirstRowY + Params.Length * RowH + 14 + 20;

    static int PresetRowY(int i) => ListTop + i * PresetRowH;

    static ShadingPanel() => Reset();

    public static void Reset()
    {
        foreach (var p in Params) _val[p.Key] = p.Def;
        _active = "Default";
    }

    public static float Get(string key) => _val.TryGetValue(key, out var v) ? v : 0;

    // ── pushing the sliders into the override table ──────────────────────────────────────────
    public static void Apply()
    {
        foreach (var p in Params)
        {
            float v = Get(p.Key);
            if (p.GlossMask) continue;        // a texture bind, not a constant - see Status()
            // a slider at its default is NOT an override: writing it would take the register over
            if (!Open || MathF.Abs(v - p.Def) < 1e-6f) { ShaderConstants.Clear(p.Key); continue; }
            ShaderConstants.Set(p.Key, new ShaderConstants.Ov
            {
                Name = p.Name, Value = v, Scale = p.Scale, Rgb = p.Rgb, WOnly = p.WOnly,
                YOnly = p.YOnly, Any = p.Any, World = p.World, All4 = p.All4, Requires = p.Requires,
            });
        }
        if (!Open) ShaderConstants.ClearAll();
    }

    public static void SetValue(string key, float v)
    {
        var p = Params.FirstOrDefault(x => x.Key == key);
        if (p is null) return;
        _val[key] = Math.Clamp(v, p.Min, p.Max);
        _active = null;                       // edited away from whatever was selected
        Apply();
    }

    public static void Nudge(int row, int dir)
    {
        if (row < 0 || row >= Params.Length) return;
        var p = Params[row];
        float step = (p.Max - p.Min) / 40f;
        SetValue(p.Key, Get(p.Key) + step * dir);
    }

    // ── presets ──────────────────────────────────────────────────────────────────────────────
    public static IEnumerable<string> PresetNames => _presets.Keys.OrderBy(k => k);

    public static string? Active => _active;

    public static void SaveCurrent(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var o = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var p in Params) o[p.Key] = Get(p.Key);
        _presets[name.Trim()] = o;
        _active = name.Trim();
        Persist();
        Remember();
    }

    public static bool ApplyPreset(string name)
    {
        if (name.Equals("Default", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var p in Params) _val[p.Key] = p.Def;
            _active = "Default";
            Apply();
            Remember();
            return true;
        }
        if (!_presets.TryGetValue(name, out var pr)) return false;
        foreach (var p in Params) _val[p.Key] = ValueFrom(pr, p);
        _active = name;
        Apply();
        Remember();
        return true;
    }

    public static bool Delete(string name)
    {
        if (!_presets.Remove(name)) return false;
        if (_active == name) _active = null;
        Persist();
        Remember();
        return true;
    }

    /// <summary>
    /// Read the presets, the selected one, and whether the panel was left open.
    /// </summary>
    /// <remarks>
    /// ⚠ THREE SEPARATE THINGS, as the JS console stored them. The open state is its OWN key and is
    /// not implied by a preset being selected: shading can be ON with no preset, the sliders simply
    /// sitting at custom values. Collapsing the two loses that state.
    /// <para>
    /// ⚠ LEGACY PRESETS ARE IMPORTED. Older builds kept them in <c>globalUserSaveFile</c> under
    /// <c>entity_presets</c>, so anyone who made presets with the Python console still has them;
    /// they are read in rather than abandoned. That file is also where the active preset and the
    /// open flag live, so this stays compatible both ways.
    /// </para>
    /// </remarks>
    public static void Load()
    {
        // the older text file, for anything saved before presets moved into the shared save file
        foreach (var kv in Store.LoadPresets()) _presets[kv.Key] = kv.Value;

        foreach (var kv in Console.UserSave.Object("entity_presets"))
        {
            if (_presets.ContainsKey(kv.Key)) continue;        // a local one of the same name wins
            var vals = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (var pv in Console.UserSave.ObjectIn(kv.Value))
                if (float.TryParse(pv.Value, System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture, out var f))
                    vals[pv.Key] = f;
            if (vals.Count > 0) _presets[kv.Key] = vals;
        }

        var active = Console.UserSave.Unquote(Console.UserSave.Raw("entity_preset_active") ?? "");
        var wasOpen = Console.UserSave.Bool("shading_on");
        if (wasOpen == true) Open = true;
        if (active.Length > 0 && active != "null" && _presets.ContainsKey(active)) { Open = true; ApplyPreset(active); }
        else if (Open) Apply();

        Win32.Log($"shading: {_presets.Count} preset(s), active={(active.Length > 0 ? active : "-")}, open={Open}");
    }

    /// <summary>
    /// Write the presets into the launcher's own save file.
    /// </summary>
    /// <remarks>
    /// ⚠ THE LAUNCHER HAS TO BE ABLE TO SEE THEM. A preset saved in the panel went only to a text
    /// file beside the GAME (the overlay's own folder), so the Shaders tab had nothing to find and
    /// Refresh showed nothing however many you saved. They now go into `globalUserSaveFile` under
    /// `entity_presets` — the key the Python console used, so presets move both ways and the
    /// launcher already knows the file.
    /// </remarks>
    static void Persist()
    {
        Store.SavePresets(_presets);           // keep the local copy too, it costs nothing

        var sb = new System.Text.StringBuilder("{");
        bool firstP = true;
        foreach (var kv in _presets.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!firstP) sb.Append(',');
            firstP = false;
            sb.Append(' ').Append(Console.UserSave.Quote(kv.Key)).Append(": {");
            bool firstV = true;
            foreach (var v in kv.Value)
            {
                if (!firstV) sb.Append(',');
                firstV = false;
                sb.Append(' ').Append(Console.UserSave.Quote(v.Key)).Append(": ")
                  .Append(Console.UserSave.Fixed(v.Value));
            }
            sb.Append(firstV ? "}" : " }");
        }
        sb.Append(firstP ? "}" : " }");
        Console.UserSave.Set("entity_presets", sb.ToString());
        Console.UserSave.Flush(force: true);   // the launcher may read it at any moment
    }

    static void Remember()
    {
        Console.UserSave.Set("entity_preset_active", _active is null ? "null" : Console.UserSave.Quote(_active));
        Console.UserSave.Set("shading_on", Open ? "true" : "false");
    }

    /// <summary>
    /// Has the user moved a slider away from the selected preset?
    /// </summary>
    /// <remarks>
    /// Compared against the SELECTED PRESET's values, not against the defaults - otherwise every
    /// preset that is not Default reads as edited the moment it is applied.
    /// </remarks>
    /// <summary>
    /// A preset's value for one slider, by its key or failing that its constant name.
    /// </summary>
    /// <remarks>
    /// ⚠ DOWNLOADED AND PYTHON-MADE PRESETS ARE KEYED BY CONSTANT NAME. Verified on a real
    /// GameBanana preset: it stores `v4LightColor`, while the slider that drives it is keyed
    /// `lightWorld` here - two sliders share that constant, so they need distinct keys. Without
    /// this fallback those two sliders silently reverted to their defaults on every imported
    /// preset, which looks like the preset not loading properly.
    /// </remarks>
    static float ValueFrom(Dictionary<string, float> pr, Param p)
    {
        if (pr.TryGetValue(p.Key, out var v)) return v;
        if (pr.TryGetValue(p.Name, out var byName)) return byName;
        return p.Def;
    }

    public static bool Dirty()
    {
        var baseline = _active is not null && _presets.TryGetValue(_active, out var pr) ? pr : null;
        foreach (var p in Params)
        {
            float want = baseline is not null && baseline.TryGetValue(p.Key, out var v) ? v : p.Def;
            if (MathF.Abs(Get(p.Key) - want) > 1e-6f) return true;
        }
        return false;
    }

    /// <summary>A one-line summary of a preset, so the list says what each one actually is.</summary>
    public static string Meta(string name)
    {
        if (!_presets.TryGetValue(name, out var pr))
            return $"spec {Params[0].Def:0}  rim {Params[2].Def:0}";
        float spec = pr.TryGetValue("v4SpecularPower", out var a) ? a : Params[0].Def;
        float rim = pr.TryGetValue("fRimLightPower", out var b) ? b : Params[2].Def;
        return $"spec {spec:0}  rim {rim:0}";
    }


    // ── saving from inside the panel: the action words and the name field ────────────────────

    /// <summary>
    /// The clickable words on the PRESETS row, and where each one is on screen.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PANEL HAS TO BE ABLE TO SAVE ON ITS OWN. Console commands (`shading save <name>`) are
    /// not a substitute: you adjust sliders with the mouse, and having to stop, type a command and
    /// get the name right is why this existed in the JS console. `+ new` and the name field are the
    /// whole point of it.
    /// <para>
    /// ⚠ A WORD THAT CANNOT ACT IS DRAWN DEAD AND IS NOT CLICKABLE. `save` only means anything on a
    /// selected preset you have actually changed; `rename`/`delete` need a selection. Leaving them
    /// live would make the panel look broken when they silently did nothing.
    /// </para>
    /// </remarks>
    sealed class Act
    {
        public string Id = "", Label = "";
        public bool On;
        public int X0, X1, Y0, Y1;
    }

    /// <summary>
    /// The action words with their positions and whether each can act right now.
    /// </summary>
    /// <remarks>
    /// ⚠ COMPUTED, NOT ACCUMULATED WHILE DRAWING. The hit boxes used to be pushed into a shared
    /// list during Draw and read back when a click arrived — but clicks come from the input thread,
    /// so one landing while that list was being rebuilt would simply be lost. A dropped click is
    /// indistinguishable from a broken button. This is a pure function of the current state, so
    /// both sides see the same thing and there is nothing to race.
    /// </remarks>
    static List<Act> ActRects()
    {
        var outv = new List<Act>();
        bool dirty = Dirty();
        int ax = PanelX + 300, hy = PresetTopY - 20;
        int cw = Math.Max(1, Renderer.CharW);
        foreach (var (id, label, on) in new[]
                 {
                     ("new", "+ new", true),
                     ("save", "save", _active is not null && dirty),
                     ("rename", "rename", _active is not null),
                     ("delete", "delete", _active is not null),
                 })
        {
            int w = label.Length * cw;
            outv.Add(new Act
            {
                Id = id, Label = label, On = on,
                X0 = ax - 4, X1 = ax + w + 4, Y0 = hy - 4, Y1 = hy + 16,
            });
            ax += w + 3 * cw;
        }
        return outv;
    }

    /// <summary>Which mode the name field is in: null, "new" or "rename".</summary>
    static string? _entry;
    static string _entryText = "";

    /// <summary>
    /// Is the name field taking keystrokes?
    /// </summary>
    /// <remarks>
    /// ⚠ REQUIRES THE PANEL TO BE OPEN. The console asks this before handling Escape and Enter
    /// at all, so a field left open on a panel that has since been closed would swallow every key
    /// the console gets, with nothing on screen to explain it.
    /// </remarks>
    public static bool EntryOpen => _entry is not null && Open;

    static int EntryY => PresetTopY - 20 + 24;

    /// <summary>
    /// Whether a screen point lies within the panel, so the panel is what is being aimed at.
    /// </summary>
    /// <remarks>
    /// ⚠ "THE PANEL IS OPEN" IS NOT THE SAME AS "THE MOUSE IS ON THE PANEL", and treating them as
    /// the same broke selecting console text outright: the panel RESTORES ITSELF AS OPEN from the
    /// saved state (<c>shading_on</c>, or any active preset), so for anyone who has ever used
    /// shading it is open on every launch — and a guard of the form "if the panel is open, the
    /// mouse is the panel's" then means the console below it can never be dragged over at all.
    /// The panel lives in the upper part of the screen; the console output is the bottom ~40%.
    /// </remarks>
    public static bool Covers(int x, int y)
    {
        if (!Open) return false;
        int bottom = PresetRowY(Math.Min(_presets.Count + 1, MaxPresetRows + 1)) + 24;
        return x >= PanelX - 16 && x <= PanelX + 520
            && y >= FirstRowY - 56 && y <= bottom;
    }

    /// <summary>The list starts lower while the name field is showing, so it is not covered.</summary>
    static int ListTop => PresetTopY + (_entry is not null ? 24 : 0);

    static void Action(string id)
    {
        switch (id)
        {
            case "new":
                _entry = "new"; _entryText = "";
                return;

            case "rename":
                if (_active is null) return;
                _entry = "rename"; _entryText = _active;
                return;

            case "save":
                if (_active is null) return;
                SaveCurrent(_active);
                DevConsole.Log($"saved \"{_active}\"");
                return;

            case "delete":
                if (_active is null) return;
                var gone = _active;
                Delete(gone);
                foreach (var p in Params) _val[p.Key] = p.Def;    // falls back to Default
                _active = "Default";
                Apply();
                DevConsole.Log($"deleted \"{gone}\"");
                return;
        }
    }

    /// <summary>
    /// A keystroke while the name field is open. Returns true when the panel consumed it.
    /// </summary>
    /// <remarks>
    /// ⚠ THE PANEL MUST GET THESE BEFORE THE COMMAND LINE DOES, or typing a preset name types into
    /// the console instead. Enter commits, Escape cancels, backspace deletes - and Escape must not
    /// also close the console, which is why this reports whether it took the key.
    /// </remarks>
    public static bool Key(char ch)
    {
        if (_entry is null) return false;
        if (ch == '\r' || ch == '\n') { Commit(); return true; }
        if (ch == (char)27) { _entry = null; _entryText = ""; return true; }
        if (ch == '\b') { if (_entryText.Length > 0) _entryText = _entryText[..^1]; return true; }
        if (ch >= ' ' && _entryText.Length < 28) _entryText += ch;
        return true;
    }

    static void Commit()
    {
        var nm = _entryText.Trim();
        if (nm.Length == 0) { _entry = null; return; }

        if (_entry == "new")
        {
            if (_presets.ContainsKey(nm))
            { DevConsole.Log($"a preset called \"{nm}\" already exists"); return; }
            SaveCurrent(nm);
        }
        else if (_entry == "rename" && _active is not null)
        {
            if (_presets.ContainsKey(nm))
            { DevConsole.Log($"a preset called \"{nm}\" already exists"); return; }
            if (_presets.TryGetValue(_active, out var vals))
            {
                _presets[nm] = vals;
                _presets.Remove(_active);
                _active = nm;
                Persist();
                Remember();
            }
        }
        _entry = null;
        _entryText = "";
        Apply();
    }

    // ── drawing ──────────────────────────────────────────────────────────────────────────────
    public static void Draw()
    {
        if (!Open) return;
        int y = FirstRowY - 44;
        Renderer.DrawLine("SHADING", PanelX, y, 0xFF8AB4F8);
        Renderer.DrawLine(Status(), PanelX + 90, y, 0xFF9AA0A6);
        y += 22;
        Renderer.DrawLine("↑↓ pick   ←→ adjust   drag the bar   `shading preset <name>`",
                          PanelX, y, 0xFF6B7280);

        for (int i = 0; i < Params.Length; i++)
        {
            var p = Params[i];
            int ry = FirstRowY + i * RowH;
            bool on = i == _sel;
            uint col = on ? 0xFFFFE08A : 0xFFC8C8C8;
            Renderer.DrawLine((on ? "► " : "  ") + p.Label, PanelX, ry, col);

            float t = (p.Max - p.Min) <= 0 ? 0 : (Get(p.Key) - p.Min) / (p.Max - p.Min);
            int fill = Math.Clamp((int)MathF.Round(t * BarCells), 0, BarCells);
            // ⚠ NOT A FULL BLOCK. U+2588 fills the whole character cell, so the bar came out as
            // tall as the text and read as a chunky block rather than a slider. A heavy horizontal
            // rule for the filled part and a light one for the rest gives a thin line, with weight
            // AND colour carrying the contrast instead of height.
            var bar = new string('━', fill) + new string('─', BarCells - fill);
            // a slider sitting at its default is dimmed, so "what have I changed" is visible at a glance
            bool def = MathF.Abs(Get(p.Key) - p.Def) < 1e-6f;
            Renderer.DrawLine(bar, BarX, ry, def ? 0xFF55606A : (on ? 0xFFFFC44D : 0xFF7FB069));
            Renderer.DrawLine(Fmt(Get(p.Key)), BarX + BarCells * Renderer.CharW + 10, ry, col);
            if (p.GlossMask)
                Renderer.DrawLine("(not wired yet)", BarX + BarCells * Renderer.CharW + 70, ry, 0xFF6B7280);
        }

        Renderer.DrawLine("PRESETS", PanelX, PresetTopY - 20, 0xFF8AB4F8);
        var state = _active is null ? "(custom)" : _active + (Dirty() ? "  (edited)" : "");
        Renderer.DrawLine(state, PanelX + 90, PresetTopY - 20, 0xFF9AA0A6);

        foreach (var a in ActRects())
            Renderer.DrawLine(a.Label, a.X0 + 4, a.Y0 + 4,
                              !a.On ? 0xFF4A4A4E : a.Id == "delete" ? 0xFFD98A80 : 0xFFBFC4C9);

        if (_entry is not null)
            Renderer.DrawLine((_entry == "new" ? "new preset: " : "rename to: ") + _entryText + "_",
                              PanelX, EntryY, 0xFFE8E8E8);

        var names = PresetRows();
        for (int i = 0; i < names.Count; i++)
        {
            var n = names[i];
            bool cur = string.Equals(n, _active, StringComparison.OrdinalIgnoreCase);
            bool hot = i == _hotPreset;
            // the marker doubles as the affordance: these rows are clickable
            Renderer.DrawLine((cur ? "● " : "○ ") + n, PanelX + 10, PresetRowY(i),
                              cur ? 0xFFFFE08A : hot ? 0xFFFFFFFF : 0xFFC8C8C8);
            Renderer.DrawLine(Meta(n), PanelX + 180, PresetRowY(i), 0xFF6B7280);
        }
        Renderer.DrawLine(_entry is not null
                ? "type a name   ·   Enter saves   ·   Esc cancels"
                : "click a preset to apply it   ·   + new / save / rename / delete",
            PanelX, PresetRowY(names.Count) + 6, 0xFF6B7280);
    }

    static string Fmt(float v) => MathF.Abs(v - MathF.Round(v)) < 0.005f
        ? ((int)MathF.Round(v)).ToString()
        : v.ToString("0.00");

    public static string Status() =>
        ShaderConstants.Installed
            ? $"{ShaderConstants.Count} override(s), {ShaderConstants.VsTables} VS + {ShaderConstants.PsTables} PS tables, {ShaderConstants.Writes} writes"
            : "NOT HOOKED (load a level first)";

    // ── keyboard and mouse, driven from the console's tick ───────────────────────────────────
    public static void Key(int vk)
    {
        switch (vk)
        {
            case 0x26: _sel = (_sel - 1 + Params.Length) % Params.Length; break;   // up
            case 0x28: _sel = (_sel + 1) % Params.Length; break;                   // down
            case 0x25: Nudge(_sel, -1); break;                                     // left
            case 0x27: Nudge(_sel, +1); break;                                     // right
        }
    }

    /// <summary>
    /// Hit-test the panel: drag a bar, or click a preset. True when the panel took the click.
    /// </summary>
    /// <remarks>
    /// ⚠ A PRESET IS APPLIED ON THE PRESS EDGE, NOT WHILE HELD. This is polled from the frame
    /// tick, so a held button would re-apply the preset every frame - which would also undo any
    /// slider the user then dragged, because applying a preset overwrites all of them. Dragging a
    /// bar is the opposite: it SHOULD track continuously while held.
    /// </remarks>
    public static bool Mouse(int x, int y, bool down)
    {
        if (!Open) { _wasDown = down; return false; }

        bool pressed = down && !_wasDown;
        _wasDown = down;

        int cw = Math.Max(1, Renderer.CharW);
        int barPx = BarCells * cw;

        // hover, so a clickable row looks clickable before it is clicked
        _hotPreset = -1;
        var names = PresetRows();
        for (int i = 0; i < names.Count; i++)
        {
            int ry = PresetRowY(i);
            if (y >= ry - 3 && y <= ry + PresetRowH - 3 && x >= PanelX && x <= PanelX + 260)
            { _hotPreset = i; break; }
        }

        if (!down) { _dragRow = -1; return false; }

        if (pressed)
        {
            // ⚠ THE ACTION WORDS ARE TESTED FIRST. They sit on the PRESETS header row, above the
            // list, and a click there must not fall through to whatever row is nearest.
            foreach (var a in ActRects())
                if (a.On && x >= a.X0 && x <= a.X1 && y >= a.Y0 && y <= a.Y1)
                { Action(a.Id); return true; }
        }

        if (pressed && _hotPreset >= 0)
        {
            ApplyPreset(names[_hotPreset]);
            return true;
        }

        if (pressed)
        {
            for (int i = 0; i < Params.Length; i++)
            {
                int ry = FirstRowY + i * RowH;
                if (y < ry - 4 || y > ry + RowH - 4) continue;
                if (x < BarX - 4 || x > BarX + barPx + 4) continue;
                _dragRow = i;
                _sel = i;
                break;
            }
        }
        if (_dragRow < 0) return false;

        var p = Params[_dragRow];
        float t = Math.Clamp((x - BarX) / (float)barPx, 0f, 1f);
        SetValue(p.Key, p.Min + t * (p.Max - p.Min));
        return true;
    }
}
