namespace MiniNinjas.Launcher.Skins;

/// <summary>One thing of a ninja's that can wear a skin: the ninja, the weapon, its holster, the hat, the pack.</summary>
/// <param name="Key">"hiro.body", "hiro.weapon"... -- what the database stores, so it never changes.</param>
/// <param name="Model">Which parts of the ninjas' model (subjects.json, by index) it is.</param>
/// <param name="Slots">The texture slots a mod can paint for it (ModCompiler.SlotTex's names).</param>
/// <param name="Mesh">The mesh target a mod can replace it with (ModExport.MeshTargets), if any.</param>
public sealed record NinjaPart(string Key, string Label, string Kind, int[] Model, string[] Slots, string? Mesh = null);

/// <summary>A playable ninja and what they wear and carry. The first part is the ninja, the second the weapon.</summary>
public sealed record NinjaDef(string Key, string Name, string About, NinjaPart[] Parts);

/// <summary>
/// The six ninjas. ⚠ The model indices are Mod Studio's (PyStudio.Targets, same subjects.json).
/// </summary>
public static class NinjaParts
{
    public static readonly NinjaDef[] All =
    [
        new("hiro", "Hiro", "The young hero", [
            new("hiro.body", "Hiro", "ninja", [0, 1, 2, 3, 8], ["Hiro"]),
            new("hiro.weapon", "Sword", "weapon", [15], ["Sword"], "sword"),
            // (a pick of its own since 2026-12-16: until then a skin for the sword took its holster's along)
            new("hiro.holster", "Holster", "gear", [34], ["Holster"]),
            new("hiro.hat", "Hat", "gear", [10, 11], ["Hat"]),
            new("hiro.pack", "Backpack", "gear", [4, 7], ["Pack"], "pack"),
        ]),
        new("futo", "Futo", "The strong one", [
            new("futo.body", "Futo", "ninja", [17], ["Futo"]),
            new("futo.weapon", "Hammer", "weapon", [24, 25], ["Hammer"], "hammer"),
        ]),
        new("suzume", "Suzume", "The musician", [
            new("suzume.body", "Suzume", "ninja", [18, 29], ["Suzume", "HatSign"]),
            new("suzume.weapon", "Flute", "weapon", [28], ["Blowpipe"], "suzumeweapon"),
        ]),
        new("tora", "Tora", "The little tiger", [
            new("tora.body", "Tora", "ninja", [19, 22], ["Tora"]),
            // the game bakes the claws into his body: they always wear his skin
            new("tora.weapon", "Claws", "weapon", [22], []),
        ]),
        new("kunoichi", "Kunoichi", "The spear fighter", [
            new("kunoichi.body", "Kunoichi", "ninja", [20], ["Kunoichi"]),
            new("kunoichi.weapon", "Spear", "weapon", [30, 31], ["KunoichiSpear", "KunoichiSpearHandle"], "kunoichispear"),
        ]),
        new("shun", "Shun", "The archer", [
            new("shun.body", "Shun", "ninja", [21, 23], ["Shun"]),
            new("shun.weapon", "Bow", "weapon", [32, 33], ["ShunBow", "ShunBow2"], "shunbow"),
        ]),
    ];

    public static readonly NinjaPart[] Parts = [.. All.SelectMany(n => n.Parts)];

    public static NinjaPart? Part(string key) => Parts.FirstOrDefault(p => p.Key == key);
    public static NinjaDef? Ninja(string key) => All.FirstOrDefault(n => n.Key == key);
    public static NinjaDef NinjaOf(string partKey) => All.First(n => partKey.StartsWith(n.Key + ".", StringComparison.Ordinal));

    /// <summary>The part a texture slot or a mesh target belongs to.</summary>
    public static NinjaPart? BySlot(string slot) => Parts.FirstOrDefault(p => p.Slots.Contains(slot));
    public static NinjaPart? ByMesh(string mesh) => Parts.FirstOrDefault(p => p.Mesh == mesh);
}
