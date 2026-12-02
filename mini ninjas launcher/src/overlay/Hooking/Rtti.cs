namespace MiniNinjas.Overlay.Hooking;

/// <summary>
/// The class name behind a vtable, from the compiler's own RTTI.
/// </summary>
/// <remarks>
/// ⚠ THE CLASS IS READ, NOT GUESSED. The engine has 321 types and a body can be any of several
/// character classes — filtering for the one class somebody wrote down found nothing at all once a
/// tengu was the body ("actors 0"). Naming whatever passes by costs one lookup per distinct vtable.
/// <para>
/// The walk, for MSVC on x86:
/// </para>
/// <code>
///   vtable - 4      -> the complete object locator
///   locator + 0x0C  -> the TypeDescriptor
///   descriptor + 8  -> the decorated name, ".?AVZFFActor@@", NUL-terminated
/// </code>
/// <para>
/// ⚠ EVERY READ GOES THROUGH <see cref="Mem.Readable"/>. A vtable that is not really a vtable
/// leads this walk into arbitrary addresses, and a raw dereference of one of those raises an
/// AccessViolationException that .NET cannot catch — the process simply goes. Nothing here is hot
/// enough for that caution to cost anything.
/// </para>
/// </remarks>
internal static unsafe class Rtti
{
    static readonly Dictionary<uint, string> _cache = [];

    /// <summary>The class name for a vtable, or an empty string when it cannot be read.</summary>
    public static string Name(uint vtable)
    {
        if (_cache.TryGetValue(vtable, out var hit)) return hit;
        var nm = Read(vtable);
        _cache[vtable] = nm;
        return nm;
    }

    static string Read(uint vtable)
    {
        try
        {
            var vt = (IntPtr)vtable;
            if (!Plausible(vt) || !Mem.Readable(vt - 4, 4)) return "";

            var locator = (IntPtr)(*(uint*)(vt - 4));
            if (!Plausible(locator) || !Mem.Readable(locator + 0x0c, 4)) return "";

            var desc = (IntPtr)(*(uint*)(locator + 0x0c));
            if (!Plausible(desc) || !Mem.Readable(desc + 8, 4)) return "";

            var at = desc + 8;
            if (!Mem.Readable(at, 64)) return "";
            var p = (byte*)at;
            int n = 0;
            while (n < 63 && p[n] != 0) n++;
            if (n == 0) return "";

            var raw = new string((sbyte*)p, 0, n);

            // ".?AVZFFActor@@" -> "ZFFActor": the decoration is noise for every use of this.
            int i = raw.IndexOf("AV", StringComparison.Ordinal);
            if (i >= 0) raw = raw[(i + 2)..];
            int j = raw.IndexOf('@');
            if (j > 0) raw = raw[..j];
            return raw;
        }
        catch { return ""; }
    }

    static bool Plausible(IntPtr p) => (nint)p > 0x10000 && (nint)p < 0x7ff00000;
}
