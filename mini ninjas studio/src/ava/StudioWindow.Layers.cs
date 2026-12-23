using System.Globalization;
using System.Numerics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

/// <summary>
/// Imported models on a target -- the Python studio's LAYERS. An .obj lands on the active target as
/// a candidate replacement: moved, turned and scaled with the fields, fitted to the target, given its
/// own texture, and shipped by Mod Builder as a mesh swap.
/// </summary>
/// <remarks>
/// (the author 2026-11-30: "continue getting more features".) The maths is mod_studio.html's, so a model
/// placed here exports exactly as it would from there:
/// <list type="bullet">
/// <item>world = Rz·Rx·Ry·(v − pivot)·scale + offset (worldVerts / layerModel)</item>
/// <item>"Fit": height-fit standing on the target; long thin targets fit the longest axis instead</item>
/// <item>"Orient" (blades): a full PCA frame, long→X, thin→Y, mid→Z, baked into the vertices</item>
/// <item>⚠ UVs are kept as the file has them (OBJ: origin bottom-left) and flipped only for display
/// -- the export writes them back untouched, as Python's does</item>
/// </list>
/// </remarks>
public partial class StudioWindow
{
    sealed class Layer
    {
        public string Id = "", Name = "", Target = "";
        public float[] Pos = [];          // as imported (or as oriented)
        public int[] Idx = [];
        public float[]? Uv;               // as in the file
        public byte[]? TexPng;
        public Vector3 Off, Rot, Pivot;   // Rot in degrees
        public float Scale = 1f;
        public bool Visible = true;
        /// <summary>Its own bones (four of HIS a point, with weights): an FBX made on his skeleton. Null: it takes his body's.</summary>
        public int[]? Bones;
        public float[]? Weights;
        /// <summary>As his body (a body target): his backpack stays on; the cloth ribbon on his head stays on.</summary>
        public bool KeepPack = true, Ribbon;
        /// <summary>Changed since the Animation tab last put it on him.</summary>
        public int Stamp;
        /// <summary>
        /// The skeleton it moves with (a body target): "hiro" his (it stays where it is put and follows his nearest parts),
        /// "own" its own bones fitted onto his, "auto" one generated for it (<see cref="AutoRig"/>).
        /// </summary>
        public string Rig = "hiro";
        /// <summary>Where its own skeleton has each of his bones (x, y, z each, as <see cref="Pos"/> is; NaN: none), from its FBX.</summary>
        public float[]? Joints;
        /// <summary>The last skeleton put in it and the last fitting onto him, with what they were made from.</summary>
        public Cached<BodyRig>? Skel;
        public Cached<BodyFit>? Fitted;
        public bool CanOwn => Bones is not null && Joints is not null;

        /// <summary>Rz·Rx·Ry about the pivot, scaled, then offset -- as a row-vector matrix.</summary>
        public Matrix4x4 Matrix()
        {
            const float d = MathF.PI / 180f;
            return Matrix4x4.CreateTranslation(-Pivot) * Matrix4x4.CreateRotationY(Rot.Y * d) * Matrix4x4.CreateRotationX(Rot.X * d)
                   * Matrix4x4.CreateRotationZ(Rot.Z * d) * Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateTranslation(Off);
        }
    }

    readonly List<Layer> _mLayers = [];
    Layer? _selLayer;
    /// <summary>The eye on a target's base row, once clicked (not clicked: shown, except a body with a model of hers on it -- that model IS his body in the game).</summary>
    readonly Dictionary<string, bool> _baseShown = [];
    bool BaseVisible(string k) => _baseShown.TryGetValue(k, out var v) ? v : !(HiroBody.IsBody(k) && _mLayers.Any(l => l.Target == k && l.Visible));
    int _layerSeq;

    /// <summary>Targets whose reference is a long blade lying along +X (they fit and orient by length).</summary>
    static readonly HashSet<string> BladeTargets = ["sword", "suzumeweapon", "kunoichispear"];

    static string LayerKey(Layer l) => "layer:" + l.Id;

    /// <summary>The target and its visible layers in the view (framed when asked).</summary>
    void ShowTargetScene(SceneView.MeshInfo? frameOn = null)
    {
        if (_target is not { } k) return;
        var items = new List<Placed>();
        if (BaseVisible(k) && _mView.Info(TargetKey(k)) is { } bi) items.Add(new Placed { Key = TargetKey(k), Pos = bi.Pivot });
        foreach (var l in _mLayers.Where(l => l.Target == k && l.Visible))
        {
            var p = new Placed { Key = LayerKey(l), Basis = l.Matrix() };
            items.Add(p);
        }
        // no selection tint: it would hide the model's texture (the panel shows which one is picked)
        _mView.SetItems(items, null);
        if (frameOn is not null) _mView.FrameBounds(frameOn.Min, frameOn.Max);
        ShowTargetBones();
    }

    int _boneTicket;

    /// <summary>The skeleton Model Studio shows: the one generated for (or its own of) the picked body model, else the target's.</summary>
    void ShowTargetBones()
    {
        if (_target is not { } k || _mBones is null) return;
        float size = _mView.Info(TargetKey(k)) is { } info ? BoneSize(info) : 100;
        int ticket = ++_boneTicket;
        if (_selLayer is { } l && l.Target == k && l.Visible && HiroBody.IsBody(k) && l.Rig != "hiro") { _ = ShowBodyBones(l, ticket, size); return; }
        _mBones.Set(_targetBones.GetValueOrDefault(k, []), size);
    }

    async Task ShowBodyBones(Layer l, int ticket, float size)
    {
        try
        {
            if (HiroBody.Of(l.Target) is not { } n || await HimOf(n) is not { } him) return;
            var rig = await Task.Run(() => SkelOf(l, him));
            if (ticket != _boneTicket || _target is not { } k) return;
            _mBones!.Set(rig.Joints is { } j ? BonesAt(him, j) : _targetBones.GetValueOrDefault(k, []), size);
        }
        catch (Exception e) { App.Log("body bones", e); }
    }

    /// <summary>His skeleton with its joints where they are in the model (his own place, moved as its nearest one, for a bone it has none of).</summary>
    static MiniNinjas.Mods.CharBone[] BonesAt(AutoRig.Him him, Vector3[] joints)
    {
        int nb = him.Bones.Length, pelvis = AutoRig.Bone(him.Bones, "PELVIS");
        var shift = pelvis >= 0 && pelvis < joints.Length && !float.IsNaN(joints[pelvis].X) ? joints[pelvis] - him.J[pelvis] : Vector3.Zero;
        var at = new Vector3?[nb];
        Vector3 Get(int b, int guard)
        {
            if (at[b] is { } v) return v;
            int p = him.Bones[b].Parent;
            v = b < joints.Length && !float.IsNaN(joints[b].X) ? joints[b]
              : p >= 0 && p < nb && guard < 64 ? Get(p, guard + 1) + (him.J[b] - him.J[p]) : him.J[b] + shift;
            at[b] = v;
            return v;
        }
        var outp = new MiniNinjas.Mods.CharBone[nb];
        for (int b = 0; b < nb; b++)
        {
            var w = him.Bones[b].World; w.Translation = Get(b, 0);
            outp[b] = him.Bones[b] with { World = w };
        }
        return outp;
    }

    /// <summary>The layer's mesh in the view: UVs flipped for display only, its texture if it has one.</summary>
    void UploadLayer(Layer l)
    {
        float[]? uv = null;
        if (l.Uv is { } u) { uv = (float[])u.Clone(); for (int i = 1; i < uv.Length; i += 2) uv[i] = 1f - uv[i]; }
        var tex = l.Uv is null ? null : DecodePng(l.TexPng);
        _mView.AddParts(LayerKey(l), [new SceneView.Part("layer", l.Pos, l.Idx, uv, tex?.Rgba, tex?.W ?? 0, tex?.H ?? 0, false)]);
    }

    /// <summary>The target's frame: bounds centre, lowest point, height and longest extent.</summary>
    (Vector3 Cen, float YMin, float H, float Frame)? TargetFrame(PyTarget t)
    {
        var info = (t.FrameFrom is { } ff ? _mView.Info(TargetKey(ff)) : null) ?? _mView.Info(TargetKey(t.Key));
        if (info is null) return null;
        var s = info.Max - info.Min;
        return ((info.Min + info.Max) / 2, info.Min.Y, MathF.Max(s.Y, 1e-3f), MathF.Max(MathF.Max(s.X, s.Y), MathF.Max(s.Z, 1e-3f)));
    }

    // ── importing ───────────────────────────────────────────────────────────────────────────

    async Task ImportModel(PyTarget t)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Model for {t.Short}", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("3D model") { Patterns = ["*.fbx", "*.obj"] }, new FilePickerFileType("FBX") { Patterns = ["*.fbx"] }, new FilePickerFileType("Wavefront OBJ") { Patterns = ["*.obj"] }],
            });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
            await ImportModelFile(t, path);
        }
        catch (Exception e) { Toast("could not import that model: " + e.Message); App.Log("ImportModel", e); }
    }

    internal async Task<bool> ImportModelFile(PyTarget t, string path)
    {
        Layer l;
        string said;
        var ninja = HiroBody.Of(t.Key);
        bool body = ninja is not null;
        string who = ninja?.Name ?? t.Short;
        if (path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
        {
            Toast("Reading " + Path.GetFileName(path) + "…");
            var hiro = ninja is not null ? await BodyModel(ninja) : null;
            var m = await Task.Run(() => FbxRead.Read(path));
            if (m.Pos.Length < 9 || m.Idx.Length < 3) { Toast("no mesh found in " + Path.GetFileName(path)); return false; }
            var (uv, pic) = await Task.Run(() => HiroBody.OnePicture(m, DecodeRgba));
            // in the game's space: on his skeleton by its bones when it has them, else as the file has it (z turned over)
            var placed = await Task.Run(() => HiroBody.FromFbx(m, hiro?.Bones ?? []));
            l = new Layer { Id = "L" + (++_layerSeq), Name = Path.GetFileNameWithoutExtension(path), Target = t.Key, Pos = placed.Pos, Idx = m.Idx, Uv = uv,
                            TexPng = pic is null ? null : MiniNinjas.Mods.Png.Encode(pic), Bones = placed.Bones, Weights = placed.Weights, Joints = placed.Joints };
            // its own skeleton when it has one he can use, else one generated for it
            if (body) l.Rig = l.CanOwn ? "own" : "auto";
            if (BladeTargets.Contains(t.Key) && TargetFrame(t) is { } fb) l.Pos = OrientToBlade(l.Pos, fb);
            // no skeleton to put it on him: his height, standing where he stands (files come in metres, centimetres, anything)
            if (body && l.Rig == "auto") FitLayer(l, t); else Identity(l);
            said = !body ? " at its own size"
                 : placed.Bones is not null ? $" with its own skeleton ({placed.Matched} of its bones are {who}'s), fitted onto {who}'s bone by bone"
                                              + (placed.NotHis.Length > 0 ? $"; {placed.NotHis.Length} bone(s) {who} doesn't have follow their parent" : "")
                 : (placed.Matched > 0 ? $" — only {placed.Matched} of its bones could be matched to {who}'s, so " : " — it has no skeleton, so ") + "one was generated for it (Skeleton). Stand it up facing front in a T or an A pose";
            if (m.Materials.Count > 1 && pic is not null) said += $" · its {m.Materials.Count} materials share one picture";
        }
        else
        {
            // with its materials' pictures (the .mtl it names), all put on it as one picture
            Toast("Reading " + Path.GetFileName(path) + "…");
            List<string> missing = [];
            var m = await Task.Run(() => ObjRead.Read(path, out missing));
            if (m.Pos.Length < 9 || m.Idx.Length < 3) { Toast("no mesh found in " + Path.GetFileName(path)); return false; }
            var (uv, pic) = await Task.Run(() => HiroBody.OnePicture(m, DecodeRgba));
            var pos = m.Pos;
            // a body: into the game's space as an FBX comes (z turned over: the game is left-handed, an .obj isn't), and a
            // skeleton generated for it
            if (body) for (int i = 2; i < pos.Length; i += 3) pos[i] = -pos[i];
            l = new Layer { Id = "L" + (++_layerSeq), Name = Path.GetFileNameWithoutExtension(path), Target = t.Key, Pos = pos, Idx = m.Idx, Uv = uv, Rig = body ? "auto" : "hiro",
                            TexPng = pic is null ? null : MiniNinjas.Mods.Png.Encode(pic) };
            // a long-blade target: turn the model onto the blade axis (a foreign model rarely matches it)
            if (BladeTargets.Contains(t.Key) && TargetFrame(t) is { } f) l.Pos = OrientToBlade(pos, f);
            // a body: his height, standing where he stands (files come in metres, centimetres, anything)
            if (body) FitLayer(l, t); else Identity(l);
            said = BladeTargets.Contains(t.Key) ? " (turned onto the blade axis)" : body ? $", sized to {who}'s height — a skeleton was generated for it (Skeleton). Stand it up facing front in a T or an A pose" : " at its own size";
            int found = m.Materials.Count(x => x.Picture is not null);
            if (found > 1) said += $" · its {found} pictures put on it";
            if (missing.Count > 0) said += $" · {missing.Count} picture(s) its .mtl names weren't found ({string.Join(", ", missing.Take(3))})";
        }
        // a texture beside it with the same name comes along (model.obj + model.png)
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg" })
        {
            var guess = Path.ChangeExtension(path, ext);
            if (l.Uv is not null && l.TexPng is null && File.Exists(guess)) { l.TexPng = ToPng(await File.ReadAllBytesAsync(guess)); break; }
        }
        _mLayers.Add(l);
        if (body) _baseShown.Remove(t.Key);   // his own body steps aside for the new one (the eye brings him back)
        _selLayer = l;
        _levelDirty = true;
        UploadLayer(l);
        ShowTargetScene();
        RefreshTargetPanel();
        Toast($"{l.Name} imported onto {t.Short}" + said + (l.Uv is null ? " — no UVs, so it can't take a texture" : ""));
        return true;
    }

    /// <summary>Any picture (PNG, JPG, BMP...) as RGBA, or null.</summary>
    static MiniNinjas.Mods.Rgba? DecodeRgba(byte[] bytes)
    {
        if (DecodePng(bytes) is not { } d) return null;
        var r = new MiniNinjas.Mods.Rgba(d.W, d.H);
        Array.Copy(d.Rgba, r.Pixels, r.Pixels.Length);
        return r;
    }

    readonly Dictionary<string, ModelData> _bodyModels = [];
    /// <summary>A ninja's body as the game has it (their skeleton, and the weights a model without its own copies), read once.</summary>
    async Task<ModelData?> BodyModel(BodyNinja n)
    {
        if (_bodyModels.TryGetValue(n.Who, out var had)) return had;
        if (PyStudio.Targets.FirstOrDefault(x => x.Key == n.Targets[0]) is not { } t) return null;
        var levels = ModelLevels(); var assets = AssetsHere;
        try { if (await Task.Run(() => GameModels.Target(assets, levels, t)) is { Bones.Length: > 0 } m) _bodyModels[n.Who] = m; }
        catch (Exception e) { App.Log("BodyModel " + n.Who, e); }
        return _bodyModels.GetValueOrDefault(n.Who);
    }

    static Vector3 Centroid(float[] p)
    {
        var c = Vector3.Zero; int n = p.Length / 3;
        for (int i = 0; i < n; i++) c += new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);
        return n > 0 ? c / n : c;
    }

    /// <summary>Keep the model's own size and place (identityXform).</summary>
    static void Identity(Layer l) { var c = Centroid(l.Pos); l.Pivot = c; l.Off = c; l.Rot = Vector3.Zero; l.Scale = 1; }

    /// <summary>Fit to the target (fitToTarget): blades by their longest axis, the rest by height.</summary>
    void FitLayer(Layer l, PyTarget t)
    {
        if (TargetFrame(t) is not { } f) return;
        var mn = new Vector3(float.MaxValue); var mx = new Vector3(float.MinValue);
        for (int i = 0; i + 2 < l.Pos.Length; i += 3) { var v = new Vector3(l.Pos[i], l.Pos[i + 1], l.Pos[i + 2]); mn = Vector3.Min(mn, v); mx = Vector3.Max(mx, v); }
        var c = Centroid(l.Pos);
        l.Pivot = c; l.Rot = Vector3.Zero;
        if (BladeTargets.Contains(t.Key))
        {
            var ext = MathF.Max(MathF.Max(mx.X - mn.X, mx.Y - mn.Y), MathF.Max(mx.Z - mn.Z, 1e-3f));
            l.Scale = f.Frame / ext * 0.95f;
            l.Off = f.Cen;
        }
        else
        {
            l.Scale = f.H / MathF.Max(mx.Y - mn.Y, 1e-3f);
            l.Off = new Vector3(f.Cen.X, f.YMin + (c.Y - mn.Y) * l.Scale, f.Cen.Z);
        }
    }

    /// <summary>
    /// orientGeoToTarget: a full PCA frame (long→X, thin→Y, mid→Z, right-handed so nothing mirrors),
    /// scaled to the target's length along X and set on the grid at the target's centre.
    /// </summary>
    float[] OrientToBlade(float[] p, (Vector3 Cen, float YMin, float H, float Frame) f)
    {
        int n = p.Length / 3;
        var c = Centroid(p);
        var cov = new double[3, 3];
        for (int i = 0; i < n; i++)
        {
            double[] d = [p[i * 3] - c.X, p[i * 3 + 1] - c.Y, p[i * 3 + 2] - c.Z];
            for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) cov[a, b] += d[a] * d[b];
        }
        var eig = new List<(double Val, Vector3 Vec)>();
        var A = (double[,])cov.Clone();
        for (int e = 0; e < 3; e++)
        {
            double[] x = [1, 0.3, 0.7];
            for (int it = 0; it < 220; it++)
            {
                var r = new double[3];
                for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) r[a] += A[a, b] * x[b];
                var L = Math.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]); if (L == 0) L = 1;
                x = [r[0] / L, r[1] / L, r[2] / L];
            }
            var Ax = new double[3];
            for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) Ax[a] += A[a, b] * x[b];
            double val = x[0] * Ax[0] + x[1] * Ax[1] + x[2] * Ax[2];
            eig.Add((val, new Vector3((float)x[0], (float)x[1], (float)x[2])));
            for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) A[a, b] -= val * x[a] * x[b];
        }
        eig.Sort((a, b) => b.Val.CompareTo(a.Val));
        var L1 = Vector3.Normalize(eig[0].Vec); var M1 = eig[1].Vec;
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < n; i++) { var q = Vector3.Dot(new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]) - c, L1); lo = MathF.Min(lo, q); hi = MathF.Max(hi, q); }
        var ti = _target is { } k ? _mView.Info(TargetKey(k)) : null;
        // ⚠ WHICH END IS THE HANDLE: PCA gives the axis, not its sign, so a blade could land tip-first
        // (Python leaves that to a 180° turn). The handle is where the detail is -- the vertices'
        // mean sits toward it -- in the game's weapon and in almost any model; point them the same way.
        if (ti is not null)
        {
            float targetSide = ti.Centroid.X - (ti.Min.X + ti.Max.X) / 2;       // the game's handle end, along +X
            float modelSide = -(lo + hi) / 2;                                   // the mean sits at 0 on L1
            if (MathF.Abs(targetSide) > 1e-3f && MathF.Abs(modelSide) > 1e-3f && MathF.Sign(targetSide) != MathF.Sign(modelSide))
            { L1 = -L1; M1 = -M1; (lo, hi) = (-hi, -lo); }
        }
        var S1 = Vector3.Normalize(Vector3.Cross(L1, M1));
        M1 = Vector3.Cross(S1, L1);
        // the target's own extent along its blade axis (+X), from its bounds
        var tLen = ti is not null ? ti.Max.X - ti.Min.X : f.Frame;
        float s = MathF.Max(tLen, 1e-3f) / MathF.Max(hi - lo, 1e-3f);
        var o = new float[p.Length];
        var mn = new Vector3(float.MaxValue); var mx = new Vector3(float.MinValue);
        for (int i = 0; i < n; i++)
        {
            var d = new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]) - c;
            var r = new Vector3(Vector3.Dot(L1, d), Vector3.Dot(S1, d), Vector3.Dot(M1, d)) * s;
            o[i * 3] = r.X; o[i * 3 + 1] = r.Y; o[i * 3 + 2] = r.Z;
            mn = Vector3.Min(mn, r); mx = Vector3.Max(mx, r);
        }
        // ⚠ centred by its BOUNDS, not the vertex mean: a detailed handle drags the mean toward it,
        // and the blade came out a third of its length past the game's (Python does the same)
        var shift = new Vector3(f.Cen.X - (mn.X + mx.X) / 2, f.YMin - mn.Y, f.Cen.Z - (mn.Z + mx.Z) / 2);
        for (int i = 0; i < n; i++) { o[i * 3] += shift.X; o[i * 3 + 1] += shift.Y; o[i * 3 + 2] += shift.Z; }
        return o;
    }

    static byte[] ToPng(byte[] image)
    {
        using var ms = new MemoryStream(image);
        using var bmp = new Avalonia.Media.Imaging.Bitmap(ms);
        using var outMs = new MemoryStream();
        bmp.Save(outMs);
        return outMs.ToArray();
    }

    // ── the panel ───────────────────────────────────────────────────────────────────────────

    /// <summary>Layers: the base (the game's mesh) and every model imported onto this target.</summary>
    void LayersSection(PyTarget t)
    {
        _mDetails.Children.Add(Lab("Layers", 18));
        _mDetails.Children.Add(LayerRow(t.Short, "base · the game's mesh", BaseVisible(t.Key), _selLayer is null,
            onPick: () => { _selLayer = null; ShowTargetScene(); RefreshTargetPanel(); },
            onEye: () => { _baseShown[t.Key] = !BaseVisible(t.Key); ShowTargetScene(); RefreshTargetPanel(); }, onDelete: null));
        foreach (var l in _mLayers.Where(l => l.Target == t.Key))
        {
            var lay = l;
            _mDetails.Children.Add(LayerRow(l.Name, $"{l.Pos.Length / 3:N0} v · {l.Idx.Length / 3:N0} tris" + (l.Uv is null ? "" : " · UVs") + (l.Bones is null ? "" : " · its own bones"), l.Visible, l == _selLayer,
                onPick: () => { _selLayer = lay; ShowTargetScene(); RefreshTargetPanel(); },
                onEye: () => { lay.Visible = !lay.Visible; ShowTargetScene(); RefreshTargetPanel(); },
                onDelete: () => { _mLayers.Remove(lay); _levelDirty = true; if (_selLayer == lay) _selLayer = null; ShowTargetScene(); RefreshTargetPanel(); Toast(lay.Name + " removed"); }));
        }
        var imp = Sbtn("Import model (.fbx, .obj)…");
        imp.Click += async (_, _) => await ImportModel(t);
        _mDetails.Children.Add(WithTop(imp, 4));
        if (HiroBody.Of(t.Key) is { } bn)
            _mDetails.Children.Add(WithTop(Hint($"A model on {bn.Name} becomes {bn.Name}'s BODY in the game, in every level and every animation"
                + (bn.Carries.Length > 0 ? $". It takes the place of all of {bn.Name}'s own model, {bn.Carries} too, so put that in yours if you want it" : "")
                + $". Best: {(bn.Who == "hiro" ? "on Hiro (body), " : "")}Export as FBX (above), change it in Blender keeping the armature and its bone names, save it as FBX and import it here — it keeps its own weights. A model with a skeleton of its own (Mixamo, VRoid, Blender, Unreal...) is fitted onto {bn.Name}'s bone by bone; one without gets a skeleton generated for it, like Mixamo, when it stands up facing front in a T or an A pose. Pick under Skeleton. Mod Builder ships it (launcher 2.8 or newer)."), 6));
        else if (!ModExport.MeshTargets.Contains(t.Key))
            _mDetails.Children.Add(WithTop(Hint("A model on this target is for looking only — the launcher can swap the mesh of the sword, backpack, Futo's hammer, Suzume's flute, Kunoichi's spear and Shun's bow."), 6));
        if (_selLayer is { } sl && sl.Target == t.Key) LayerEditor(sl, t);
    }

    Control LayerRow(string name, string sub, bool visible, bool selected, Action onPick, Action onEye, Action? onDelete)
    {
        var eye = new Button { Content = visible ? "👁" : "—", Width = 28 }; eye.Classes.Add("tool");
        ToolTip.SetTip(eye, visible ? "Hide" : "Show");
        eye.Click += (_, _) => onEye();
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { eye } };
        if (onDelete is not null)
        {
            var del = new Button { Content = "✕", Width = 28 }; del.Classes.Add("tool");
            ToolTip.SetTip(del, "Remove this model");
            del.Click += (_, _) => onDelete();
            right.Children.Add(del);
        }
        DockPanel.SetDock(right, Dock.Right);
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = name, FontSize = 12.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = visible ? 1 : 0.5 },
                new TextBlock { Text = sub, FontSize = 10.5, Foreground = Brush.Parse("#9C8C74") },
            },
        };
        var row = new Border
        {
            Padding = new Thickness(8, 5), Margin = new Thickness(0, 0, 0, 5), CornerRadius = new CornerRadius(7),
            Background = Brush.Parse(selected ? "#2A1710" : "#1C1811"), BorderBrush = Brush.Parse(selected ? "#D24B2C" : "#392F22"), BorderThickness = new Thickness(1),
            Child = new DockPanel { Children = { right, text } }, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        row.PointerPressed += (_, e) => { if (e.Source is not Button && (e.Source as Control)?.FindAncestorOfType<Button>() is null) onPick(); };
        return row;
    }

    /// <summary>The selected model: where it sits, its turn and size, fitting, and its own texture.</summary>
    void LayerEditor(Layer l, PyTarget t)
    {
        _mDetails.Children.Add(Lab("Selected model", 14));
        NumericUpDown Box(float v, decimal step)
        {
            var n = NumBox(step); n.Value = (decimal)MathF.Round(v, 2); n.MinWidth = 0; n.HorizontalAlignment = HorizontalAlignment.Stretch;
            return n;
        }
        Grid Row3(string label, NumericUpDown a, NumericUpDown b, NumericUpDown c)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("62,*,*,*"), Margin = new Thickness(0, 0, 0, 6) };
            var lab = new TextBlock { Text = label, FontSize = 11.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(lab);
            int col = 1;
            foreach (var n in new[] { a, b, c }) { Grid.SetColumn(n, col++); n.Margin = new Thickness(0, 0, 4, 0); g.Children.Add(n); }
            return g;
        }
        var ox = Box(l.Off.X, 1); var oy = Box(l.Off.Y, 1); var oz = Box(l.Off.Z, 1);
        var rx = Box(l.Rot.X, 15); var ry = Box(l.Rot.Y, 15); var rz = Box(l.Rot.Z, 15);
        var sc = Box(l.Scale * 100, 5); sc.Minimum = 0.01m;
        void Changed()
        {
            l.Off = new Vector3((float)(ox.Value ?? 0), (float)(oy.Value ?? 0), (float)(oz.Value ?? 0));
            l.Rot = new Vector3((float)(rx.Value ?? 0), (float)(ry.Value ?? 0), (float)(rz.Value ?? 0));
            l.Scale = MathF.Max(0.0001f, (float)(sc.Value ?? 100) / 100f);
            ShowTargetScene();
        }
        foreach (var n in new[] { ox, oy, oz, rx, ry, rz, sc }) n.ValueChanged += (_, _) => Changed();
        _mDetails.Children.Add(Row3("Position", ox, oy, oz));
        _mDetails.Children.Add(Row3("Turn °", rx, ry, rz));
        var scRow = new Grid { ColumnDefinitions = new ColumnDefinitions("62,*"), Margin = new Thickness(0, 0, 0, 6) };
        scRow.Children.Add(new TextBlock { Text = "Scale %", FontSize = 11.5, Foreground = Brush.Parse("#9C8C74"), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(sc, 1); scRow.Children.Add(sc);
        _mDetails.Children.Add(scRow);

        var fit = Sbtn("✦ Fit to " + t.Short); ToolTip.SetTip(fit, BladeTargets.Contains(t.Key) ? "Scale its longest side to the blade and centre it" : "Scale it to the target's height and stand it where the target stands");
        fit.Click += (_, _) => { FitLayer(l, t); ShowTargetScene(); RefreshTargetPanel(); Toast($"{l.Name} fitted to {t.Short}"); };
        var orig = Sbtn("Original size"); ToolTip.SetTip(orig, "Back to the model's own size and place");
        orig.Click += (_, _) => { Identity(l); ShowTargetScene(); RefreshTargetPanel(); };
        var row = new WrapPanel { Children = { fit, orig } };
        foreach (var b in row.Children) b.Margin = new Thickness(0, 0, 5, 5);
        if (BladeTargets.Contains(t.Key))
        {
            var orient = Sbtn("Orient onto blade"); ToolTip.SetTip(orient, "Turn its longest axis onto the blade, flat side down");
            orient.Click += (_, _) => { if (TargetFrame(t) is { } f) { l.Pos = OrientToBlade(l.Pos, f); Identity(l); UploadLayer(l); ShowTargetScene(); RefreshTargetPanel(); } };
            orient.Margin = new Thickness(0, 0, 5, 5);
            row.Children.Add(orient);
        }
        _mDetails.Children.Add(row);
        if (HiroBody.Of(t.Key) is { } bn) BodyOptions(l, bn);

        // its own texture
        _mDetails.Children.Add(Lab("Model texture", 10));
        if (l.Uv is null) { _mDetails.Children.Add(Hint("This model has no UVs, so a texture can't be mapped onto it.")); return; }
        if (l.TexPng is { } png)
        {
            try
            {
                using var ms = new MemoryStream(png);
                var bmp = new Avalonia.Media.Imaging.Bitmap(ms);
                _mDetails.Children.Add(new Border
                {
                    Width = 96, Height = 96, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(6), ClipToBounds = true,
                    BorderBrush = Brush.Parse("#4FA085"), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 6),
                    Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill },
                });
            }
            catch { }
        }
        var timp = Sbtn(l.TexPng is null ? "Import texture…" : "Replace texture…");
        timp.Click += async (_, _) =>
        {
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Texture for " + l.Name, AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"] }],
                });
                if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
                l.TexPng = ToPng(await File.ReadAllBytesAsync(path));
                UploadLayer(l); ShowTargetScene(); RefreshTargetPanel();
            }
            catch (Exception e) { Toast("could not use that picture: " + e.Message); }
        };
        var trow = new WrapPanel { Children = { timp } };
        if (l.TexPng is not null)
        {
            var trem = Sbtn("Remove");
            trem.Click += (_, _) => { l.TexPng = null; UploadLayer(l); ShowTargetScene(); RefreshTargetPanel(); };
            trem.Margin = new Thickness(5, 0, 0, 0);
            trow.Children.Add(trem);
        }
        _mDetails.Children.Add(trow);
        if (ModExport.TargetSlot.TryGetValue(t.Key, out var slot))
            _mDetails.Children.Add(WithTop(Hint($"In game this texture goes into the {GroupName(t.Short, slot)} slot."), 6));
    }

    /// <summary>As a ninja's body: the skeleton it moves with, and what of theirs stays.</summary>
    void BodyOptions(Layer l, BodyNinja n)
    {
        string who = n.Name;
        _mDetails.Children.Add(Lab("Skeleton", 10));
        // ("hiro": the ninja's own skeleton, whoever they are -- the name projects keep)
        var kinds = new (string Key, string Label, bool Can)[]
        {
            ("hiro", $"{who}'s skeleton", true),
            ("own", l.CanOwn ? "The model's own skeleton" : "The model's own skeleton (it has none)", l.CanOwn),
            ("auto", "Generate one (auto-rig)", true),
        };
        var rig = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 2) };
        rig.Classes.Add("inp");
        rig.ItemsSource = kinds.Select(k => new ComboBoxItem { Content = k.Label, Tag = k.Key, IsEnabled = k.Can }).ToList();
        rig.SelectedIndex = Math.Max(0, Array.FindIndex(kinds, k => k.Key == l.Rig));
        rig.SelectionChanged += (_, _) =>
        {
            if (rig.SelectedItem is not ComboBoxItem { Tag: string key } || key == l.Rig) return;
            l.Rig = key; l.Stamp++; _levelDirty = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { ShowTargetScene(); RefreshTargetPanel(); });
        };
        ToolTip.SetTip(rig, $"What moves the model when {who} moves");
        _mDetails.Children.Add(rig);
        _mDetails.Children.Add(WithTop(Hint(l.Rig switch
        {
            "own" => $"Its own bones are matched to {who}'s by name ({who}'s own, Mixamo's, Blender's, Unreal's, 3ds Max's), then the model is bent and sized onto {who}'s skeleton bone by bone and moves with its own weights. Turn on the skeleton in the view to see its bones.",
            "auto" => $"Like Mixamo: stand it up facing front in a T or an A pose. Its legs, arms, neck and head are found, {who}'s bones are put in it, it is weighted, then it is bent and sized onto {who}'s skeleton. Turn on the skeleton in the view to see where its bones went.",
            _ => $"It stays where you put it and follows the bones of the nearest parts of {who}'s body, so place it where {who}'s body is (the base layer shows it).",
        } + $" See it on {who}, moving, in the Animation tab."), 4));
        var note = Hint($"Fitting it onto {who}…");
        note.Foreground = Brush.Parse("#C9B48F");
        _mDetails.Children.Add(WithTop(note, 4));
        _ = FillFitNote(l, note, n);

        if (!n.Pack && !n.Ribbon) return;
        _mDetails.Children.Add(Lab("As Hiro's body", 10));
        var pack = new CheckBox { Content = "Keep his backpack", IsChecked = l.KeepPack, FontSize = 12 };
        pack.IsCheckedChanged += (_, _) => { l.KeepPack = pack.IsChecked == true; l.Stamp++; _levelDirty = true; };
        ToolTip.SetTip(pack, "His backpack (the scroll on his back) stays on him over your model");
        var tie = new CheckBox { Content = "Keep the ribbon on his head", IsChecked = l.Ribbon, FontSize = 12 };
        tie.IsCheckedChanged += (_, _) => { l.Ribbon = tie.IsChecked == true; l.Stamp++; _levelDirty = true; };
        ToolTip.SetTip(tie, "The cloth tails of his headband, which the game blows about. Off: your model is all there is (his FBX already has the knot).");
        _mDetails.Children.Add(pack);
        _mDetails.Children.Add(tie);
    }

    /// <summary>What fitting it onto him found (a part it couldn't find, triangles turned round), in the panel.</summary>
    async Task FillFitNote(Layer l, TextBlock note, BodyNinja n)
    {
        try
        {
            if (await HimOf(n) is not { } him) { note.Text = $"{n.Name}'s skeleton couldn't be read from the game — set the game folder in Settings."; return; }
            var fit = await Task.Run(() => FitBody(l, him));
            note.Text = fit.Note.Length > 0 ? "• " + fit.Note.Replace("; ", "\n• ") : $"Fitted onto {n.Name}.";
        }
        catch (Exception e) { note.Text = $"It couldn't be fitted onto {n.Name}: " + e.Message; App.Log("fit body", e); }
    }

    // ── for Mod Builder ─────────────────────────────────────────────────────────────────────

    /// <summary>The model that ships as a ninja's body: the selected one on their body target, else the newest visible one; null for none.</summary>
    Layer? BodyLayer(BodyNinja n)
    {
        var ls = BodyLayersOf(n);
        if (ls.Count == 0) return null;
        return _selLayer is { } s && ls.Contains(s) ? s : ls.LastOrDefault(l => l.Visible) ?? ls[^1];
    }

    /// <summary>Every model on a ninja's body targets.</summary>
    List<Layer> BodyLayersOf(BodyNinja n) => [.. _mLayers.Where(l => HiroBody.Of(l.Target)?.Who == n.Who)];

    /// <summary>The ninjas with a body of the maker's own, and the model each one ships.</summary>
    List<(BodyNinja Ninja, Layer Layer)> BodyLayers() =>
        [.. HiroBody.Ninjas.Select(n => (n, BodyLayer(n))).Where(x => x.Item2 is not null).Select(x => (x.n, x.Item2!))];

    /// <summary>A value with what it was made from.</summary>
    sealed record Cached<T>(string Key, T Value);
    /// <summary>A body layer where it is put, and its skeleton's joints in it (his bones' order; NaN: none) if it isn't his.</summary>
    sealed record BodyRig(float[] Placed, Vector3[]? Joints, AutoRig.Marks? Marks);
    /// <summary>A body layer on him, as the game gets it: on his skeleton, four of his bones a point, its faces out.</summary>
    sealed record BodyFit(float[] Pos, int[] Idx, int[] Bones, float[] W, string Note);

    readonly Dictionary<string, AutoRig.Him> _hims = [];
    /// <summary>A ninja as the rigging needs them (their skeleton, landmarks and weighted points), made once.</summary>
    async Task<AutoRig.Him?> HimOf(BodyNinja n)
    {
        if (_hims.TryGetValue(n.Who, out var had)) return had;
        if (await BodyModel(n) is not { Bones.Length: > 0 } model) return null;
        var him = await Task.Run(() => new AutoRig.Him(model, n.Slot));
        return _hims.TryAdd(n.Who, him) ? him : _hims[n.Who];
    }

    static string FitKey(Layer l) =>
        $"{l.Rig}.{l.Matrix().GetHashCode()}.{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(l.Pos)}.{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(l.Idx)}";

    /// <summary>Its skeleton where it is put: its own, or the one generated for it (made again only when it moved or changed).</summary>
    static BodyRig SkelOf(Layer l, AutoRig.Him him)
    {
        string key = FitKey(l);
        if (l.Skel is { } c && c.Key == key) return c.Value;
        var m = l.Matrix();
        var pos = new float[l.Pos.Length];
        for (int i = 0; i + 2 < l.Pos.Length; i += 3)
        {
            var v = Vector3.Transform(new Vector3(l.Pos[i], l.Pos[i + 1], l.Pos[i + 2]), m);
            (pos[i], pos[i + 1], pos[i + 2]) = (v.X, v.Y, v.Z);
        }
        Vector3[]? joints = null; AutoRig.Marks? marks = null;
        if (l.Rig == "auto")
        {
            marks = AutoRig.Detect(pos, l.Idx, him.Left, him.Front, him.Marks);
            joints = AutoRig.Joints(marks, him);
        }
        else if (l.Rig == "own" && l.Joints is { } lj && lj.Length == him.Bones.Length * 3)
        {
            joints = new Vector3[him.Bones.Length];
            for (int b = 0; b < joints.Length; b++)
                joints[b] = float.IsNaN(lj[b * 3]) ? new Vector3(float.NaN) : Vector3.Transform(new Vector3(lj[b * 3], lj[b * 3 + 1], lj[b * 3 + 2]), m);
        }
        var r = new BodyRig(pos, joints, marks);
        l.Skel = new(key, r);
        return r;
    }

    /// <summary>A body layer on him the way its Skeleton says (made again only when it moved or changed).</summary>
    static BodyFit FitBody(Layer l, AutoRig.Him him)
    {
        var rig = SkelOf(l, him);
        string key = FitKey(l);
        if (l.Fitted is { } c && c.Key == key) return c.Value;
        var pos = rig.Placed;
        int n = pos.Length / 3;
        var notes = new List<string>();
        int[] bones; float[] w;
        bool own = l.Bones is { } ob && ob.Length == n * 4 && l.Weights is { } ow && ow.Length == n * 4;
        if (l.Rig == "auto" && rig.Joints is { } aj && rig.Marks is { } marks)
        {
            (bones, w) = AutoRig.Weights(pos, l.Idx, aj, marks, him.Bones);
            pos = AutoRig.Retarget(pos, bones, w, aj, him);
            if (marks.Notes.Length > 0) notes.Add(marks.Notes);
        }
        else if (l.Rig == "own" && own)
        {
            bones = (int[])l.Bones!.Clone(); w = (float[])l.Weights!.Clone();
            // its points without a weight: as its own weighted points nearby (his body's when it has none)
            var mine = (P: new List<Vector3>(), B: new List<int>(), W: new List<float>());
            for (int i = 0; i < n; i++)
                if (w[i * 4] > 0)
                {
                    mine.P.Add(new(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]));
                    for (int k = 0; k < 4; k++) { mine.B.Add(bones[i * 4 + k]); mine.W.Add(w[i * 4 + k]); }
                }
            HiroBody.CopyWeights(pos, bones, w, mine.P.Count > 0 ? ([.. mine.P], [.. mine.B], [.. mine.W]) : him.Source, onlyEmpty: true);
            if (rig.Joints is { } oj) pos = AutoRig.Retarget(pos, bones, w, oj, him);
            else notes.Add("import it again to fit it onto his skeleton bone by bone");
        }
        else
        {
            bones = new int[n * 4]; w = new float[n * 4];
            HiroBody.CopyWeights(pos, bones, w, him.Source, onlyEmpty: false);
        }
        var idx = AutoRig.FaceOut(pos, l.Idx, him, out int flipped);
        if (flipped > 0) notes.Add($"{flipped:N0} of its {l.Idx.Length / 3:N0} triangles faced into the body (that made it see-through) and were turned round");
        var fit = new BodyFit(pos, idx, bones, w, string.Join("; ", notes));
        l.Fitted = new(key, fit);
        return fit;
    }

    /// <summary>The ninjas' bodies for the mod (Mod Builder): one for each ninja with a model on them.</summary>
    async Task<(List<BodyExport> Bodies, string Note)> CollectBodyExports()
    {
        var bodies = new List<BodyExport>(); var notes = new List<string>();
        foreach (var (n, l) in BodyLayers())
        {
            if (await BodyModel(n) is not { Bones.Length: > 0 } model || await HimOf(n) is not { } him)
                throw new InvalidOperationException($"{n.Name}'s skeleton couldn't be read from the game — set the game folder in Settings");
            // their own picture, for a ninja whose ribbon is drawn with it (Hiro): the one reskinned on the slot if there is one, else the game's
            MiniNinjas.Mods.Rgba? own = null;
            if (n.Ribbon && (_slotCustom.GetValueOrDefault(n.Slot) ?? model.Parts.FirstOrDefault(p => p.Texture == n.Slot && p.Png is not null)?.Png) is { } ownPng)
                own = DecodeRgba(ownPng);
            var pic = l.Uv is null || l.TexPng is null ? null : DecodeRgba(l.TexPng);
            var (uv, keep, tie, name) = (l.Uv, l.KeepPack, l.Ribbon, l.Name);
            var (body, note) = await Task.Run(() =>
            {
                var fit = FitBody(l, him);
                var skin = HiroBody.Skin(n, fit.Pos, fit.Idx, uv, pic, fit.Bones, fit.W, model.Bones, own, keep, tie, out var nt);
                return (new BodyExport(n.Who, name, skin.Bytes()), nt);
            });
            bodies.Add(body);
            if (note.Length > 0) notes.Add($"{n.Name}'s body: {note}");
        }
        return (bodies, string.Join("; ", notes));
    }

    /// <summary>One model per mesh target (the selected one if it is there, else the newest), placed and written as OBJ.</summary>
    List<MeshExport> CollectMeshExports()
    {
        var list = new List<MeshExport>();
        foreach (var key in ModExport.MeshTargets)
        {
            var ls = _mLayers.Where(l => l.Target == key).ToList();
            if (ls.Count == 0) continue;
            var l = ls.Contains(_selLayer!) ? _selLayer! : ls[^1];
            var label = PyStudio.Targets.FirstOrDefault(x => x.Key == key)?.Label ?? key;
            list.Add(new MeshExport(key, l.Name, LayerObj(l, label), l.Uv is not null, l.Uv is null ? null : l.TexPng));
        }
        return list;
    }

    /// <summary>layerToObjText: placed vertices (4 dp), the file's own UVs, 1-based faces.</summary>
    static string LayerObj(Layer l, string replaces)
    {
        var inv = CultureInfo.InvariantCulture;
        var m = l.Matrix();
        var sb = new StringBuilder($"# Mini Ninjas Mod Studio export\n# candidate: {l.Name}\n# replaces: {replaces}\n");
        for (int i = 0; i + 2 < l.Pos.Length; i += 3)
        {
            var v = Vector3.Transform(new Vector3(l.Pos[i], l.Pos[i + 1], l.Pos[i + 2]), m);
            sb.Append("v ").Append(v.X.ToString("0.0000", inv)).Append(' ').Append(v.Y.ToString("0.0000", inv)).Append(' ').Append(v.Z.ToString("0.0000", inv)).Append('\n');
        }
        if (l.Uv is { } uv)
        {
            for (int i = 0; i + 1 < uv.Length; i += 2) sb.Append("vt ").Append(uv[i].ToString("0.000000", inv)).Append(' ').Append(uv[i + 1].ToString("0.000000", inv)).Append('\n');
            for (int i = 0; i + 2 < l.Idx.Length; i += 3)
            {
                int a = l.Idx[i] + 1, b = l.Idx[i + 1] + 1, c = l.Idx[i + 2] + 1;
                sb.Append($"f {a}/{a} {b}/{b} {c}/{c}\n");
            }
        }
        else for (int i = 0; i + 2 < l.Idx.Length; i += 3) sb.Append($"f {l.Idx[i] + 1} {l.Idx[i + 1] + 1} {l.Idx[i + 2] + 1}\n");
        return sb.ToString();
    }
}
