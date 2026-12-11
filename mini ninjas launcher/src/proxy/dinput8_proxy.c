/*
 * dinput8.dll for Mini Ninjas: the game's own DirectInput, plus the launcher's overlay.
 *
 * WHY THIS EXISTS (2026-12-07). The overlay used to be put into the game by mninject: start
 * ninja.exe suspended, VirtualAllocEx + WriteProcessMemory into it, CreateRemoteThread(LoadLibraryW).
 * That is the textbook shape of process injection, and Windows Defender's behaviour model files it
 * as Behavior:Win32/DefenseEvasion.A!ml -- and quarantines ninja.exe, on players' machines as on
 * ours. Nothing is injected now: the game LOADS this dll itself, from its own folder, because it
 * imports DirectInput8Create from "DINPUT8.dll" (the way ReShade and ASI loaders are loaded).
 *
 * What it does:
 *   - every dinput8 export forwards to the real one (System32, or dinput8.next.dll beside the game
 *     when the player had a dinput8.dll of their own there -- mninject moves it aside);
 *   - ONLY when the launcher started the game (MN_OVERLAY_DLL set in its environment), the
 *     overlay is loaded ON THE GAME'S MAIN THREAD BEFORE ANY GAME CODE RUNS -- the guarantee the
 *     suspended spawn gave: the overlay patches the exe's imports (Direct3DCreate9, the
 *     single-instance mutex) and those must be in before the game calls them. While the loader runs
 *     dlls (loader lock) nothing may be loaded, so the exe's import slots of a few functions its
 *     C runtime calls first thing are pointed here; the first such call on the main thread puts
 *     every slot back, loads the overlay, calls OverlayStart(MN_OVERLAY_ARGS) and waits until its
 *     early hooks are in (OverlayWaitReady), then carries on into the real function.
 *
 * Started any other way (Steam, a double-click) it is plain dinput8: nothing else happens.
 * Built by build-overlay.cmd (MSVC x86, no CRT dependency beyond kernel32).
 */
#include <windows.h>

/* the launcher recognises its own copy by this string (mninject: Ours()) */
__declspec(dllexport) const char MiniNinjasDinput8Proxy[] = "MiniNinjasDinput8Proxy v1";

static HMODULE g_self, g_real;
static FARPROC p_Create, p_CanUnload, p_GetClass, p_Register, p_Unregister, p_GetdfJoy;

static void LoadReal(void)
{
    WCHAR path[MAX_PATH + 32];
    DWORD n;
    if (g_real) return;
    /* a dinput8 the player had beside the game (an ASI loader, say) stays in the chain */
    n = GetModuleFileNameW(g_self, path, MAX_PATH);
    if (n > 0 && n < MAX_PATH)
    {
        WCHAR *slash = path + n;
        while (slash > path && slash[-1] != L'\\' && slash[-1] != L'/') slash--;
        lstrcpyW(slash, L"dinput8.next.dll");
        if (GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES) g_real = LoadLibraryW(path);
    }
    if (!g_real)
    {
        n = GetSystemDirectoryW(path, MAX_PATH);   /* SysWOW64 for this 32-bit game */
        if (n == 0 || n >= MAX_PATH) return;
        lstrcatW(path, L"\\dinput8.dll");
        g_real = LoadLibraryW(path);
    }
    if (!g_real) return;
    p_Create = GetProcAddress(g_real, "DirectInput8Create");
    p_CanUnload = GetProcAddress(g_real, "DllCanUnloadNow");
    p_GetClass = GetProcAddress(g_real, "DllGetClassObject");
    p_Register = GetProcAddress(g_real, "DllRegisterServer");
    p_Unregister = GetProcAddress(g_real, "DllUnregisterServer");
    p_GetdfJoy = GetProcAddress(g_real, "GetdfDIJoystick");
}

/* ── the forwarded exports (names in dinput8.def) ─────────────────────────────────────────── */

typedef HRESULT (WINAPI *Create_t)(HINSTANCE, DWORD, const void *, void **, void *);
HRESULT WINAPI Proxy_DirectInput8Create(HINSTANCE inst, DWORD ver, const void *riid, void **out, void *outer)
{
    LoadReal();
    if (!p_Create) return E_FAIL;
    return ((Create_t)p_Create)(inst, ver, riid, out, outer);
}
HRESULT WINAPI Proxy_DllCanUnloadNow(void)
{
    LoadReal();
    return p_CanUnload ? ((HRESULT (WINAPI *)(void))p_CanUnload)() : S_FALSE;
}
HRESULT WINAPI Proxy_DllGetClassObject(const void *clsid, const void *riid, void **out)
{
    LoadReal();
    return p_GetClass ? ((HRESULT (WINAPI *)(const void *, const void *, void **))p_GetClass)(clsid, riid, out) : E_FAIL;
}
HRESULT WINAPI Proxy_DllRegisterServer(void)
{
    LoadReal();
    return p_Register ? ((HRESULT (WINAPI *)(void))p_Register)() : E_FAIL;
}
HRESULT WINAPI Proxy_DllUnregisterServer(void)
{
    LoadReal();
    return p_Unregister ? ((HRESULT (WINAPI *)(void))p_Unregister)() : E_FAIL;
}
const void *WINAPI Proxy_GetdfDIJoystick(void)
{
    LoadReal();
    return p_GetdfJoy ? ((const void *(WINAPI *)(void))p_GetdfJoy)() : NULL;
}

/* The REAL dinput8, for the overlay: it detours the real DirectInput8Create, not this stub. */
__declspec(dllexport) HMODULE WINAPI MnRealModule(void)
{
    LoadReal();
    return g_real;
}

/* ── loading the overlay, on the main thread, before the game's code ──────────────────────── */

static DWORD g_mainTid;
static volatile LONG g_booted;

typedef struct { const char *name; void *hook; void **slot; void *orig; } Slot;

static void WINAPI Hk_GetSystemTimeAsFileTime(FILETIME *ft);
static void WINAPI Hk_GetStartupInfoA(STARTUPINFOA *si);
static BOOL WINAPI Hk_GetVersionExA(OSVERSIONINFOA *vi);
static HMODULE WINAPI Hk_GetModuleHandleA(LPCSTR name);
static DWORD WINAPI Hk_GetTickCount(void);
static BOOL WINAPI Hk_QueryPerformanceCounter(LARGE_INTEGER *c);

static Slot g_slots[] = {
    { "GetSystemTimeAsFileTime", (void *)Hk_GetSystemTimeAsFileTime, 0, 0 },
    { "GetStartupInfoA",         (void *)Hk_GetStartupInfoA,         0, 0 },
    { "GetVersionExA",           (void *)Hk_GetVersionExA,           0, 0 },
    { "GetModuleHandleA",        (void *)Hk_GetModuleHandleA,        0, 0 },
    { "GetTickCount",            (void *)Hk_GetTickCount,            0, 0 },
    { "QueryPerformanceCounter", (void *)Hk_QueryPerformanceCounter, 0, 0 },
};
#define NSLOTS (sizeof(g_slots) / sizeof(g_slots[0]))

static void WritePtr(void **at, void *value)
{
    DWORD old;
    if (VirtualProtect(at, sizeof(void *), PAGE_READWRITE, &old))
    {
        *at = value;
        VirtualProtect(at, sizeof(void *), old, &old);
    }
}

/* the exe's import slot of kernel32!name, or NULL */
static void **ExeSlot(const char *name)
{
    BYTE *b = (BYTE *)GetModuleHandleW(NULL);
    IMAGE_NT_HEADERS *nt = (IMAGE_NT_HEADERS *)(b + ((IMAGE_DOS_HEADER *)b)->e_lfanew);
    IMAGE_DATA_DIRECTORY dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    IMAGE_IMPORT_DESCRIPTOR *d;
    if (!dir.VirtualAddress) return NULL;
    for (d = (IMAGE_IMPORT_DESCRIPTOR *)(b + dir.VirtualAddress); d->Name; d++)
    {
        IMAGE_THUNK_DATA *look, *iat;
        if (lstrcmpiA((const char *)(b + d->Name), "KERNEL32.dll") != 0) continue;
        look = (IMAGE_THUNK_DATA *)(b + (d->OriginalFirstThunk ? d->OriginalFirstThunk : d->FirstThunk));
        iat = (IMAGE_THUNK_DATA *)(b + d->FirstThunk);
        for (; look->u1.AddressOfData; look++, iat++)
        {
            if (IMAGE_SNAP_BY_ORDINAL(look->u1.Ordinal)) continue;
            if (lstrcmpA((const char *)((IMAGE_IMPORT_BY_NAME *)(b + look->u1.AddressOfData))->Name, name) == 0)
                return (void **)&iat->u1.Function;
        }
    }
    return NULL;
}

static void ArmSlots(void)
{
    int i;
    for (i = 0; i < (int)NSLOTS; i++)
    {
        void **s = ExeSlot(g_slots[i].name);
        if (!s) continue;
        g_slots[i].slot = s;
        g_slots[i].orig = *s;
        WritePtr(s, g_slots[i].hook);
    }
}

static void *Orig(int i) { return g_slots[i].orig; }

static void Boot(void)
{
    WCHAR dll[MAX_PATH], *args;
    DWORD n;
    int i;
    HMODULE ov;
    if (GetCurrentThreadId() != g_mainTid) return;
    if (InterlockedExchange(&g_booted, 1) != 0) return;
    /* every slot back first: the overlay reads and patches these same import slots itself */
    for (i = 0; i < (int)NSLOTS; i++)
        if (g_slots[i].slot) WritePtr(g_slots[i].slot, g_slots[i].orig);

    LoadReal();
    n = GetEnvironmentVariableW(L"MN_OVERLAY_DLL", dll, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return;
    ov = LoadLibraryW(dll);
    if (!ov) return;
    args = (WCHAR *)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, 32768 * sizeof(WCHAR));
    if (args && GetEnvironmentVariableW(L"MN_OVERLAY_ARGS", args, 32768) == 0) args[0] = 0;
    {
        int (WINAPI *start)(const WCHAR *) = (int (WINAPI *)(const WCHAR *))GetProcAddress(ov, "OverlayStart");
        int (WINAPI *wait)(DWORD) = (int (WINAPI *)(DWORD))GetProcAddress(ov, "OverlayWaitReady");
        if (start) start(args && args[0] ? args : NULL);
        if (wait) wait(15000);   /* its early hooks in before the game goes on */
    }
    /* args stays allocated: OverlayStart copies it, but it costs nothing to keep */
}

static void WINAPI Hk_GetSystemTimeAsFileTime(FILETIME *ft)
{ Boot(); ((void (WINAPI *)(FILETIME *))Orig(0))(ft); }
static void WINAPI Hk_GetStartupInfoA(STARTUPINFOA *si)
{ Boot(); ((void (WINAPI *)(STARTUPINFOA *))Orig(1))(si); }
static BOOL WINAPI Hk_GetVersionExA(OSVERSIONINFOA *vi)
{ Boot(); return ((BOOL (WINAPI *)(OSVERSIONINFOA *))Orig(2))(vi); }
static HMODULE WINAPI Hk_GetModuleHandleA(LPCSTR name)
{ Boot(); return ((HMODULE (WINAPI *)(LPCSTR))Orig(3))(name); }
static DWORD WINAPI Hk_GetTickCount(void)
{ Boot(); return ((DWORD (WINAPI *)(void))Orig(4))(); }
static BOOL WINAPI Hk_QueryPerformanceCounter(LARGE_INTEGER *c)
{ Boot(); return ((BOOL (WINAPI *)(LARGE_INTEGER *))Orig(5))(c); }

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_self = inst;
        DisableThreadLibraryCalls(inst);
        /* only for a game the launcher started: otherwise this is plain dinput8 */
        if (GetEnvironmentVariableW(L"MN_OVERLAY_DLL", NULL, 0) > 0)
        {
            g_mainTid = GetCurrentThreadId();   /* the loader runs on the game's main thread */
            ArmSlots();
        }
    }
    return TRUE;
}
