namespace MiniNinjas.Launcher;

/// <summary>One byte to flip inside an executable, and the two values it may legitimately hold.</summary>
public readonly record struct BytePatch(int Offset, byte Orig, byte Fixed);

public sealed record FixDef(string Id, string Kind, string Label, string File, BytePatch[] Patches);

/// <summary>
/// The byte patches older launchers wrote INTO ninja.exe, and taking them back out.
/// <para>
/// ⚠ ninja.exe IS NEVER PATCHED ON DISK ANY MORE (2026-12-10). It is signed by Eidos, and one
/// changed byte breaks that signature: Windows' Smart App Control then refuses to start the game at
/// all (the author's laptop: CodeIntegrity 3077, "ninja.exe", with hidfix on). Both fixes live in the
/// in-game add-on now, in memory: hidfix = Console/HidFix.cs (told by overlay_fixes.txt), nullfix =
/// Console/SquadBackPointer.cs + CaptainFix.cs, which are always on. What is left here is for
/// finding what an older launcher wrote and putting the launcher's own copy back as it shipped.
/// </para>
/// <para>
/// ⚠ NEVER A BLIND WRITE. A patch is only applied when the file currently holds the exact expected
/// byte. Anything else means a different build, or someone else's edit, and the file is left alone
/// rather than corrupted.
/// </para>
/// </summary>
public static class Fixes
{
    public static readonly Dictionary<string, FixDef> Defs = new(StringComparer.OrdinalIgnoreCase)
    {
        // The ~2s micro-stutter: the game blocks in its own update loop re-polling input devices.
        // Measured as a ~110 ms LOGIC-phase stall with render at ~0-1 ms, which is why DXVK/Vulkan
        // cannot help — nothing is GPU-bound. At 0x4BC56 the code is `test eax,eax` / `jz +0x12`;
        // flipping that JZ (0x74) to JNZ (0x75) inverts the branch so the device call is skipped.
        // Credit: the offset is from Q4LEX/alexdesander's MIT-licensed Mini-Ninjas-Fix.
        ["hidfix"] = new("hidfix", "patch", "Input polling stutter fix", "ninja.exe",
            [new BytePatch(0x4BC56, 0x74, 0x75)]),

        // Removing an enemy from a level file crashes the load: an AI/owner object registers itself
        // with its actor through a setter that never tests `this`. Same 16 bytes, rewritten with a
        // null check (jecxz is what makes it fit), plus two padding caves for the unchecked READ
        // that patching only the write would have moved the crash into.
        ["nullfix"] = new("nullfix", "patch", "Allow removing enemies from custom levels", "ninja.exe",
        [
            new(0x29E2E0, 0x55, 0x8B), new(0x29E2E1, 0x8B, 0x44), new(0x29E2E2, 0xEC, 0x24),
            new(0x29E2E3, 0x8B, 0x04), new(0x29E2E4, 0x45, 0xE3), new(0x29E2E5, 0x08, 0x06),
            new(0x29E2EC, 0x5D, 0xC2), new(0x29E2ED, 0xC2, 0x04), new(0x29E2EE, 0x04, 0x00),
            new(0x29E2EF, 0x00, 0x90),
            // ⚠ PART 2, IN FULL. The same actor pointer is read unchecked in 0x6f63c0 as well
            // (0x6f63cb `mov ecx,[eax+0x90]`, and again in its loop at 0x6f6406), so patching
            // only the write above just moves the crash one call along — which is exactly what
            // our half-copy of this did. There is no room to test inline, so the load is
            // redirected into two padding caves and the function returns 0 when the actor is
            // gone:
            //   0x6f63c5  jmp 0x6f6422            (was mov eax,[edi+0xD0])
            //   0x6f6422  mov eax,[edi+0xD0] / test eax,eax / jz 0x6f642e / jmp 0x6f63cb
            //   0x6f642e  jmp 0x6f63b5
            //   0x6f63b5  pop edi,esi,ebx / xor eax,eax / ret      (returns 0)
            // Both caves are function padding and every jump is a short rel8.
            new(0x2F63C5, 0x8B, 0xEB), new(0x2F63C6, 0x87, 0x5B),
            new(0x2F63C7, 0xD0, 0x90), new(0x2F63C8, 0x00, 0x90),
            new(0x2F63C9, 0x00, 0x90), new(0x2F63CA, 0x00, 0x90),

            new(0x2F63B5, 0xCC, 0x5F), new(0x2F63B6, 0xCC, 0x5E),
            new(0x2F63B7, 0xCC, 0x5B), new(0x2F63B8, 0xCC, 0x33),
            new(0x2F63B9, 0xCC, 0xC0), new(0x2F63BA, 0xCC, 0xC3),

            new(0x2F6422, 0xCC, 0x8B), new(0x2F6423, 0xCC, 0x87),
            new(0x2F6424, 0xCC, 0xD0), new(0x2F6425, 0xCC, 0x00),
            new(0x2F6426, 0xCC, 0x00), new(0x2F6427, 0xCC, 0x00),
            new(0x2F6428, 0xCC, 0x85), new(0x2F6429, 0xCC, 0xC0),
            new(0x2F642A, 0xCC, 0x74), new(0x2F642B, 0xCC, 0x02),
            new(0x2F642C, 0xCC, 0xEB), new(0x2F642D, 0xCC, 0x9D),
            new(0x2F642E, 0xCC, 0xEB), new(0x2F642F, 0xCC, 0x85),
        ]),
    };

    /// <summary>"on" (all patched), "off" (all original), or null — neither, so do not touch it.</summary>
    public static string? State(string path, BytePatch[] patches)
    {
        try
        {
            using var f = File.OpenRead(path);
            var vals = new byte[patches.Length];
            for (int i = 0; i < patches.Length; i++)
            {
                f.Position = patches[i].Offset;
                int b = f.ReadByte();
                if (b < 0) return null;
                vals[i] = (byte)b;
            }
            if (vals.Zip(patches).All(p => p.First == p.Second.Fixed)) return "on";
            if (vals.Zip(patches).All(p => p.First == p.Second.Orig)) return "off";
            return null;
        }
        catch { return null; }
    }

    /// <summary>SHA-256 of ninja.exe as the game ships it (Steam), signature intact.</summary>
    public const string ShippedExe = "4E290CB301F52AA0F0102C5B38768992A0419B155B458D23E4656826003FB056";

    /// <summary>
    /// Put a ninja.exe an older launcher patched back as it shipped. Returns what it did:
    /// "clean" (nothing of ours in it), "restored", or "unknown" (left alone).
    /// </summary>
    /// <remarks>
    /// Byte by byte, because the patches were sometimes only half written (the author's own copy has just the
    /// NOPs of nullfix's second part). Every byte must be the shipped or the patched value, and the
    /// result must be the shipped exe by SHA-256 -- or, on another build, a set that was cleanly on.
    /// The file keeps its time: GameMirror compares times, and would copy the patched one back.
    /// </remarks>
    public static string Restore(string path)
    {
        byte[] data;
        try { data = File.ReadAllBytes(path); } catch { return "unknown"; }
        int changed = 0;
        foreach (var fx in Defs.Values)
            foreach (var p in fx.Patches)
            {
                if (p.Offset >= data.Length) return "unknown";
                byte b = data[p.Offset];
                if (b == p.Orig) continue;
                if (b != p.Fixed) return "unknown";
                data[p.Offset] = p.Orig;
                changed++;
            }
        if (changed == 0) return "clean";
        bool shipped = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)) == ShippedExe;
        if (!shipped && Defs.Values.Any(fx => State(path, fx.Patches) is null)) return "unknown";
        var tmp = path + ".restoring";
        try
        {
            var time = File.GetLastWriteTimeUtc(path);
            File.WriteAllBytes(tmp, data);
            File.SetLastWriteTimeUtc(tmp, time);
            File.Move(tmp, path, overwrite: true);
            return "restored";
        }
        catch (Exception e)
        {
            try { File.Delete(tmp); } catch { }
            return "still patched, could not be put back: " + e.Message;
        }
    }

    /// <summary>
    /// Every folder a ninja.exe actually runs from.
    /// ⚠ BOTH the real install and the launcher's modded copy. Missing the modded one means a fix
    /// silently does nothing whenever mods are on — which is exactly when the game is launched
    /// from that copy.
    /// </summary>
    public static List<string> TargetDirs(string? gamePath, string moddedGame)
    {
        var dirs = new List<string>();
        foreach (var d in new[] { gamePath, moddedGame })
            if (!string.IsNullOrWhiteSpace(d) && File.Exists(Path.Combine(d!, "ninja.exe")))
                dirs.Add(d!);
        return dirs;
    }
}
