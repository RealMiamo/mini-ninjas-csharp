using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Launcher;

/// <summary>
/// Builds the levels a mod ships as Mod Studio SOURCE, when the mod is played: Mod Studio's own level
/// builder (its io/ folder is compiled into this launcher), from the player's own game.
/// </summary>
/// <remarks>
/// (the author 2026-12-06: "can we make exported mod levels keep the modstudio file then have the mod
/// launcher bake them when trying too play".) The result is cached with the rest of the mod's compile
/// (CompileCache), so a level is built once per mod version, not per launch. The template it starts
/// from is made from the game's C02 once and kept in <c>cache/level template</c>.
/// </remarks>
public sealed class StudioLevelBaker(string templateDir) : ILevelBaker
{
    public int Version => LevelMod.Stamp;

    public byte[] Bake(ModPackage mod, string source, string code, string stem, string gameRoot, Action<string>? log)
    {
        var kit = LevelMod.KitFrom(mod.Entries, mod.Read, source);
        if (kit.Count == 0) throw new InvalidOperationException($"{mod.Id}: the level \"{stem}\" names a source ({source}) the mod does not have");
        var tmp = Path.Combine(Path.GetTempPath(), $"mn_level_{Guid.NewGuid():N}.zip");
        try
        {
            List<string> steps;
            try { steps = LevelMod.Bake(kit, gameRoot, templateDir, code, stem, tmp, s => log?.Invoke($"  {mod.Id}: {s}")); }
            catch (Exception e) { throw new InvalidOperationException($"{mod.Id}: the level \"{stem}\" could not be built — {e.Message}", e); }
            foreach (var s in steps.Where(s => s.Contains('⚠'))) log?.Invoke($"  {mod.Id}: {stem}: {s.Trim()}");
            return File.ReadAllBytes(tmp);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }
}
