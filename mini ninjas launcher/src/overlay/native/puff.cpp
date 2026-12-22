// A puff of snow where a snowball lands (the author 2026-12-20: "add the puff of snow when it lands").
//
// The game's own snow effects are not in every level, so this one is ours: a few lumps that burst out along the ground and
// crumble away, and some crumbs that fly off and fall. Nothing is kept between frames: where everything is comes out of
// how long ago it landed. The look of it is in puff.hlsl.
//
// Drawn by Tpf/WorldDraw.cs, in the middle of the game's own drawing: everything set here is put back as it was.
#include "native.h"
#include <d3d9.h>
#include <math.h>
#include "puff_vs.h"
#include "puff_ps.h"

namespace
{
    constexpr int MOST = 12;                        // puffs at once
    constexpr float LASTS = 0.75f;                  // seconds
    constexpr float GRAVITY = 982;                  // the game's, cm/s^2
    constexpr int LUMPS = 16, CRUMBS = 44, GRAIN = 128;

    struct Puff { V3 at, up; LONGLONG start; uint32_t seed; };
    struct Point { V3 at, normal; float u, v, gone, soft; };

    SRWLOCK g_lock = SRWLOCK_INIT;
    Puff g_puffs[MOST];
    int g_count;
    uint32_t g_seed = 1;

    LONGLONG Now() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }
    float Since(LONGLONG start) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return static_cast<float>(static_cast<double>(Now() - start) / static_cast<double>(f.QuadPart)); }

    void DropOld()
    {
        int kept = 0;
        for (int i = 0; i < g_count; i++) if (Since(g_puffs[i].start) < LASTS) g_puffs[kept++] = g_puffs[i];
        g_count = kept;
    }

    float Length(V3 a) { return sqrtf(Dot(a, a)); }
    V3 Unit(V3 a, V3 otherwise) { const float l = Length(a); return l > 1e-4f && l < 1e12f ? a * (1 / l) : otherwise; }
    float Clamp01(float x) { return x < 0 ? 0 : x > 1 ? 1 : x; }
    float Smooth(float from, float to, float x) { x = Clamp01((x - from) / (to - from)); return x * x * (3 - 2 * x); }

    // The same numbers every time for the same puff.
    struct Dice
    {
        uint32_t s;
        explicit Dice(uint32_t seed) : s(seed * 2654435769u | 1) {}
        float One() { s ^= s << 13; s ^= s >> 17; s ^= s << 5; return static_cast<float>(s & 0xffffff) / 0x1000000; }
        float In(float a, float b) { return a + (b - a) * One(); }
    };

    // ── the shapes: a round lump (an icosahedron cut once more) and a crumb (an octahedron) ──

    struct Shape { V3 p[42]; uint16_t t[240]; int points, numbers; };
    Shape g_lump, g_crumb;

    void MakeShapes()
    {
        if (g_lump.points) return;
        const float a = 0.525731f, b = 0.850651f;
        const V3 ico[12] = { { -a, b, 0 }, { a, b, 0 }, { -a, -b, 0 }, { a, -b, 0 }, { 0, -a, b }, { 0, a, b }, { 0, -a, -b }, { 0, a, -b }, { b, 0, -a }, { b, 0, a }, { -b, 0, -a }, { -b, 0, a } };
        static const uint8_t faces[60] = { 0,11,5, 0,5,1, 0,1,7, 0,7,10, 0,10,11, 1,5,9, 5,11,4, 11,10,2, 10,7,6, 7,1,8, 3,9,4, 3,4,2, 3,2,6, 3,6,8, 3,8,9, 4,9,5, 2,4,11, 6,2,10, 8,6,7, 9,8,1 };
        Shape s = {};
        for (int i = 0; i < 12; i++) s.p[i] = ico[i];
        s.points = 12;
        uint8_t edge[30][3];
        int edges = 0;
        auto middle = [&](int i, int j) -> uint16_t
        {
            if (i > j) { const int k = i; i = j; j = k; }
            for (int e = 0; e < edges; e++) if (edge[e][0] == i && edge[e][1] == j) return edge[e][2];
            s.p[s.points] = Unit(s.p[i] + s.p[j], { 0, 1, 0 });
            edge[edges][0] = static_cast<uint8_t>(i); edge[edges][1] = static_cast<uint8_t>(j); edge[edges][2] = static_cast<uint8_t>(s.points);
            edges++;
            return static_cast<uint16_t>(s.points++);
        };
        for (int f = 0; f < 60; f += 3)
        {
            const uint16_t i = faces[f], j = faces[f + 1], k = faces[f + 2], ij = middle(i, j), jk = middle(j, k), ki = middle(k, i);
            const uint16_t four[12] = { i, ij, ki, j, jk, ij, k, ki, jk, ij, jk, ki };
            for (uint16_t n : four) s.t[s.numbers++] = n;
        }
        g_crumb = {};
        const V3 six[6] = { { 1, 0, 0 }, { -1, 0, 0 }, { 0, 1, 0 }, { 0, -1, 0 }, { 0, 0, 1 }, { 0, 0, -1 } };
        for (V3 p : six) g_crumb.p[g_crumb.points++] = p;
        static const uint8_t eight[24] = { 2,4,0, 2,0,5, 2,5,1, 2,1,4, 3,0,4, 3,5,0, 3,1,5, 3,4,1 };
        for (uint8_t n : eight) g_crumb.t[g_crumb.numbers++] = n;
        g_lump = s;
    }

    constexpr int MOST_POINTS = LUMPS * 42 + CRUMBS * 6, MOST_NUMBERS = LUMPS * 240 + CRUMBS * 24;
    Point g_points[MOST_POINTS];
    uint16_t g_numbers[MOST_NUMBERS];
    int g_pointCount, g_numberCount;

    void Put(const Shape& s, V3 at, float size, float flat, V3 up, float u, float v, float gone, float soft)
    {
        const int first = g_pointCount;
        for (int i = 0; i < s.points; i++)
        {
            const V3 d = s.p[i];
            // (a little lumpy, and flatter along the way it lies)
            const float bump = 1 + 0.16f * sinf(d.x * 4.1f + u * 37) * cosf(d.z * 3.7f + v * 29) + 0.09f * sinf(d.y * 7.3f + u * 11);
            V3 p = d * (size * bump);
            p = p - up * (Dot(p, up) * flat);
            g_points[g_pointCount++] = { at + p, Unit(d + up * (flat * Dot(d, up)), up), u + (d.x + d.z * 0.43f) * 0.55f, v + (d.y + d.z * 0.57f) * 0.55f, gone, soft };
        }
        for (int i = 0; i < s.numbers; i++) g_numbers[g_numberCount++] = static_cast<uint16_t>(first + s.t[i]);
    }

    // One puff, `t` seconds after it landed, around its own middle.
    void Build(const Puff& p, float t)
    {
        g_pointCount = g_numberCount = 0;
        Dice dice(p.seed);
        const V3 up = p.up;
        const V3 side = Unit(Cross(up, fabsf(up.y) < 0.9f ? V3{ 0, 1, 0 } : V3{ 1, 0, 0 }), { 1, 0, 0 }), ahead = Cross(up, side);
        const float k = t / LASTS, out = 1 - expf(-k * 6), turn = dice.In(0, 6.283f);
        for (int i = 0; i < LUMPS; i++)
        {
            const bool middle = i < 3;
            const float way = turn + static_cast<float>(i) * 2.39996f + dice.In(-0.3f, 0.3f);
            const float reach = middle ? dice.In(2, 9) : dice.In(12, 30), high = middle ? dice.In(9, 24) : dice.In(2, 16);
            const float big = middle ? dice.In(11, 15) : dice.In(6, 12), late = dice.In(0, 0.15f);
            const float u = dice.One(), v = dice.One();
            const V3 at = (side * cosf(way) + ahead * sinf(way)) * (reach * out) + up * (high * out + 2) + V3{ 0, 7 * k - 9 * k * k, 0 };
            const float size = big * (0.45f + 0.55f * Smooth(0, 0.22f, k)) * (1 + 0.25f * k);
            Put(g_lump, at, size, 0.12f, up, u, v, -0.2f + 1.2f * Smooth(0, 0.85f + late, k), 1.05f);
        }
        for (int i = 0; i < CRUMBS; i++)
        {
            const float way = dice.In(0, 6.283f), slope = dice.In(0.35f, 1.1f), speed = dice.In(90, 250), size = dice.In(0.5f, 1.7f), ends = dice.In(0.55f, 1);
            const float u = dice.One(), v = dice.One();
            const V3 d = side * (cosf(way) * cosf(slope)) + ahead * (sinf(way) * cosf(slope)) + up * sinf(slope);
            const float left = 1 - Smooth(ends * 0.6f, ends, k);
            if (left <= 0) continue;
            Put(g_crumb, d * (speed * t + 3) - V3{ 0, GRAVITY * 0.5f * t * t, 0 }, size * left, 0, up, u, v, -1, 0);
        }
    }

    // ── on the device ──

    IDirect3DDevice9* g_device;
    IDirect3DVertexShader9* g_vs;
    IDirect3DPixelShader9* g_ps;
    IDirect3DVertexDeclaration9* g_layout;
    IDirect3DTexture9* g_grain;
    bool g_bad;

    // The grain: noise of three sizes that repeats, evened out so that "a third gone" is a third of it.
    bool MakeGrain(IDirect3DDevice9* d)
    {
        static float f[GRAIN * GRAIN];
        static int order[GRAIN * GRAIN];
        for (int i = 0; i < GRAIN * GRAIN; i++) f[i] = 0;
        static const int sizes[] = { 8, 32, 64 };
        for (int cells : sizes)
        {
            const float much = cells == 8 ? 0.6f : cells == 32 ? 0.7f : 0.5f;
            Dice dice(static_cast<uint32_t>(cells) * 77);
            static float grid[64 * 64];
            for (int i = 0; i < cells * cells; i++) grid[i] = dice.One();
            for (int y = 0; y < GRAIN; y++)
                for (int x = 0; x < GRAIN; x++)
                {
                    const float gx = (static_cast<float>(x) + 0.5f) * static_cast<float>(cells) / GRAIN, gy = (static_cast<float>(y) + 0.5f) * static_cast<float>(cells) / GRAIN;
                    const int ix = static_cast<int>(gx), iy = static_cast<int>(gy), jx = (ix + 1) % cells, jy = (iy + 1) % cells;
                    const float a = Smooth(0, 1, gx - static_cast<float>(ix)), b = Smooth(0, 1, gy - static_cast<float>(iy));
                    const float top = grid[iy * cells + ix] * (1 - a) + grid[iy * cells + jx] * a, low = grid[jy * cells + ix] * (1 - a) + grid[jy * cells + jx] * a;
                    f[y * GRAIN + x] += much * (top * (1 - b) + low * b);
                }
        }
        // shell sort of the places by how high they are
        constexpr int N = GRAIN * GRAIN;
        for (int i = 0; i < N; i++) order[i] = i;
        for (int gap = N / 2; gap > 0; gap /= 2)
            for (int i = gap; i < N; i++)
            {
                const int x = order[i];
                int j = i;
                for (; j >= gap && f[order[j - gap]] > f[x]; j -= gap) order[j] = order[j - gap];
                order[j] = x;
            }
        if (FAILED(d->CreateTexture(GRAIN, GRAIN, 1, 0, D3DFMT_A8R8G8B8, D3DPOOL_MANAGED, &g_grain, nullptr))) return false;
        D3DLOCKED_RECT r;
        if (FAILED(g_grain->LockRect(0, &r, nullptr, 0))) return false;
        for (int i = 0; i < N; i++)
        {
            const int x = order[i] % GRAIN, y = order[i] / GRAIN;
            const uint32_t v = static_cast<uint32_t>(i) * 255 / (N - 1);
            *reinterpret_cast<uint32_t*>(static_cast<char*>(r.pBits) + y * r.Pitch + x * 4) = 0xff000000 | v << 16 | v << 8 | v;
        }
        g_grain->UnlockRect(0);
        return true;
    }

    bool Ready(IDirect3DDevice9* d)
    {
        if (d == g_device) return !g_bad;
        // (made on a device the game has let go of: left as they are, as everywhere in the overlay)
        g_device = d;
        g_vs = nullptr; g_ps = nullptr; g_layout = nullptr; g_grain = nullptr;
        static const D3DVERTEXELEMENT9 layout[] = {
            { 0, 0, D3DDECLTYPE_FLOAT3, 0, D3DDECLUSAGE_POSITION, 0 }, { 0, 12, D3DDECLTYPE_FLOAT3, 0, D3DDECLUSAGE_NORMAL, 0 },
            { 0, 24, D3DDECLTYPE_FLOAT4, 0, D3DDECLUSAGE_TEXCOORD, 0 }, D3DDECL_END() };
        g_bad = FAILED(d->CreateVertexShader(reinterpret_cast<const DWORD*>(puff_vs), &g_vs))
             || FAILED(d->CreatePixelShader(reinterpret_cast<const DWORD*>(puff_ps), &g_ps))
             || FAILED(d->CreateVertexDeclaration(layout, &g_layout)) || !MakeGrain(d);
        MakeShapes();
        if (g_bad) Log("snowball: the puff of snow could not be made ready");
        return !g_bad;
    }

    template <class T> void Let(T*& o) { if (o) o->Release(); o = nullptr; }

    // Everything the puff sets, as the game had it.
    struct Kept
    {
        static constexpr D3DRENDERSTATETYPE RS[] = { D3DRS_CULLMODE, D3DRS_ALPHABLENDENABLE, D3DRS_ALPHATESTENABLE, D3DRS_FOGENABLE, D3DRS_ZENABLE, D3DRS_ZWRITEENABLE, D3DRS_ZFUNC };
        static constexpr DWORD RS_OURS[] = { D3DCULL_NONE, FALSE, FALSE, FALSE, D3DZB_TRUE, TRUE, D3DCMP_LESSEQUAL };
        static constexpr D3DSAMPLERSTATETYPE SS[] = { D3DSAMP_ADDRESSU, D3DSAMP_ADDRESSV, D3DSAMP_MAGFILTER, D3DSAMP_MINFILTER, D3DSAMP_MIPFILTER, D3DSAMP_SRGBTEXTURE };
        static constexpr DWORD SS_OURS[] = { D3DTADDRESS_WRAP, D3DTADDRESS_WRAP, D3DTEXF_LINEAR, D3DTEXF_LINEAR, D3DTEXF_NONE, FALSE };
        static constexpr UINT VN = 6, PN = 4;

        IDirect3DDevice9* d;
        IDirect3DVertexShader9* vs = nullptr; IDirect3DPixelShader9* ps = nullptr; IDirect3DVertexDeclaration9* layout = nullptr;
        IDirect3DVertexBuffer9* vb = nullptr; IDirect3DIndexBuffer9* ib = nullptr; IDirect3DBaseTexture9* tex = nullptr;
        UINT offset = 0, stride = 0;
        float v[VN * 4] = {}, p[PN * 4] = {};
        DWORD rs[_countof(RS)] = {}, ss[_countof(SS)] = {};

        explicit Kept(IDirect3DDevice9* device) : d(device)
        {
            d->GetVertexShader(&vs); d->GetPixelShader(&ps); d->GetVertexDeclaration(&layout);
            d->GetStreamSource(0, &vb, &offset, &stride); d->GetIndices(&ib); d->GetTexture(0, &tex);
            d->GetVertexShaderConstantF(0, v, VN); d->GetPixelShaderConstantF(0, p, PN);
            for (int i = 0; i < _countof(RS); i++) { d->GetRenderState(RS[i], &rs[i]); d->SetRenderState(RS[i], RS_OURS[i]); }
            for (int i = 0; i < _countof(SS); i++) { d->GetSamplerState(0, SS[i], &ss[i]); d->SetSamplerState(0, SS[i], SS_OURS[i]); }
        }
        ~Kept()
        {
            d->SetVertexShaderConstantF(0, v, VN); d->SetPixelShaderConstantF(0, p, PN);
            for (int i = 0; i < _countof(RS); i++) d->SetRenderState(RS[i], rs[i]);
            for (int i = 0; i < _countof(SS); i++) d->SetSamplerState(0, SS[i], ss[i]);
            d->SetTexture(0, tex); d->SetIndices(ib); d->SetStreamSource(0, vb, offset, stride);
            if (layout) d->SetVertexDeclaration(layout);
            d->SetPixelShader(ps); d->SetVertexShader(vs);
            Let(vs); Let(ps); Let(layout); Let(vb); Let(ib); Let(tex);
        }
        Kept(const Kept&) = delete;
        Kept& operator=(const Kept&) = delete;
    };
}

void __cdecl mn_puff_add(const V3* at, const V3* normal)
{
    if (!at || !normal || !(Dot(*at, *at) < 1e14f)) return;
    AcquireSRWLockExclusive(&g_lock);
    DropOld();
    if (g_count == MOST) { for (int i = 1; i < MOST; i++) g_puffs[i - 1] = g_puffs[i]; g_count--; }
    g_puffs[g_count++] = { *at, Unit(*normal, { 0, 1, 0 }), Now(), g_seed++ };
    ReleaseSRWLockExclusive(&g_lock);
}

int __cdecl mn_puff_count()
{
    AcquireSRWLockExclusive(&g_lock);
    DropOld();
    const int n = g_count;
    ReleaseSRWLockExclusive(&g_lock);
    return n;
}

void __cdecl mn_puff_clear()
{
    AcquireSRWLockExclusive(&g_lock);
    g_count = 0;
    ReleaseSRWLockExclusive(&g_lock);
}

int __cdecl mn_puff_get(int which, V3* at, V3* up)
{
    AcquireSRWLockExclusive(&g_lock);
    const bool there = which >= 0 && which < g_count;
    if (there) { *at = g_puffs[which].at; *up = g_puffs[which].up; }
    ReleaseSRWLockExclusive(&g_lock);
    return there;
}

int __cdecl mn_puff_draw(IDirect3DDevice9* device, const View* view)
{
    Puff puffs[MOST];
    AcquireSRWLockExclusive(&g_lock);
    DropOld();
    const int count = g_count;
    for (int i = 0; i < count; i++) puffs[i] = g_puffs[i];
    ReleaseSRWLockExclusive(&g_lock);
    if (!count || !Ready(device)) return 0;

    int drawn = 0;
    const Kept kept(device);
    device->SetVertexShader(g_vs);
    device->SetPixelShader(g_ps);
    device->SetVertexDeclaration(g_layout);
    device->SetTexture(0, g_grain);
    const float light[4][4] = { { view->ambient[0], view->ambient[1], view->ambient[2], 0 }, { view->light[0], view->light[1], view->light[2], 0 },
                                { view->lightFrom[0], view->lightFrom[1], view->lightFrom[2], 0 }, { view->fogColor[0], view->fogColor[1], view->fogColor[2], view->fogColor[3] } };
    device->SetPixelShaderConstantF(0, light[0], 4);
    for (int i = 0; i < count; i++)
    {
        const Puff& p = puffs[i];
        // (around the middle of the puff: places in the world are big numbers)
        float c[6][4] = {};
        for (int r = 0; r < 4; r++)
        {
            const float* m = view->toScreen[r];
            c[r][0] = m[0]; c[r][1] = m[1]; c[r][2] = m[2];
            c[r][3] = static_cast<float>(static_cast<double>(m[0]) * p.at.x + static_cast<double>(m[1]) * p.at.y + static_cast<double>(m[2]) * p.at.z + m[3]);
        }
        c[4][0] = view->eye[0] - p.at.x; c[4][1] = view->eye[1] - p.at.y; c[4][2] = view->eye[2] - p.at.z; c[4][3] = 1;
        for (int k = 0; k < 4; k++) c[5][k] = view->fog[k];
        device->SetVertexShaderConstantF(0, c[0], 6);
        Build(p, Since(p.start));
        if (SUCCEEDED(device->DrawIndexedPrimitiveUP(D3DPT_TRIANGLELIST, 0, static_cast<UINT>(g_pointCount), static_cast<UINT>(g_numberCount / 3), g_numbers, D3DFMT_INDEX16, g_points, sizeof(Point)))) drawn++;
    }
    return drawn;
}
