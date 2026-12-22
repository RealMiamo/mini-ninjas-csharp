// `screenshot` (the author 2026-12-21): the frame the game is about to show, saved as a .png in the launcher's screenshots folder.
//
// Taken in EndScene, on the pass whose render target is the frame the window shows (Renderer.IsPresentTarget), BEFORE the
// overlay draws on it: the game's world and its HUD are in it, the console and the popups are not, and nothing has to be
// hidden for it (the author 12-21: "shouldnt screenshot be able too just not show the console?"). The pixels are copied out on
// the game's thread (a few milliseconds) and written on a thread of their own, so the game does not stop while the
// picture is packed.
//
// ⚠ NOT IN PRESENT. This engine presents through the swap chain; the device's Present is hooked and never called, so the
// first version waited for a Present that never came (D3D9Hook.EndSceneDetour says the same).
// ⚠ THE BOUND RENDER TARGET, NOT GetBackBuffer: in a window the target the frame is drawn on rotates between surfaces.
//
// ⚠ NOTHING NEW IS LINKED. The picture is written by WIC, which every Windows has; it is reached through ole32 found at
// run time, the same as the d3dx9 the console's font comes from.
// ⚠ A BACK BUFFER WITH MULTISAMPLING CANNOT BE READ: it is first copied (StretchRect) to a plain one of the same size.
#include "native.h"
#include <d3d9.h>
#include <initguid.h>
#include <wincodec.h>

namespace {

struct Shot
{
    uint8_t* bgr;           // 3 bytes a pixel, rows one after the other
    UINT w, h;
    wchar_t path[MAX_PATH];
};

template <class T> void Drop(T*& p) { if (p) { p->Release(); p = nullptr; } }

DWORD WINAPI Save(void* arg)
{
    Shot* s = static_cast<Shot*>(arg);
    HMODULE ole = LoadLibraryW(L"ole32.dll");
    using CoInit = HRESULT(WINAPI*)(LPVOID, DWORD);
    using CoCreate = HRESULT(WINAPI*)(REFCLSID, LPUNKNOWN, DWORD, REFIID, LPVOID*);
    using CoUninit = void(WINAPI*)();
    auto coInit = ole ? reinterpret_cast<CoInit>(reinterpret_cast<void*>(GetProcAddress(ole, "CoInitializeEx"))) : nullptr;
    auto coCreate = ole ? reinterpret_cast<CoCreate>(reinterpret_cast<void*>(GetProcAddress(ole, "CoCreateInstance"))) : nullptr;
    auto coUninit = ole ? reinterpret_cast<CoUninit>(reinterpret_cast<void*>(GetProcAddress(ole, "CoUninitialize"))) : nullptr;

    const char* failed = nullptr;
    HRESULT hr = E_FAIL;
    IWICImagingFactory* factory = nullptr;
    IWICStream* stream = nullptr;
    IWICBitmapEncoder* encoder = nullptr;
    IWICBitmapFrameEncode* frame = nullptr;
    IPropertyBag2* props = nullptr;
    bool inited = false;
    if (!coInit || !coCreate || !coUninit) failed = "ole32 is missing";
    else
    {
        inited = SUCCEEDED(coInit(nullptr, COINIT_MULTITHREADED));
        WICPixelFormatGUID format = GUID_WICPixelFormat24bppBGR;
        if (FAILED(hr = coCreate(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, __uuidof(IWICImagingFactory), reinterpret_cast<void**>(&factory)))) failed = "no WIC";
        else if (FAILED(hr = factory->CreateStream(&stream))) failed = "CreateStream";
        else if (FAILED(hr = stream->InitializeFromFilename(s->path, GENERIC_WRITE))) failed = "the file could not be made";
        else if (FAILED(hr = factory->CreateEncoder(GUID_ContainerFormatPng, nullptr, &encoder))) failed = "no png encoder";
        else if (FAILED(hr = encoder->Initialize(stream, WICBitmapEncoderNoCache))) failed = "encoder Initialize";
        else if (FAILED(hr = encoder->CreateNewFrame(&frame, &props))) failed = "CreateNewFrame";
        else if (FAILED(hr = frame->Initialize(props))) failed = "frame Initialize";
        else if (FAILED(hr = frame->SetSize(s->w, s->h))) failed = "SetSize";
        else if (FAILED(hr = frame->SetPixelFormat(&format)) || format != GUID_WICPixelFormat24bppBGR) failed = "SetPixelFormat";
        else if (FAILED(hr = frame->WritePixels(s->h, s->w * 3, s->w * 3 * s->h, s->bgr))) failed = "WritePixels";
        else if (FAILED(hr = frame->Commit())) failed = "frame Commit";
        else if (FAILED(hr = encoder->Commit())) failed = "encoder Commit";
    }
    Drop(props); Drop(frame); Drop(encoder); Drop(stream); Drop(factory);
    if (inited) coUninit();
    if (failed)
    {
        Log("screenshot: NOT saved (%s, 0x%08lx)", failed, static_cast<unsigned long>(hr));
        DeleteFileW(s->path);
    }
    else Log("screenshot: saved %ux%u", s->w, s->h);
    HeapFree(GetProcessHeap(), 0, s->bgr);
    HeapFree(GetProcessHeap(), 0, s);
    return 0;
}

}  // namespace

// The render target the frame is being drawn on, as it is now, written to `path` (a .png) on a thread of its own.
// 0 = it is being written; below 0 = it could not be read (which step: see the log).
extern "C" int __cdecl mn_screenshot(void* device, const wchar_t* path)
{
    auto dev = static_cast<IDirect3DDevice9*>(device);
    if (!dev || !path || !path[0]) return -1;
    IDirect3DSurface9* back = nullptr;
    IDirect3DSurface9* plain = nullptr;
    IDirect3DSurface9* mem = nullptr;
    Shot* s = nullptr;
    int result = 0;
    D3DSURFACE_DESC d{};
    D3DLOCKED_RECT lr{};
    HRESULT hr = dev->GetRenderTarget(0, &back);
    if (FAILED(hr) || !back) { Log("screenshot: GetRenderTarget 0x%08lx", static_cast<unsigned long>(hr)); return -2; }
    back->GetDesc(&d);
    Log("screenshot: frame %ux%u, format %d, multisample %d", d.Width, d.Height, static_cast<int>(d.Format), static_cast<int>(d.MultiSampleType));
    if (d.Format != D3DFMT_X8R8G8B8 && d.Format != D3DFMT_A8R8G8B8)
    {
        Log("screenshot: a back buffer of format %d is not one this reads", static_cast<int>(d.Format));
        result = -3;
        goto done;
    }
    {
        IDirect3DSurface9* from = back;
        if (d.MultiSampleType != D3DMULTISAMPLE_NONE)
        {
            if (FAILED(hr = dev->CreateRenderTarget(d.Width, d.Height, d.Format, D3DMULTISAMPLE_NONE, 0, FALSE, &plain, nullptr))
                || FAILED(hr = dev->StretchRect(back, nullptr, plain, nullptr, D3DTEXF_NONE)))
            {
                Log("screenshot: the multisampled frame could not be copied 0x%08lx", static_cast<unsigned long>(hr));
                result = -4;
                goto done;
            }
            from = plain;
        }
        if (FAILED(hr = dev->CreateOffscreenPlainSurface(d.Width, d.Height, d.Format, D3DPOOL_SYSTEMMEM, &mem, nullptr))
            || FAILED(hr = dev->GetRenderTargetData(from, mem)))
        {
            Log("screenshot: the frame could not be read 0x%08lx", static_cast<unsigned long>(hr));
            result = -5;
            goto done;
        }
    }
    if (FAILED(hr = mem->LockRect(&lr, nullptr, D3DLOCK_READONLY)))
    {
        Log("screenshot: LockRect 0x%08lx", static_cast<unsigned long>(hr));
        result = -6;
        goto done;
    }
    s = static_cast<Shot*>(HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(Shot)));
    if (s) s->bgr = static_cast<uint8_t*>(HeapAlloc(GetProcessHeap(), 0, static_cast<size_t>(d.Width) * d.Height * 3));
    if (!s || !s->bgr)
    {
        mem->UnlockRect();
        if (s) HeapFree(GetProcessHeap(), 0, s);
        Log("screenshot: no memory for %ux%u", d.Width, d.Height);
        result = -7;
        goto done;
    }
    s->w = d.Width;
    s->h = d.Height;
    // (B, G, R, X) a pixel in the frame, (B, G, R) in the picture
    for (UINT y = 0; y < d.Height; y++)
    {
        const uint8_t* src = static_cast<const uint8_t*>(lr.pBits) + static_cast<size_t>(y) * lr.Pitch;
        uint8_t* dst = s->bgr + static_cast<size_t>(y) * d.Width * 3;
        for (UINT x = 0; x < d.Width; x++) { dst[0] = src[0]; dst[1] = src[1]; dst[2] = src[2]; dst += 3; src += 4; }
    }
    mem->UnlockRect();
    lstrcpynW(s->path, path, MAX_PATH);
    {
        HANDLE t = CreateThread(nullptr, 0, Save, s, 0, nullptr);
        if (t) CloseHandle(t);
        else
        {
            Log("screenshot: no thread to write it on");
            HeapFree(GetProcessHeap(), 0, s->bgr);
            HeapFree(GetProcessHeap(), 0, s);
            result = -8;
        }
    }
done:
    Drop(mem); Drop(plain); Drop(back);
    return result;
}
