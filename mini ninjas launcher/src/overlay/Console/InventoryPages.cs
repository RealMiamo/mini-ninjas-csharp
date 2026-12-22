using MiniNinjas.Launcher;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// Pages for the item scroll and the recipe scroll (the author 2026-12-22: with Shadow Step, the Flask of Ki and the Flask of Iron
/// Skin the scroll has one item too many). The work is in native/pages.cpp; here: hooking it in, the mouse wheel (from
/// <see cref="InputBlock"/>) and the line that says which page is shown.
/// </summary>
/// <remarks>
/// On whenever one of the launcher's item mods is (<see cref="FlaskItems.AnyMod"/>). The bag stays the game's one page of
/// 8 x 3; the stacks of the other pages wait outside it and are swapped in when the page is turned. Turned by the mouse
/// wheel over a scroll, or PgUp / PgDn (the recipe scroll when the mouse is over it, else the item scroll).
/// </remarks>
internal static class InventoryPages
{
    // the game's functions this uses: 0x60b650 a place in the bag, 0x64fb70 the item scroll's builder, 0x650350 the recipe
    // scroll's; 0x649e00 the inventory screen's mouse, 0x64d9e0 / 0x64eb70 the scrolls drawn (class slots); the rest are
    // called: 0x60b740 into the bag, 0x61cc90 / 0x61ccf0 an item's width / height, 0x64fe30 / 0x6505d0 the scrolls'
    // slot 6, 0x64c6d0 a part's "is the mouse over me"
    static readonly uint[] Hooked = [0x60b650, 0x64fb70, 0x650350];
    static readonly uint[] Needs = [0x649e00, 0x64d9e0, 0x64eb70, 0x60b740, 0x61cc90, 0x61ccf0, 0x64fe30, 0x6505d0, 0x64c6d0,
                                    0x64dc90, 0x64ef20, 0x64f370, 0x64cdd0];     // (the scrolls' slot 10, and the recipe under the mouse: ours copies it)

    static bool _on;

    /// <summary>Once, at the start, after <see cref="FlaskItems.Install"/>.</summary>
    public static void Install()
    {
        if (!FlaskItems.AnyMod) return;
        foreach (uint at in Hooked.Concat(Needs))
            if (!GameExe.AsShipped(at)) { Win32.Log($"pages: the game's code at 0x{at:x} is not the one this is made for: one page only"); return; }
        _on = Native.HookPages([.. Hooked.Select(Mem.Va)]);
        Win32.Log(_on ? "pages: the item scroll and the recipe scroll have pages (mouse wheel over a scroll, or PgUp / PgDn)"
                      : "pages: can't be here (the log says why): one page only");
    }

    static int _from;   // 1 the mouse's state, 2 its events: the game may read both, the first one heard is counted

    /// <summary>
    /// The mouse wheel turned (DirectInput's z, 120 a notch), as <paramref name="from"/> heard it (1 state, 2 events). True:
    /// it turns a page, the game should not see it.
    /// </summary>
    public static bool Wheel(int turned, int from)
    {
        if (!_on || turned == 0) return false;
        if (_from == 0) { _from = from; Win32.Log($"pages: the mouse wheel is heard from its {(from == 1 ? "state" : "events")}"); }
        return Native.PagesWheel(from == _from ? turned : 0);
    }

    /// <summary>Each frame: the page shown, while a scroll with more than one is on the screen.</summary>
    public static void Draw()
    {
        if (!_on || !Native.PagesInfo(out int item, out int items, out int recipe, out int recipes)) return;
        if (items <= 1 && recipes <= 1) return;
        var parts = new List<string>(2);
        if (items > 1) parts.Add($"Items: page {item + 1} of {items}");
        if (recipes > 1) parts.Add($"Recipes: page {recipe + 1} of {recipes}");
        int y = Renderer.ScreenH * 55 / 1000;
        Renderer.Centered(string.Join("     ", parts), y, 0xFFF2E6C8);
        Renderer.Centered("mouse wheel over the scroll, or PgUp / PgDn", y + 34, 0xFFBFB49A);
    }
}
