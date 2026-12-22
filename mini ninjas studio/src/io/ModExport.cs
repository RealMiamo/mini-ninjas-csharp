using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MiniNinjas.Studio.IO;

/// <summary>An imported model replacing a target's mesh, ready to write (vertices already placed).</summary>
public sealed record MeshExport(string Target, string Source, string ObjText, bool HasUvs, byte[]? TexPng);

/// <summary>A model of the maker's own as a ninja's whole body (<see cref="HiroBody"/>): who wears it, what it was made from, the packed look.</summary>
public sealed record BodyExport(string Who, string Source, byte[] Skin);

/// <summary>A level going into a mod: its source kit (<see cref="LevelMod.Kit"/>) and, when baked and current, the built zip.</summary>
public sealed record LevelExport(string Name, string Code, string Stem, IReadOnlyDictionary<string, byte[]> Kit, string Hash, string? BakedZip);

/// <summary>A new sound for one of the game's (the Audio tab): its game name, the file it was made from, and the .wav (16 bits) that goes in.</summary>
public sealed record SoundExport(string Name, string From, byte[] Wav);

/// <summary>
/// Writes a launcher mod: the Python studio's DECLARATIVE format ("studio-declarative-1") -- mod.json
/// with a <c>changes</c> graph plus assets/meshes/*.obj and assets/textures/*.png. The launcher
/// compiles it into the game's archives at install, so the zip stays a few hundred KB.
/// </summary>
/// <remarks>
/// Mirrors import_studio_mod.save_declarative and the C# core's ModManifest, so either launcher
/// installs it. ⚠ The C# launcher ignores a mesh's <c>layer_tex</c>; the model's own texture is
/// therefore ALSO written as a slot reskin (TARGET_SLOT), which both launchers apply.
/// </remarks>
public static class ModExport
{
    /// <summary>The studio's version, written into every mod ("studio_version", and each level's "made_with").</summary>
    public const string StudioVersion = StudioUpdate.Version;

    /// <summary>Mesh targets the launchers can compile (ModCompiler.CompileMeshes).</summary>
    public static readonly string[] MeshTargets = ["sword", "pack", "hammer", "suzumeweapon", "kunoichispear", "shunbow"];

    /// <summary>Which texture slot a mesh target's own texture lands in (import_studio_mod.TARGET_SLOT).</summary>
    public static readonly Dictionary<string, string> TargetSlot = new()
    {
        ["hiro"] = "Hiro", ["sword"] = "Sword", ["hat"] = "Hat", ["pack"] = "Pack", ["hammer"] = "Hammer",
        ["suzumeweapon"] = "Blowpipe", ["kunoichispear"] = "KunoichiSpear", ["shunbow"] = "ShunBow",
    };

    /// <summary>Slots a launcher knows how to reskin.</summary>
    public static bool SlotSupported(string slot) => MiniNinjas.Mods.ModCompiler.SlotTex.ContainsKey(slot);

    /// <summary>The C# launcher's mods folder beside this studio, if there is one.</summary>
    public static string? FindLauncherMods(string appDir)
    {
        try
        {
            var csharp = Path.GetFullPath(Path.Combine(appDir, ".."));
            foreach (var d in new[]
            {
                Path.Combine(csharp, "mini ninjas launcher", "mods"),
                Path.Combine(csharp, "..", "python", "magic mod launcher", "dev", "mods"),
            })
                if (Directory.Exists(d)) return Path.GetFullPath(d);
            var parent = Path.GetDirectoryName(appDir.TrimEnd(Path.DirectorySeparatorChar));
            if (parent is not null)
                foreach (var d in Directory.EnumerateDirectories(parent, "Mini Ninjas*Launcher*"))
                    if (Directory.Exists(Path.Combine(d, "mods"))) return Path.Combine(d, "mods");
        }
        catch { }
        return null;
    }

    /// <summary>A mod name as a file name: letters, digits, _ and -.</summary>
    public static string FileStem(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim()) sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? "studio_mod" : s;
    }

    /// <summary>Write the zip; returns a one-line summary of what it carries.</summary>
    /// <param name="unmirror">Ninjas drawn non-mirrored (<see cref="MiniNinjas.Mods.Unmirror"/>, by its names: hiro, futo, ...): their
    /// slot's picture, if any, is a sheet (top their left, bottom their right turned over).</param>
    public static string Write(string zipPath, string name, string version, string author, string description,
                               IReadOnlyDictionary<string, byte[]> slotTextures, IReadOnlyList<MeshExport> meshes,
                               IReadOnlyList<LevelExport>? levels = null, (string Name, byte[] Text)? project = null,
                               IReadOnlyList<SoundExport>? sounds = null, IReadOnlyList<BodyExport>? bodies = null,
                               IReadOnlyCollection<string>? unmirror = null)
    {
        levels ??= [];
        sounds ??= [];
        bodies ??= [];
        var textures = new Dictionary<string, byte[]>(slotTextures);
        var what = new List<string>();
        var meshObj = new JsonObject();
        var files = new List<(string Arc, byte[] Data)>();
        foreach (var m in meshes)
        {
            if (!MeshTargets.Contains(m.Target)) throw new InvalidOperationException($"a model can't replace \"{m.Target}\" yet — only {string.Join(", ", MeshTargets)}");
            var objArc = $"assets/meshes/{m.Target}.obj";
            files.Add((objArc, Encoding.UTF8.GetBytes(m.ObjText)));
            string? texArc = null;
            if (m.TexPng is { } png)
            {
                texArc = $"assets/meshes/{m.Target}_tex.png";
                files.Add((texArc, png));
                if (TargetSlot.TryGetValue(m.Target, out var slot)) textures.TryAdd(slot, png);
            }
            meshObj[m.Target] = new JsonObject { ["source"] = m.Source, ["has_uvs"] = m.HasUvs, ["obj"] = objArc, ["layer_tex"] = texArc };
            what.Add($"{m.Target} model ← {m.Source}");
        }
        // A NINJA'S WHOLE BODY: the look, packed as the launcher puts one on (launcher 2.8 and later; an older one says it can't)
        var charObj = new JsonObject();
        foreach (var b in bodies)
        {
            var arc = b.Who == HiroBody.Who ? HiroBody.Arc : $"assets/characters/{b.Who}.skin";
            files.Add((arc, b.Skin));
            charObj[b.Who] = "file:" + arc;
            what.Add($"{char.ToUpperInvariant(b.Who[0])}{b.Who[1..]}'s body ← {b.Source}");
        }
        var texArr = new JsonArray();
        foreach (var (slot, png) in textures.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (!SlotSupported(slot)) continue;
            var arc = $"assets/textures/{slot}.png";
            files.Add((arc, png));
            texArr.Add(new JsonObject { ["slot"] = slot, ["file"] = arc });
        }
        if (texArr.Count > 0) what.Add("reskinned: " + string.Join(", ", texArr.Select(t => t!["slot"]!.ToString())));
        // NON-MIRRORED NINJAS: the launcher cuts their models down the middle to wear a sheet (2.8 and later; ⚠ an older one would put
        // the sheet on the mirrored model, so it is asked for)
        var unArr = new JsonArray();
        foreach (var who in (unmirror ?? []).Where(MiniNinjas.Mods.Unmirror.Slots.ContainsKey).Distinct().Order(StringComparer.Ordinal)) unArr.Add(who);
        if (unArr.Count > 0) what.Add("non-mirrored: " + string.Join(", ", unArr.Select(u => MiniNinjas.Mods.Unmirror.Slots[u!.ToString()])));
        // LEVELS: each as its source (the launcher builds it from the player's game when played),
        // and prebaked as well when the studio's Bake built it from this very source
        var lvArr = new JsonArray();
        var bakedFiles = new List<(string Arc, string Path)>();
        bool sourceOnly = false;   // a level the launcher must build itself: only 2.5 and later can
        foreach (var l in levels)
        {
            foreach (var (n, b) in l.Kit) files.Add(($"{LevelMod.SrcRoot}{l.Stem}/{n}", b));
            bool baked = l.BakedZip is { } bz && File.Exists(bz);
            if (!baked) sourceOnly = true;
            if (baked) bakedFiles.Add(($"levels/{l.Code}/{l.Stem}.zip", l.BakedZip!));
            lvArr.Add(LevelMod.Record(l.Name, l.Code, l.Stem, l.Hash, baked, StudioVersion));
            what.Add($"level '{l.Name}' ({(baked ? "prebaked" : "built by the launcher when played")})");
        }
        // NEW SOUNDS: each as a .wav the launcher puts into the game copy (MiniNinjas.Mods.SoundSwap). Launchers before 2.8 skip them.
        var soundArr = new JsonArray();
        var soundFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snd in sounds.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var title = snd.Name[(snd.Name.LastIndexOf('/') + 1)..];
            if (title.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) title = title[..^4];
            var arc = $"assets/sounds/{FileStem(title)}.wav";
            for (int k = 2; !soundFiles.Add(arc); k++) arc = $"assets/sounds/{FileStem(title)}_{k}.wav";
            files.Add((arc, snd.Wav));
            soundArr.Add(new JsonObject { ["name"] = snd.Name, ["file"] = arc, ["from"] = snd.From });
        }
        if (soundArr.Count > 0) what.Add(soundArr.Count == 1 ? "1 new sound" : $"{soundArr.Count} new sounds");
        if (files.Count == 0 && unArr.Count == 0) throw new InvalidOperationException("nothing to export yet — reskin a texture slot, import a model onto a target, drop a new sound on one in Audio, or make a level first");
        // the project itself rides along, so the mod can be opened in Mod Studio again
        if (project is { } pj && levels.Count > 0) files.Add(($"studio/{FileStem(pj.Name)}.mnstudio", pj.Text));

        var manifest = new JsonObject
        {
            ["name"] = name,
            ["version"] = version,
            ["description"] = description.Length > 0 ? description : "Mod Studio export: " + string.Join("; ", what) + ".",
            ["author"] = author,
            ["studio_version"] = StudioVersion,
            ["min_launcher"] = soundArr.Count > 0 || charObj.Count > 0 || unArr.Count > 0 ? "2.8" : sourceOnly ? "2.5" : levels.Count > 0 ? "2.4" : "1.9",
            ["format"] = "studio-declarative-1",
            ["level_template"] = levels.Count > 0 ? LevelTemplate.RecipeVersion : null,
            ["level_builder"] = levels.Count > 0 ? LevelMod.Builder : null,
            ["generated"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["changes"] = new JsonObject { ["meshes"] = meshObj, ["textures"] = texArr, ["console_script"] = null, ["levels"] = lvArr, ["sounds"] = soundArr, ["characters"] = charObj.Count > 0 ? charObj : null, ["unmirror"] = unArr.Count > 0 ? unArr : null },
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        var tmp = zipPath + ".tmp";
        using (var fs = File.Create(tmp))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string arc, byte[] data)
            {
                var e = zip.CreateEntry(arc, CompressionLevel.Optimal);
                using var s = e.Open(); s.Write(data);
            }
            Add("mod.json", Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
            foreach (var (arc, data) in files) Add(arc, data);
            // a built level is a zip already: stored as it is
            foreach (var (arc, src) in bakedFiles)
            {
                var e = zip.CreateEntry(arc, CompressionLevel.NoCompression);
                using var o = e.Open(); using var i = File.OpenRead(src); i.CopyTo(o);
            }
        }
        File.Move(tmp, zipPath, overwrite: true);
        return string.Join("; ", what);
    }
}
