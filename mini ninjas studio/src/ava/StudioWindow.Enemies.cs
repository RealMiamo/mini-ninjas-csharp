using System.Text.Json.Nodes;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// The palette's Enemies, and its props as the WHOLE catalogue (the library first, then every other
/// prop of every level, imported the moment it is picked).
/// </summary>
/// <remarks>
/// (the author 2026-12-02: "just add samurai properly into enemies tab and all tab … we are missing the
/// different textured versions of assets".) An enemy row places the kind's body in the editor and is
/// built as one of the template's own dormant samurai (<see cref="Enemies"/>). Character bodies are no
/// longer offered as props: they crashed the game as scenery and are enemies now.
/// </remarks>
public partial class StudioWindow
{
    const int EnemyBase = -3000;

    HashSet<string>? _charIds;
    readonly Dictionary<string, string?> _enemyBody = [];

    /// <summary>The library's props (no character bodies), then every catalogue prop not in it (no helper geometry, no characters).</summary>
    List<JsonObject> NamedProps()
    {
        var lib = (Call(_api.entities())["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        _charIds ??= lib.Select(o => Str(o, "id")).Where(IsCharacterAsset).ToHashSet();
        var outl = lib.Where(o => !_charIds.Contains(Str(o, "id"))).ToList();
        var have = lib.Select(o => Str(o, "id")).ToHashSet();
        try
        {
            var rows = _api.CatalogueRows();
            var byId = rows.ToDictionary(e => e.Id);
            foreach (var o in outl) if (byId.TryGetValue(Str(o, "id"), out var h)) { o["hit"] = h.Hit; o["name"] = h.Label; }
            foreach (var e in rows)
            {
                if (have.Contains(e.Id) || e.ModelOnly) continue;                  // (a model the builder can't place: Model Studio's alone)
                // every asset is listed; engine shapes and characters are flagged, shown only in All assets
                bool helper = e.Helper.Length > 0 || Catalogue.IsHelper(e), character = e.Character || Catalogue.IsCharacter(e);
                outl.Add(new JsonObject
                {
                    ["id"] = e.Id, ["name"] = e.Label, ["tris"] = e.Tris, ["cat"] = true, ["hit"] = e.Hit,
                    ["helper"] = helper ? (e.Helper.Length > 0 ? e.Helper : "engine helper") : null, ["character"] = character ? true : null,
                    ["q"] = (e.Label + " " + e.Name + " " + string.Join(' ', e.Materials) + " " + string.Join(' ', e.Levels.Keys)).ToLowerInvariant(),
                });
            }
        }
        catch (Exception ex) { App.Log("catalogue", ex); }
        // the library's own first (what has been used), then the catalogue, each by name
        return [.. outl.OrderBy(o => o["cat"] is null ? 0 : 1).ThenBy(o => Str(o, "name"), StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A catalogue prop brought into the library (off the UI thread) before it is shown or placed.</summary>
    async Task<bool> EnsureImported(JsonObject pe)
    {
        if (pe["cat"] is null) return true;
        var id = Str(pe, "id");
        if (Directory.Exists(Path.Combine(Api.AppDir, "game assets", "entities", id)) && File.Exists(Path.Combine(Api.AppDir, "game assets", "entities", id, "mesh.obj")))
        { pe.Remove("cat"); return true; }
        Status(viewer: "importing…");
        _palPreviewLab.Text = Str(pe, "name") + " — bringing it in from the game…";
        try { await Task.Run(() => _api.ImportCatalogue(id)); }
        catch (Exception e) { Toast("could not bring that prop in: " + e.Message); App.Log("catalogue import", e); Status(viewer: "ready"); return false; }
        pe.Remove("cat");
        _entityBasis = null;                                  // its facing is known now
        Status(viewer: "ready");
        return true;
    }

    /// <summary>The library body an enemy kind is drawn with (imported from the catalogue when the library lacks it).</summary>
    string? EnemyBody(string kind)
    {
        if (_enemyBody.TryGetValue(kind, out var id)) return id;
        var assets = Path.Combine(Api.AppDir, "game assets");
        if (!Enemies.BodyMaterial.TryGetValue(kind, out var mat)) return _enemyBody[kind] = null;
        // by the material its body wears: red, bow and spear samurai share the sword samurai's body
        id = (Call(_api.entities())["items"] as JsonArray ?? []).OfType<JsonObject>().Select(o => Str(o, "id"))
            .FirstOrDefault(x => Wears(assets, x, mat));
        // the catalogue's material names have no folder: compared both ways; the biggest body wins
        id ??= _api.CatalogueRows().Where(e => e.Materials.Any(m => Catalogue.SameMaterial(m, mat)))
                   .OrderByDescending(e => e.Tris).FirstOrDefault()?.Id;
        return _enemyBody[kind] = id;
    }

    /// <summary>
    /// An enemy kind as the editor draws it (level_editor.enemy_mesh_parts): its body's pieces in ITS
    /// skin only, plus the glowing eyes that are the face on these masks, LOD twins dropped -- the body
    /// asset carries every skin of the mesh at once (sword and red, blue and red captain) and drawn
    /// whole they sat on top of each other (the author 2026-12-03: "the samurais need their own model").
    /// </summary>
    List<MeshPart>? EnemyParts(string kind, string? body)
    {
        var spec = Enemies.Kinds.FirstOrDefault(k => k.Key == kind);
        body ??= EnemyBody(kind);
        if (spec is null || body is null) return null;
        var parts = _api.EntityParts(body);
        if (parts is null) return null;
        var mats = new Dictionary<int, string>();
        try
        {
            if (JsonNode.Parse(PyStudio.JsonText(Path.Combine(Api.AppDir, "game assets", "entities", body, "asset.json")))?["parts"] is JsonArray ps)
                foreach (var p in ps.OfType<JsonObject>()) mats[p["index"]?.GetValue<int>() ?? mats.Count] = p["material_name"]?.ToString() ?? "";
        }
        catch { }
        // EXACT: the passes of the kind's mesh variant (desc word 3 = 0xVVLL0003, the byte the actor's
        // MeshVariantId picks), at the nearest level of detail -- sword 1, archer 2 (red back-flag),
        // spear 3 (blue flag), red 5; captain blue 1, red 2
        if (_api.PartWords3(body) is { } w3)
        {
            int variant = spec.Variant ?? 1;
            var mine = Enumerable.Range(0, w3.Length).Where(i => (w3[i] >> 24) == variant).ToList();
            if (mine.Count > 0)
            {
                uint lod = mine.Min(i => (w3[i] >> 16) & 0xFF);
                var pick = mine.Where(i => ((w3[i] >> 16) & 0xFF) == lod).ToHashSet();
                // not the blob shadow nor the hit flash: the game draws those only on the ground / when struck
                var names = new Dictionary<int, string>();
                try
                {
                    if (JsonNode.Parse(PyStudio.JsonText(Path.Combine(Api.AppDir, "game assets", "entities", body, "asset.json")))?["parts"] is JsonArray pj)
                        foreach (var p in pj.OfType<JsonObject>()) names[p["index"]?.GetValue<int>() ?? names.Count] = p["material_name"]?.ToString() ?? "";
                }
                catch { }
                pick.RemoveWhere(i => names.TryGetValue(i, out var n) && (n.Contains("Shadow", StringComparison.OrdinalIgnoreCase) || n.Contains("HitGlow", StringComparison.OrdinalIgnoreCase)));
                var exact = parts.Where(p => p.Group.StartsWith("part") && int.TryParse(p.Group[4..], out int pi) && pick.Contains(pi)).ToList();
                if (exact.Count > 0) return exact;
            }
        }
        string[] keep = [spec.Skin, "Samurai_Eyes_Glow"];
        var seen = new HashSet<(string, int)>();
        var outl = new List<MeshPart>();
        foreach (var p in parts)
        {
            int idx = p.Group.StartsWith("part") && int.TryParse(p.Group[4..], out int pn) ? pn : -1;
            var mat = mats.GetValueOrDefault(idx, "");
            var shortName = mat.Split('/')[^1];
            if (!keep.Contains(shortName)) continue;
            if (!seen.Add((shortName, p.Pos.Length))) continue;      // a LOD twin of a piece already in
            outl.Add(p);
        }
        return outl.Count > 0 ? outl : parts;
    }

    static bool Wears(string assets, string id, string mat)
    {
        try
        {
            return JsonNode.Parse(PyStudio.JsonText(Path.Combine(assets, "entities", id, "asset.json")))?["parts"] is JsonArray ps
                && ps.OfType<JsonObject>().Any(p => (p["material_name"]?.ToString() ?? "").EndsWith("/" + mat, StringComparison.Ordinal));
        }
        catch { return false; }
    }

    /// <summary>The enemy rows (codes EnemyBase - k), in the Enemies and All tabs.</summary>
    void AddEnemyRows(List<string> rows, string q)
    {
        if (_palCat is not ("enemies" or "all")) return;
        for (int k = 0; k < Enemies.Kinds.Length; k++)
        {
            var kind = Enemies.Kinds[k];
            if (q.Length > 0 && !kind.Label.Contains(q, StringComparison.OrdinalIgnoreCase) && !"enemy samurai".Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            _palShown.Add(EnemyBase - k);
            rows.Add(kind.Label);
        }
    }

    async Task StartPlacingEnemy(Enemies.KindSpec kind)
    {
        var body = EnemyBody(kind.Key);
        if (body is null) { Toast($"No body for {kind.Label} in the library or the catalogue — set the game folder in Settings and let the asset catalogue build."); return; }
        if (!Directory.Exists(Path.Combine(Api.AppDir, "game assets", "entities", body)))
        {
            Status(viewer: "importing…");
            try { await Task.Run(() => _api.ImportCatalogue(body)); _entityBasis = null; }
            catch (Exception e) { Toast("could not bring the samurai in: " + e.Message); Status(viewer: "ready"); return; }
        }
        string key = "enemy:" + kind.Key;
        _ = ShowPreview(key, kind.Label, () => LoadParts(_palPreview, key, () => EnemyParts(kind.Key, body)));
        _palPreviewLab.Text = kind.Label + " — an enemy: one of the level's own samurai, standing where you put him";
        if (_levelName is null) { Toast("Start or open a level first."); return; }
        if (_tool != "select") SetTool("select");
        _placingSpawn = false;
        Status(viewer: "loading…");
        var ei = await LoadParts(_lView, key, () => EnemyParts(kind.Key, body));
        Status(viewer: "ready");
        if (ei is null) { Toast("the samurai could not be read"); return; }
        _ghost = new LevelItem { Entity = body, Enemy = kind.Key, P = new Placed { Key = key, Label = kind.Label, Ghost = true, AssetBasis = EntityBasis(body) } };
        Status(right: $"placing {kind.Label} — click the ground · Esc stops");
        Redraw();
        _lView.Focus();
    }
}
