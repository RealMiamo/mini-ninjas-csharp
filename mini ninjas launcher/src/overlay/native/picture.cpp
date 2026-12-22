// An item picture of our own in the game's on-screen display (the author 2026-12-22: "for some reason flask of speed shows where
// coin picture shows"). The flasks' pictures were painted over pictures of the game's that no ITEM shows; the coin counter
// shows one of them. Now each picture is its own: a texture of ours in the game's texture manager, and a sprite of the
// screen made for it the way the screen makes its own (0x651340).
//
// THE SCREEN (ZOnScreenDisplay2) has 256 sprites: at +0xd4 a row of 0xc bytes for each (its sprite array prim, width,
// height), at +0xce4 the texture id of each (0 = none). The inventory's pictures, and the HUD's, are sprite numbers.
// THE TEXTURE MANAGER (render +0x48, m_pTexCon, class 0x76e6e4) has 0x800 entries of 0x44 bytes from +4: +0 width and
// +2 height (u16), +0x2c the IDirect3DTexture9, +0x30 its sub-ids (deleted with it). 0x48e140 (fastcall (manager)) gives
// a free id, its +0x2c made 1 so it is taken. When the level goes, 0x48dd40 Release()s every texture and clears every
// entry, ours too: the texture is the manager's once it is in.
// A SPRITE is made by ZPrimControlBase::CreateSpriteArray (slot 60 of render +0x4c, m_pPrimControl; thiscall (id,
// flags | 0x10, more, 1)) with the flags the screen's tables give its number, and its size is render slot 36 (thiscall
// (id) -> u16[2]). Ours copies the entry and the flags of a sprite of the game's (the Flaming Oil's), with our texture.
// The sprite's texture id is left 0: the screen makes its sprites again only from those, never ours.
//
// The texture is made on the render thread (the device's), the sprite on the game's (as the screen makes its own).
#include "native.h"
#include <string.h>

namespace
{
    constexpr uint32_t RENDER = 0x873984;
    constexpr int R_TEXTURES = 0x48, R_PRIMS = 0x4c, R_SIZE_SLOT = 36, P_SPRITES_SLOT = 60;
    constexpr uint32_t TEXTURES_VT = 0x76e6e4, NEW_ID = 0x48e140;
    constexpr int T_FIRST = 4, T_ENTRY = 0x44, T_COUNT = 0x800, E_TEXTURE = 0x2c, E_SUBS = 0x30;
    constexpr int S_PRIMS = 0xd4, S_PRIM = 0xc, S_IDS = 0xce4, SPRITES = 256;
    // the screen's tables of sprite flags, as 0x651340 reads them: rows of {sprite number, ?, flags, ?, more}
    constexpr uint32_t T1 = 0x82eef8, T1_BYTES = 0x82fd80, T2 = 0x82fd8c, T2_BYTES = 0x82fd84, T3_AT = 0x830480, T3_BYTES = 0x9de234;
    // Direct3D 9 (x86 COM: stdcall, the object first)
    constexpr int DEV_CREATE_TEXTURE = 23, COM_RELEASE = 2, TEX_LEVELS = 13, TEX_LOCK = 19, TEX_UNLOCK = 20;
    constexpr int A8R8G8B8 = 21, MANAGED = 1;

    template <typename Fn>
    Fn Virtual(const void* object, int slot) { return reinterpret_cast<Fn>((*reinterpret_cast<void* const* const*>(object))[slot]); }

    struct Locked { int pitch; void* bits; };

    // The flags the screen makes a sprite of that number with
    void Flags(int sprite, uint32_t& flags, uint32_t& more)
    {
        flags = 0;
        more = 5;
        const struct { const char* rows; uint32_t bytes; uint32_t stride; } tables[3] = {
            { static_cast<const char*>(Va(T1)), *static_cast<const uint32_t*>(Va(T1_BYTES)), 0x14 },
            { static_cast<const char*>(Va(T2)), *static_cast<const uint32_t*>(Va(T2_BYTES)), 0x18 },
            { *static_cast<const char* const*>(Va(T3_AT)), *static_cast<const uint32_t*>(Va(T3_BYTES)), 0x14 },
        };
        for (const auto& t : tables)
        {
            if (!t.rows) continue;
            const uint32_t n = t.bytes / t.stride;
            if (!Readable(t.rows, static_cast<size_t>(n) * t.stride)) continue;
            for (uint32_t i = 0; i < n; i++)
            {
                const char* const row = t.rows + i * t.stride;
                if (*reinterpret_cast<const int*>(row) != sprite) continue;
                flags = *reinterpret_cast<const uint32_t*>(row + 8);
                more = *reinterpret_cast<const uint32_t*>(row + 0x10);
                return;
            }
        }
    }

    // The game's renderer and its texture manager, or false
    bool Renderer(char*& render, char*& textures)
    {
        render = *static_cast<char* const*>(Va(RENDER));
        if (!render || !Readable(render, R_PRIMS + 4)) return false;
        textures = *reinterpret_cast<char* const*>(render + R_TEXTURES);
        return textures && Readable(textures, T_FIRST + T_COUNT * T_ENTRY)
            && *reinterpret_cast<const uintptr_t*>(textures) == reinterpret_cast<uintptr_t>(Va(TEXTURES_VT));
    }

    // Half the size: 4 pixels into 1, in place (each pixel is written before or where the ones it is made of are)
    void Half(uint8_t* px, int side)
    {
        const int big = side * 2;
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                for (int c = 0; c < 4; c++)
                {
                    const uint8_t* const s = px + ((y * 2) * big + x * 2) * 4 + c;
                    px[(y * side + x) * 4 + c] = static_cast<uint8_t>((s[0] + s[4] + s[big * 4] + s[big * 4 + 4] + 2) / 4);
                }
    }
}

void* __cdecl mn_picture_texture(void* device, const void* bgra, int side, int levels)
{
    if (!device || !bgra || side <= 0 || side > 1024 || (side & (side - 1)) != 0) return nullptr;
    void* tex = nullptr;
    using Create = long(__stdcall*)(void*, unsigned, unsigned, unsigned, unsigned, int, int, void**, void*);
    const long hr = Virtual<Create>(device, DEV_CREATE_TEXTURE)(device, side, side, levels < 0 ? 0u : static_cast<unsigned>(levels), 0, A8R8G8B8, MANAGED, &tex, nullptr);
    if (hr < 0 || !tex)
    {
        Log("picture: no texture made (0x%08lx)", static_cast<unsigned long>(hr));
        return nullptr;
    }
    const size_t bytes = static_cast<size_t>(side) * side * 4;
    uint8_t* const px = static_cast<uint8_t*>(HeapAlloc(GetProcessHeap(), 0, bytes));
    if (!px) { Virtual<unsigned long(__stdcall*)(void*)>(tex, COM_RELEASE)(tex); return nullptr; }
    memcpy(px, bgra, bytes);
    const unsigned n = Virtual<unsigned(__stdcall*)(void*)>(tex, TEX_LEVELS)(tex);
    int s = side;
    for (unsigned l = 0; l < n && s > 0; l++, s /= 2)
    {
        if (l > 0) Half(px, s);
        Locked lr = {};
        using Lock = long(__stdcall*)(void*, unsigned, Locked*, const RECT*, unsigned);
        const long locked = Virtual<Lock>(tex, TEX_LOCK)(tex, l, &lr, nullptr, 0);
        if (locked < 0 || !lr.bits)
        {
            Log("picture: its size %u could not be written (0x%08lx)", l, static_cast<unsigned long>(locked));
            HeapFree(GetProcessHeap(), 0, px);
            Virtual<unsigned long(__stdcall*)(void*)>(tex, COM_RELEASE)(tex);
            return nullptr;
        }
        for (int y = 0; y < s; y++) memcpy(static_cast<uint8_t*>(lr.bits) + y * lr.pitch, px + static_cast<size_t>(y) * s * 4, static_cast<size_t>(s) * 4);
        Virtual<long(__stdcall*)(void*, unsigned)>(tex, TEX_UNLOCK)(tex, l);
    }
    HeapFree(GetProcessHeap(), 0, px);
    return tex;
}

void __cdecl mn_picture_release(void* texture)
{
    if (texture) Virtual<unsigned long(__stdcall*)(void*)>(texture, COM_RELEASE)(texture);
}

int __cdecl mn_picture_sprite(void* screen, void* texture, int like, int slot, int* id)
{
    *id = 0;
    char* const s = static_cast<char*>(screen);
    if (!s || !texture || like < 0 || like >= SPRITES || !Readable(s, S_IDS + SPRITES * 4)) return -1;
    char *render, *textures;
    if (!Renderer(render, textures)) { Log("picture: the game's texture manager is not the one this is made for"); return -1; }
    void* const prims = *reinterpret_cast<void* const*>(render + R_PRIMS);
    if (!prims || !Readable(prims, 4)) { Log("picture: no prim control"); return -1; }
    const int* const ids = reinterpret_cast<const int*>(s + S_IDS);
    const int likeId = ids[like];
    if (likeId <= 0 || likeId >= T_COUNT) { Log("picture: sprite %d has no texture (%d)", like, likeId); return -1; }
    const char* const likeEntry = textures + T_FIRST + likeId * T_ENTRY;
    if (!*reinterpret_cast<void* const*>(likeEntry + E_TEXTURE)) { Log("picture: sprite %d's texture is not loaded", like); return -1; }

    // a sprite of the screen: the one it had, or the last one that has nothing
    int at = -1;
    if (slot > like && slot < SPRITES && ids[slot] == 0) at = slot;
    for (int i = SPRITES - 1; at < 0 && i > like; i--)
        if (ids[i] == 0 && *reinterpret_cast<const uint32_t*>(s + S_PRIMS + i * S_PRIM) == 0) at = i;
    if (at < 0) { Log("picture: the screen has no free sprite"); return -1; }

    const int made = reinterpret_cast<int(__thiscall*)(char*)>(Va(NEW_ID))(textures);
    if (made <= 0 || made >= T_COUNT) { Log("picture: the texture manager is full"); return -1; }
    char* const e = textures + T_FIRST + made * T_ENTRY;
    memcpy(e, likeEntry, T_ENTRY);
    *reinterpret_cast<void**>(e + E_TEXTURE) = texture;
    *reinterpret_cast<void**>(e + E_SUBS) = nullptr;

    uint32_t flags, more;
    Flags(like, flags, more);
    using Make = uint32_t(__thiscall*)(void*, int, uint32_t, uint32_t, int);
    const uint32_t prim = Virtual<Make>(prims, P_SPRITES_SLOT)(prims, made, flags | 0x10, more, 1);
    const uint16_t* const size = Virtual<const uint16_t*(__thiscall*)(char*, int)>(render, R_SIZE_SLOT)(render, made);
    uint32_t* const row = reinterpret_cast<uint32_t*>(s + S_PRIMS + at * S_PRIM);
    row[0] = prim;
    row[1] = size ? size[0] : 0;
    row[2] = size ? size[1] : 0;
    *id = made;
    Log("picture: sprite %d of the screen shows texture %d (made as sprite %d is: flags 0x%x, %u; prim %u, %ux%u)",
        at, made, like, flags | 0x10, more, prim, row[1], row[2]);
    return at;
}

int __cdecl mn_picture_alive(void* screen, int sprite, int id, void* texture)
{
    const char* const s = static_cast<const char*>(screen);
    char *render, *textures;
    if (!s || !texture || sprite < 0 || sprite >= SPRITES || id <= 0 || id >= T_COUNT || !Readable(s, S_IDS) || !Renderer(render, textures)) return 0;
    return *reinterpret_cast<void* const*>(textures + T_FIRST + id * T_ENTRY + E_TEXTURE) == texture
        && *reinterpret_cast<const uint32_t*>(s + S_PRIMS + sprite * S_PRIM) != 0 ? 1 : 0;
}
