namespace MiniNinjas.Studio.Domain;

/// <summary>
/// One open Mod Studio project — and the only place mutable editing state lives.
/// </summary>
/// <remarks>
/// ⚠ THIS CLASS EXISTS TO MAKE "OPEN A DIFFERENT MOD" SAFE. In the Python studio the editor's
/// state sat in module-level globals, so opening a second mod layered onto whatever the first had
/// left behind: placements from the previous level, a stale terrain, a selection pointing at an
/// object that no longer existed. Those were reported as unrelated bugs; they were one bug.
/// <para>
/// So: opening a project CONSTRUCTS a new instance and the old one is dropped whole.
/// <see cref="Open"/> never mutates an existing project, and there is deliberately no
/// <c>Reset()</c> — a reset method is the design that causes this, because every field added later
/// is one more somebody can forget to clear, and forgetting is invisible until two mods are mixed.
/// If a field cannot be rebuilt by the constructor it does not belong here.
/// </para>
/// <para>
/// ⚠ READ-ONLY CACHES ARE NOT STATE. The asset library (what the GAME contains) is the same for
/// every project and expensive to build, so it is held outside and passed in. The test is whether
/// editing could change it: if it can, it belongs to the project; if it cannot, it does not.
/// </para>
/// </remarks>
public sealed class StudioProject
{
    /// <summary>Where this project was opened from, or null for one that has never been saved.</summary>
    public string? Path { get; private init; }

    /// <summary>Display name — the file's own name, or "Untitled".</summary>
    public string Name { get; private init; } = "Untitled";

    /// <summary>The levels this project defines. Empty is valid: a new project has none yet.</summary>
    public List<Level> Levels { get; } = [];

    /// <summary>True once anything has been edited since the last save.</summary>
    public bool Dirty { get; private set; }

    StudioProject() { }

    /// <summary>A project with nothing in it.</summary>
    public static StudioProject New() => new();

    /// <summary>
    /// Open a <c>.mnstudio</c> project.
    /// </summary>
    /// <remarks>
    /// Returns a NEW project; it never adds to the caller's. The caller replaces its reference,
    /// which is what guarantees nothing survives from the last one.
    /// </remarks>
    public static StudioProject Open(string path, string text)
    {
        var p = new StudioProject
        {
            Path = path,
            Name = System.IO.Path.GetFileNameWithoutExtension(path),
        };
        // Phase 1 keeps no level data yet; the reader lands with the terrain work in phase 3, and
        // arrives as `p.Levels.Add(...)` here rather than as mutation from somewhere else.
        _ = text;
        return p;
    }

    public void MarkDirty() => Dirty = true;

    public void MarkSaved() => Dirty = false;
}

/// <summary>One level in a project: its terrain, what is placed on it, and how far it reaches.</summary>
/// <remarks>
/// A placeholder in phase 1 — it exists now so the ownership chain (project → level → contents) is
/// in place from the start rather than retrofitted around globals later.
/// </remarks>
public sealed class Level
{
    /// <summary>The four-character scene code the game knows it by, e.g. <c>S12</c>.</summary>
    public string Code { get; init; } = "";

    /// <summary>The name shown in the game's menu and in the studio.</summary>
    public string Name { get; init; } = "";
}
