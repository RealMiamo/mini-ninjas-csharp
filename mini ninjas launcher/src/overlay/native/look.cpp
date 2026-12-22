// Our models drawn by the GAME's own shaders (the author 2026-12-21: "the snowball and snowpile needs too be affected by the
// levels shaders").
//
// A model of ours is written point for point the way the game's piece it stands on (or the bomb it stands for) has its
// points: the same streams, the same distances between points, every number where the game's shaders look for it. Where
// the model is, which way its sides face and where its picture lies are ours; everything else (the light the game worked
// out for that spot, where the lightmap with the shade is, the bones) is taken over from the piece's own points under it.
// Drawn in the middle of the game's draws of that piece, with all the game has set for them, the level does to it what it
// does to the piece: its light, shade, night, fog, lanterns and shadows, in every pass the piece gets.
//
// The game's way of writing its points is read from the piece itself (its D3DVERTEXELEMENT9 list), so nothing about one
// level is assumed. When it is a way this does not know, the model is not made and Tpf/WorldDraw.cs draws it as before.
// Everything runs on the device's thread.
#include "native.h"
#include <d3d9.h>
#include <math.h>
#include <string.h>

namespace
{
    template <class T> void Let(T*& o) { if (o) o->Release(); o = nullptr; }

    void* Get(size_t n) { return HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, n ? n : 1); }
    void Free(void* p) { if (p) HeapFree(GetProcessHeap(), 0, p); }

    float Length(V3 a) { return sqrtf(Dot(a, a)); }
    V3 Unit(V3 a, V3 otherwise) { const float l = Length(a); return l > 1e-6f && l < 1e18f ? a * (1 / l) : otherwise; }
    float Clamp(float x, float lo, float hi) { return x < lo ? lo : x > hi ? hi : x; }

    // ── one number of a point, as Direct3D 9 hands it to a shader ───────────────────────────────────────────────────────

    int SizeOf(int type)
    {
        static const uint8_t size[] = { 4, 8, 12, 16, 4, 4, 4, 8, 4, 4, 8, 4, 8, 4, 4, 4, 8 };
        return type >= 0 && type < 17 ? size[type] : 0;
    }

    float FromHalf(uint16_t h)
    {
        const uint32_t sign = (h & 0x8000u) << 16, e = (h >> 10) & 31, m = h & 1023;
        uint32_t f;
        if (e == 0) { if (!m) f = sign; else { float v = ldexpf(static_cast<float>(m), -24); return sign ? -v : v; } }
        else if (e == 31) f = sign | 0x7f800000u | m << 13;
        else f = sign | (e + 112) << 23 | m << 13;
        float out;
        memcpy(&out, &f, 4);
        return out;
    }

    uint16_t ToHalf(float v)
    {
        uint32_t f;
        memcpy(&f, &v, 4);
        const uint16_t sign = static_cast<uint16_t>((f >> 16) & 0x8000u);
        const int e = static_cast<int>((f >> 23) & 255) - 112;
        const uint32_t m = f & 0x7fffffu;
        if (e <= 0) return sign;                                        // (too small: 0)
        if (e >= 31) return static_cast<uint16_t>(sign | 0x7bff);       // (too big: the biggest there is)
        return static_cast<uint16_t>(sign | e << 10 | (m + 0x1000) >> 13);
    }

    // What the shader gets out of these bytes. False: a kind that is only copied, never changed.
    bool Decode(int type, const uint8_t* b, float o[4])
    {
        o[0] = o[1] = o[2] = 0; o[3] = 1;
        float f[4];
        switch (type)
        {
        case D3DDECLTYPE_FLOAT1: case D3DDECLTYPE_FLOAT2: case D3DDECLTYPE_FLOAT3: case D3DDECLTYPE_FLOAT4:
            memcpy(f, b, SizeOf(type));
            for (int i = 0; i <= type; i++) o[i] = f[i];
            return true;
        case D3DDECLTYPE_D3DCOLOR:                          // a DWORD 0xAARRGGBB: blue first in memory
            o[0] = b[2] / 255.f; o[1] = b[1] / 255.f; o[2] = b[0] / 255.f; o[3] = b[3] / 255.f;
            return true;
        case D3DDECLTYPE_UBYTE4N:
            for (int i = 0; i < 4; i++) o[i] = b[i] / 255.f;
            return true;
        case D3DDECLTYPE_SHORT2: case D3DDECLTYPE_SHORT4: case D3DDECLTYPE_SHORT2N: case D3DDECLTYPE_SHORT4N:
        {
            const int n = type == D3DDECLTYPE_SHORT2 || type == D3DDECLTYPE_SHORT2N ? 2 : 4;
            const bool unit = type == D3DDECLTYPE_SHORT2N || type == D3DDECLTYPE_SHORT4N;
            for (int i = 0; i < n; i++) { int16_t s; memcpy(&s, b + i * 2, 2); o[i] = unit ? (s < -32767 ? -1.f : s / 32767.f) : s; }
            return true;
        }
        case D3DDECLTYPE_USHORT2N: case D3DDECLTYPE_USHORT4N:
            for (int i = 0; i < (type == D3DDECLTYPE_USHORT2N ? 2 : 4); i++) { uint16_t s; memcpy(&s, b + i * 2, 2); o[i] = s / 65535.f; }
            return true;
        case D3DDECLTYPE_FLOAT16_2: case D3DDECLTYPE_FLOAT16_4:
            for (int i = 0; i < (type == D3DDECLTYPE_FLOAT16_2 ? 2 : 4); i++) { uint16_t h; memcpy(&h, b + i * 2, 2); o[i] = FromHalf(h); }
            return true;
        default:
            return false;                                   // UBYTE4 (bone numbers), UDEC3, DEC3N: as they are
        }
    }

    uint8_t Byte(float v) { return static_cast<uint8_t>(Clamp(v, 0, 1) * 255 + 0.5f); }

    bool Encode(int type, const float v[4], uint8_t* b)
    {
        switch (type)
        {
        case D3DDECLTYPE_FLOAT1: case D3DDECLTYPE_FLOAT2: case D3DDECLTYPE_FLOAT3: case D3DDECLTYPE_FLOAT4:
            memcpy(b, v, SizeOf(type));
            return true;
        case D3DDECLTYPE_D3DCOLOR:
            b[0] = Byte(v[2]); b[1] = Byte(v[1]); b[2] = Byte(v[0]); b[3] = Byte(v[3]);
            return true;
        case D3DDECLTYPE_UBYTE4N:
            for (int i = 0; i < 4; i++) b[i] = Byte(v[i]);
            return true;
        case D3DDECLTYPE_SHORT2: case D3DDECLTYPE_SHORT4: case D3DDECLTYPE_SHORT2N: case D3DDECLTYPE_SHORT4N:
        {
            const int n = type == D3DDECLTYPE_SHORT2 || type == D3DDECLTYPE_SHORT2N ? 2 : 4;
            const bool unit = type == D3DDECLTYPE_SHORT2N || type == D3DDECLTYPE_SHORT4N;
            for (int i = 0; i < n; i++)
            {
                const float x = unit ? Clamp(v[i], -1, 1) * 32767 : Clamp(v[i], -32768, 32767);
                const int16_t s = static_cast<int16_t>(x < 0 ? x - 0.5f : x + 0.5f);
                memcpy(b + i * 2, &s, 2);
            }
            return true;
        }
        case D3DDECLTYPE_USHORT2N: case D3DDECLTYPE_USHORT4N:
            for (int i = 0; i < (type == D3DDECLTYPE_USHORT2N ? 2 : 4); i++) { const uint16_t s = static_cast<uint16_t>(Clamp(v[i], 0, 1) * 65535 + 0.5f); memcpy(b + i * 2, &s, 2); }
            return true;
        case D3DDECLTYPE_FLOAT16_2: case D3DDECLTYPE_FLOAT16_4:
            for (int i = 0; i < (type == D3DDECLTYPE_FLOAT16_2 ? 2 : 4); i++) { const uint16_t h = ToHalf(v[i]); memcpy(b + i * 2, &h, 2); }
            return true;
        default:
            return false;
        }
    }

    // Kinds that hold 0..1 only: a direction in them is written as (d + 1) / 2, which the game's tosigned() undoes.
    bool OnlyPositive(int type)
    {
        return type == D3DDECLTYPE_D3DCOLOR || type == D3DDECLTYPE_UBYTE4N || type == D3DDECLTYPE_USHORT2N || type == D3DDECLTYPE_USHORT4N;
    }

    // ── what is made ────────────────────────────────────────────────────────────────────────────────────────────────────

    constexpr int STREAMS = 8, MOST_ELEMENTS = 64;

    IDirect3DDevice9* g_device;
    IDirect3DTexture9* g_flat;                  // a normal map that bends nothing
    IDirect3DTexture9* g_dull;                  // how much it shines: a little

    bool OnePixel(IDirect3DDevice9* d, uint32_t argb, IDirect3DTexture9** out)
    {
        if (FAILED(d->CreateTexture(1, 1, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, out, nullptr))) return false;
        D3DLOCKED_RECT r;
        if (FAILED((*out)->LockRect(0, &r, nullptr, 0))) return false;
        *static_cast<uint32_t*>(r.pBits) = argb;
        (*out)->UnlockRect(0);
        return true;
    }

    void Ready(IDirect3DDevice9* d)
    {
        if (d == g_device) return;
        // (made on a device the game has let go of: left as they are, as everywhere in the overlay)
        g_device = d;
        g_flat = g_dull = nullptr;
        // the game reads a normal out of .agb: a = x, g = y, b = z
        if (!OnePixel(d, 0x808080ff, &g_flat)) g_flat = nullptr;
        if (!OnePixel(d, 0xff262626, &g_dull)) g_dull = nullptr;
    }

    // What the game had set for the draws ours went with: written to overlay.log once for each kind (so a look that is
    // wrong in a level can be told from the log).
    void SeenOnce(const DWORD was[6], bool onTop)
    {
        static DWORD seen[24];
        static int count;
        const DWORD key = was[0] | was[1] << 4 | was[2] << 5 | was[3] << 6 | was[4] << 8 | was[5] << 16;
        for (int i = 0; i < count; i++) if (seen[i] == key) return;
        if (count == 24) return;
        seen[count++] = key;
        static const char* cull[] = { "?", "none", "clockwise", "counter-clockwise" };
        Log("world: drawn with a piece that had culling %s, depth %s, %s (blend %lu/%lu), alpha test %s (now: both sides%s)",
            was[0] < 4 ? cull[was[0]] : "?", was[1] ? "written" : "not written",
            !was[2] ? "not mixed" : was[4] == D3DBLEND_ONE ? "added on top" : onTop ? "laid on top" : "mixed",
            was[5], was[4], was[3] ? "on" : "off", onTop ? "" : ", depth written, not mixed");
    }
}

struct Look
{
    IDirect3DDevice9* device;
    IDirect3DVertexBuffer9* vb[STREAMS];
    UINT stride[STREAMS];
    IDirect3DIndexBuffer9* ib;
    UINT points, triangles;
};

extern "C" void __cdecl mn_look_free(Look* k)
{
    if (!k) return;
    for (auto& vb : k->vb) Let(vb);
    Let(k->ib);
    Free(k);
}

extern "C" Look* __cdecl mn_look_make(IDirect3DDevice9* d, const LookIn* in, const char** why)
{
    static const char* said;
    const char*& w = why ? *why : said;
    w = "";
    if (!d || !in || !in->points || in->count < 3 || in->count > 65535 || !in->numbers || in->triangles < 1 || !in->elements) { w = "nothing to make"; return nullptr; }
    Ready(d);

    // the piece's way of writing a point
    const D3DVERTEXELEMENT9* e = static_cast<const D3DVERTEXELEMENT9*>(in->elements);
    int n = 0;
    while (n < MOST_ELEMENTS && e[n].Stream != 0xff) n++;
    bool used[STREAMS] = {}, place = false;
    for (int i = 0; i < n; i++)
    {
        const D3DVERTEXELEMENT9& x = e[i];
        if (x.Stream >= STREAMS || x.Method != D3DDECLMETHOD_DEFAULT || !SizeOf(x.Type)) { w = "a way of writing points this does not know"; return nullptr; }
        if (x.Offset + static_cast<UINT>(SizeOf(x.Type)) > in->strides[x.Stream]) { w = "a point is longer than the distance between them"; return nullptr; }
        if (!in->from[x.Stream][0] || !in->from[x.Stream][1] || !in->from[x.Stream][2]) { w = "the piece's own points were not read"; return nullptr; }
        used[x.Stream] = true;
        if (x.Usage == D3DDECLUSAGE_POSITION && x.UsageIndex == 0) place = x.Type == D3DDECLTYPE_FLOAT3 || x.Type == D3DDECLTYPE_FLOAT4;
    }
    if (!place) { w = "its places are not plain numbers"; return nullptr; }

    float part[3] = { in->part[0], in->part[1], in->part[2] };
    const float sum = part[0] + part[1] + part[2];
    if (!(sum > 1e-4f)) { part[0] = 1; part[1] = part[2] = 0; }
    else for (float& p : part) p /= sum;
    const int nearest = part[0] >= part[1] && part[0] >= part[2] ? 0 : part[1] >= part[2] ? 1 : 2;

    // ── one point as the piece has it under the model: its points mixed, and the colors made the snow's ──
    float value[MOST_ELEMENTS][4] = {};
    bool mixed[MOST_ELEMENTS] = {};
    int color[8], tex1 = -1;
    for (int& c : color) c = -1;
    bool tangents = false;
    for (int i = 0; i < n; i++)
    {
        const D3DVERTEXELEMENT9& x = e[i];
        if (x.Usage == D3DDECLUSAGE_COLOR && x.UsageIndex < 8) color[x.UsageIndex] = i;
        if (x.Usage == D3DDECLUSAGE_TEXCOORD && x.UsageIndex == 1) tex1 = i;
        if (x.Usage == D3DDECLUSAGE_TANGENT) tangents = true;
        if (x.Usage == D3DDECLUSAGE_BLENDINDICES) continue;                 // (bone numbers: those of the nearest point)
        float v[3][4];
        bool ok = true;
        for (int k = 0; k < 3 && ok; k++) ok = Decode(x.Type, in->from[x.Stream][k] + x.Offset, v[k]);
        if (!ok) continue;
        for (int c = 0; c < 4; c++) value[i][c] = v[0][c] * part[0] + v[1][c] * part[1] + v[2][c] * part[2];
        if (x.Usage == D3DDECLUSAGE_BLENDWEIGHT) for (int c = 0; c < 4; c++) value[i][c] = v[nearest][c];
        mixed[i] = true;
    }
    // The light the game worked out is "light color * vertex color" (StandardCommon.fx a2vStandardHQ: COLOR0 that, COLOR3 the
    // vertex color; a2vStandard: COLOR0 and COLOR1): the ground's own color (green on grass) is taken out again, the snow is white.
    // Where only COLOR0 is there (a2vStandardRigid, a2vStandardMPS: a bomb), it is the vertex color itself.
    const int own = color[3] >= 0 && color[2] >= 0 ? color[3] : color[1] >= 0 && color[2] < 0 ? color[1] : -1;
    // The model's own color goes where the vertex color went (its picture is whiter than the game's own snow is).
    const float tint = in->color > 0 ? in->color : 1;
    if (own >= 0 && color[0] >= 0 && mixed[own] && mixed[color[0]])
    {
        float light[3];
        for (int c = 0; c < 3; c++) light[c] = value[color[0]][c] / (value[own][c] > 0.1f ? value[own][c] : 0.1f) * in->bright;
        for (int c = 0; c < 3; c++) value[color[0]][c] = Clamp(light[c] * tint, 0, 1);
        for (int c = 0; c < 4; c++) value[own][c] = 1;
        // snow lets light through: never black on its far side (a2vStandardHQ COLOR2 = what comes from all around)
        if (own == color[3] && mixed[color[2]])
            for (int c = 0; c < 3; c++) value[color[2]][c] = Clamp((value[color[2]][c] * in->bright + in->lift * light[c]) * tint, 0, 1);
    }
    else if (color[0] >= 0 && color[1] < 0 && mixed[color[0]])
    {
        for (int c = 0; c < 3; c++) value[color[0]][c] = tint;
        value[color[0]][3] = 1;
    }
    // a2vStandardHQ TEXCOORD1 = how far the picture is moved by the height map (the shader takes 4 / it): not at all
    if (tex1 >= 0 && tangents && mixed[tex1] && (e[tex1].Type <= D3DDECLTYPE_FLOAT4 || e[tex1].Type == D3DDECLTYPE_SHORT2 || e[tex1].Type == D3DDECLTYPE_SHORT4))
        for (int c = 0; c < 4; c++) value[tex1][c] = e[tex1].Type <= D3DDECLTYPE_FLOAT4 ? 1e5f : 32767;

    // are directions written as they are, or as (d + 1) / 2? As the piece's own normal is.
    bool packed[MOST_ELEMENTS] = {};
    for (int i = 0; i < n; i++)
    {
        const D3DVERTEXELEMENT9& x = e[i];
        if (x.Usage != D3DDECLUSAGE_NORMAL && x.Usage != D3DDECLUSAGE_TANGENT && x.Usage != D3DDECLUSAGE_BINORMAL) continue;
        float v[4];
        if (OnlyPositive(x.Type)) packed[i] = true;
        else if (Decode(x.Type, in->from[x.Stream][nearest] + x.Offset, v))
        {
            const V3 a = { v[0], v[1], v[2] }, b = { v[0] * 2 - 1, v[1] * 2 - 1, v[2] * 2 - 1 };
            packed[i] = fabsf(Length(b) - 1) < fabsf(Length(a) - 1);
        }
    }

    // ── model -> piece: places by the rows, directions by the inverse turned over (so a squeezed piece bends them right) ──
    const float (*m)[4] = in->place;
    const V3 r0 = { m[0][0], m[0][1], m[0][2] }, r1 = { m[1][0], m[1][1], m[1][2] }, r2 = { m[2][0], m[2][1], m[2][2] };
    const V3 c0 = Cross(r1, r2), c1 = Cross(r2, r0), c2 = Cross(r0, r1);       // columns of the inverse, times the determinant
    const float det = Dot(r0, c0);
    if (!(fabsf(det) > 1e-12f)) { w = "the model's place is squashed flat"; return nullptr; }
    const float outward = det < 0 ? -1.f : 1.f;     // (a mirrored piece: times the determinant would turn them inward)

    // ── the points ──
    Look* k = static_cast<Look*>(Get(sizeof(Look)));
    if (!k) { w = "no memory"; return nullptr; }
    k->device = d;
    k->points = static_cast<UINT>(in->count);
    k->triangles = static_cast<UINT>(in->triangles);
    uint8_t* data[STREAMS] = {};
    bool good = true;
    for (int s = 0; s < STREAMS && good; s++)
    {
        if (!used[s]) continue;
        const UINT stride = in->strides[s];
        k->stride[s] = stride;
        uint8_t* one = data[s] = static_cast<uint8_t*>(Get(static_cast<size_t>(stride) * in->count));
        if (!one) { good = false; break; }
        // what is not written below stays as the nearest point of the piece has it
        memcpy(one, in->from[s][nearest], stride);
        for (int i = 0; i < n; i++) if (e[i].Stream == s && mixed[i]) Encode(e[i].Type, value[i], one + e[i].Offset);
        for (int p = 1; p < in->count; p++) memcpy(one + static_cast<size_t>(p) * stride, one, stride);
    }
    for (int p = 0; p < in->count && good; p++)
    {
        const float* q = in->points + p * 8;
        const V3 at = { q[0], q[1], q[2] };
        const V3 there = { Dot(r0, at) + m[0][3], Dot(r1, at) + m[1][3], Dot(r2, at) + m[2][3] };
        const V3 nm = Unit((c0 * q[3] + c1 * q[4] + c2 * q[5]) * outward, { 0, 1, 0 });
        // (with a flat normal map only the normal counts: the other two only have to stand square to it)
        const V3 tg = Unit(Cross(fabsf(nm.y) < 0.9f ? V3{ 0, 1, 0 } : V3{ 1, 0, 0 }, nm), { 1, 0, 0 }), bn = Cross(nm, tg);
        for (int i = 0; i < n; i++)
        {
            const D3DVERTEXELEMENT9& x = e[i];
            uint8_t* b = data[x.Stream] + static_cast<size_t>(p) * in->strides[x.Stream] + x.Offset;
            V3 dir;
            switch (x.Usage)
            {
            case D3DDECLUSAGE_POSITION: { const float v[4] = { there.x, there.y, there.z, 1 }; Encode(x.Type, v, b); continue; }
            case D3DDECLUSAGE_TEXCOORD:
                if (x.UsageIndex == 0) { const float v[4] = { q[6], q[7], 0, 1 }; Encode(x.Type, v, b); }
                continue;
            case D3DDECLUSAGE_NORMAL: dir = nm; break;
            case D3DDECLUSAGE_TANGENT: dir = tg; break;
            case D3DDECLUSAGE_BINORMAL: dir = bn; break;
            default: continue;
            }
            const float v[4] = { packed[i] ? dir.x * 0.5f + 0.5f : dir.x, packed[i] ? dir.y * 0.5f + 0.5f : dir.y, packed[i] ? dir.z * 0.5f + 0.5f : dir.z, 1 };
            Encode(x.Type, v, b);
        }
    }

    // ── into the device ──
    for (int s = 0; s < STREAMS && good; s++)
    {
        if (!used[s]) continue;
        const UINT size = k->stride[s] * k->points;
        void* p = nullptr;
        good = SUCCEEDED(d->CreateVertexBuffer(size, D3DUSAGE_WRITEONLY, 0, D3DPOOL_MANAGED, &k->vb[s], nullptr))
            && SUCCEEDED(k->vb[s]->Lock(0, size, &p, 0)) && p;
        if (good) { memcpy(p, data[s], size); k->vb[s]->Unlock(); }
    }
    if (good)
    {
        const UINT size = k->triangles * 6;
        void* p = nullptr;
        good = SUCCEEDED(d->CreateIndexBuffer(size, D3DUSAGE_WRITEONLY, D3DFMT_INDEX16, D3DPOOL_MANAGED, &k->ib, nullptr))
            && SUCCEEDED(k->ib->Lock(0, size, &p, 0)) && p;
        if (good) { memcpy(p, in->numbers, size); k->ib->Unlock(); }
    }
    for (uint8_t* p : data) Free(p);
    if (!good) { mn_look_free(k); w = "the device would not make the buffers"; return nullptr; }
    return k;
}

extern "C" int __cdecl mn_look_draw(IDirect3DDevice9* d, Look* k, IDirect3DBaseTexture9* picture, const LookStages* st, void* draw)
{
    if (!d || !k || d != k->device || !st || !draw) return 0;
    // the draw being made must read its points as ours are written, or it is left out
    IDirect3DVertexDeclaration9* layout = nullptr;
    if (FAILED(d->GetVertexDeclaration(&layout)) || !layout) return 0;
    D3DVERTEXELEMENT9 e[MAXD3DDECLLENGTH + 1];
    UINT n = MAXD3DDECLLENGTH + 1;
    const bool read = SUCCEEDED(layout->GetDeclaration(e, &n));
    layout->Release();
    if (!read) return 0;
    bool used[STREAMS] = {};
    for (UINT i = 0; i < n && e[i].Stream != 0xff; i++)
    {
        if (e[i].Stream >= STREAMS || !k->vb[e[i].Stream]) return 0;
        used[e[i].Stream] = true;
    }

    IDirect3DVertexBuffer9* vb[STREAMS] = {};
    UINT offset[STREAMS] = {}, stride[STREAMS] = {};
    bool same = true;
    for (int s = 0; s < STREAMS; s++)
        if (used[s] && (FAILED(d->GetStreamSource(s, &vb[s], &offset[s], &stride[s])) || stride[s] != k->stride[s])) same = false;
    int drawn = 0;
    if (same)
    {
        IDirect3DIndexBuffer9* ib = nullptr;
        d->GetIndices(&ib);
        const int stage[4] = { st->diffuse, st->normal, st->normalDetail, st->specular };
        IDirect3DBaseTexture9* mine[4] = { picture, g_flat, g_flat, g_dull };
        IDirect3DBaseTexture9* had[4] = {};
        for (int i = 0; i < 4; i++)
            if (stage[i] >= 0 && stage[i] < 16 && mine[i]) { d->GetTexture(static_cast<DWORD>(stage[i]), &had[i]); d->SetTexture(static_cast<DWORD>(stage[i]), mine[i]); }
        // the snow's own color is white, whatever the piece's material is tinted
        float tintV[4] = {}, tintP[4] = {};
        if (st->vsTint >= 0) { d->GetVertexShaderConstantF(static_cast<UINT>(st->vsTint), tintV, 1); const float w[4] = { 1, 1, 1, tintV[3] }; d->SetVertexShaderConstantF(static_cast<UINT>(st->vsTint), w, 1); }
        if (st->psTint >= 0) { d->GetPixelShaderConstantF(static_cast<UINT>(st->psTint), tintP, 1); const float w[4] = { 1, 1, 1, tintP[3] }; d->SetPixelShaderConstantF(static_cast<UINT>(st->psTint), w, 1); }

        // ⚠ SOLID, AS THE OWN SHADER DREW IT (the author 2026-12-21: "snowpiles are halfway see frouh from the front"): the piece's
        // draw leaves on what ITS material wants: one side of every triangle culled (its CullMode, wound the game's way, not
        // ours), depth maybe not written, maybe mixed with what is behind it (a painted layer of the ground), maybe holes cut
        // by the picture's alpha. Ours: both sides, depth written, nothing mixed, no holes. Only a pass LAID ON what is drawn
        // already stays as it is (a lantern's light added: SrcAlpha/One; a blob shadow multiplied: Zero/InvSrcColor, which
        // drawn solid would paint the shade itself over the pile): the depth is there by then, the far side stays hidden.
        const D3DRENDERSTATETYPE rs[6] = { D3DRS_CULLMODE, D3DRS_ZWRITEENABLE, D3DRS_ALPHABLENDENABLE, D3DRS_ALPHATESTENABLE, D3DRS_DESTBLEND, D3DRS_SRCBLEND };
        DWORD was[6] = {};
        for (int i = 0; i < 6; i++) d->GetRenderState(rs[i], &was[i]);
        const bool onTop = was[2] && was[4] != D3DBLEND_INVSRCALPHA && !(was[5] == D3DBLEND_ONE && was[4] == D3DBLEND_ZERO);
        SeenOnce(was, onTop);
        d->SetRenderState(D3DRS_CULLMODE, D3DCULL_NONE);
        if (!onTop)
        {
            d->SetRenderState(D3DRS_ZWRITEENABLE, TRUE);
            d->SetRenderState(D3DRS_ALPHABLENDENABLE, FALSE);
            d->SetRenderState(D3DRS_ALPHATESTENABLE, FALSE);
        }

        for (int s = 0; s < STREAMS; s++) if (used[s]) d->SetStreamSource(s, k->vb[s], 0, k->stride[s]);
        d->SetIndices(k->ib);
        // (the device's own DrawIndexedPrimitive, past every hook of the overlay on it)
        using Draw = HRESULT(__stdcall*)(IDirect3DDevice9*, D3DPRIMITIVETYPE, INT, UINT, UINT, UINT, UINT);
        if (SUCCEEDED(reinterpret_cast<Draw>(draw)(d, D3DPT_TRIANGLELIST, 0, 0, k->points, 0, k->triangles))) drawn = 1;

        // and back as the game had it
        for (int i = 0; i < 4; i++) d->SetRenderState(rs[i], was[i]);   // (the blend factors were not changed)
        d->SetIndices(ib);
        for (int s = 0; s < STREAMS; s++) if (used[s]) d->SetStreamSource(s, vb[s], offset[s], stride[s]);
        if (st->psTint >= 0) d->SetPixelShaderConstantF(static_cast<UINT>(st->psTint), tintP, 1);
        if (st->vsTint >= 0) d->SetVertexShaderConstantF(static_cast<UINT>(st->vsTint), tintV, 1);
        for (int i = 0; i < 4; i++) if (stage[i] >= 0 && stage[i] < 16 && mine[i]) { d->SetTexture(static_cast<DWORD>(stage[i]), had[i]); Let(had[i]); }
        Let(ib);
    }
    for (auto& v : vb) Let(v);
    return drawn;
}
