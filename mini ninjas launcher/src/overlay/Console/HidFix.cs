using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>
/// The "input polling stutter fix", in memory: the ~110 ms freeze every ~2 seconds.
/// </summary>
/// <remarks>
/// The game stalls its update loop re-polling input devices. At 0x44BC54 it is
/// <c>test eax,eax / jz +0x12</c>; turning the JZ into a JNZ skips the device call. (Credit: the
/// place is from Q4LEX/alexdesander's MIT-licensed Mini-Ninjas-Fix.)
/// <para>
/// ⚠ IT USED TO BE WRITTEN INTO ninja.exe BY THE LAUNCHER, which breaks the exe's Eidos signature:
/// Windows' Smart App Control then will not start the game (the author's laptop, 2026-12-09). In memory the
/// file stays as it shipped. The launcher says whether it is on in overlay_fixes.txt.
/// </para>
/// </remarks>
internal static unsafe class HidFix
{
    const uint AT = 0x44BC54;

    public static void Install()
    {
        try
        {
            var list = Path.Combine(AppContext.BaseDirectory, "overlay_fixes.txt");
            if (!File.Exists(list) || !File.ReadAllLines(list).Any(l => l.Trim() == "hidfix")) return;
            var at = Mem.Va(AT);
            if (!Mem.Readable(at, 4)) { Win32.Log("input polling fix: 0x44bc54 is not readable, skipped"); return; }
            var p = (byte*)at;
            if (p[0] != 0x85 || p[1] != 0xC0 || p[3] != 0x12 || p[2] is not (0x74 or 0x75))
            {
                Win32.Log($"input polling fix: 0x44bc54 is not what it was ({p[0]:x2} {p[1]:x2} {p[2]:x2} {p[3]:x2}) — NOT patching");
                return;
            }
            if (p[2] == 0x75) { Win32.Log("input polling fix: already in this ninja.exe"); return; }
            bool ok = Mem.Patch(at, 4, () => p[2] = 0x75);
            Win32.Log(ok ? "input polling fix: on" : "input polling fix: the write was refused");
        }
        catch (Exception e) { Win32.Log("input polling fix: " + e.Message); }
    }
}
