using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Platform.Storage;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Importing the PYTHON studio's projects (.mnstudio) into the Level Editor.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "i also need to be able to import mod files from the python filetype".)
/// Each scene of the project becomes one C# level, <c>levels/&lt;project&gt;-&lt;scene&gt;.level.json</c>:
/// its props are placed exactly as the Python editor draws them (world = matrix · vertex + origin,
/// the matrix row-major for column vectors), its terrain heightfield and spawn are carried along
/// (shown, not yet editable). The project file itself is only read, never changed.
/// </remarks>
public partial class StudioWindow
{
    Dictionary<string, Matrix4x4?>? _entityBasis;

    /// <summary>A named prop's shipped facing (its asset.json basis), as a System.Numerics matrix.</summary>
    Matrix4x4? EntityBasis(string id)
    {
        if (_entityBasis is null)
        {
            _entityBasis = [];
            foreach (var n in Call(_api.entities())["items"] as JsonArray ?? [])
                if (n is JsonObject o)
                    _entityBasis[Str(o, "id")] = o["basis"] is JsonArray b && b.Count == 9
                        ? Placed.FromColumnMajor([.. b.Select(x => (float)(x?.GetValue<double>() ?? 0))]) : null;
        }
        return _entityBasis.TryGetValue(id, out var m) ? m : null;
    }

    static (float[] Positions, int[] Indices)? PyTerrainMesh(JsonObject t) => PyStudio.Terrain(t);

    static string Safe(string s)
    {
        var chars = s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        var r = new string(chars).Trim('_');
        return r.Length == 0 ? "level" : r;
    }
}
