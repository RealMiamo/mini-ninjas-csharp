#include "native.h"
#include <stdarg.h>
#include <stdio.h>

static intptr_t g_base = 0x400000;
static void(__cdecl* g_log)(const char*);

void __cdecl mn_start(intptr_t base, void(__cdecl* log)(const char*))
{
    g_base = base;
    g_log = log;
}

void* Va(uint32_t shippedAddress) { return reinterpret_cast<void*>(g_base + static_cast<intptr_t>(shippedAddress) - 0x400000); }

bool Readable(const void* at, size_t bytes)
{
    const uintptr_t from = reinterpret_cast<uintptr_t>(at);
    if (from < 0x10000 || from > 0xfffeffffu - bytes) return false;
    for (uintptr_t p = from; p < from + bytes;)
    {
        MEMORY_BASIC_INFORMATION m;
        if (!VirtualQuery(reinterpret_cast<void*>(p), &m, sizeof m) || m.State != MEM_COMMIT || (m.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return false;
        p = reinterpret_cast<uintptr_t>(m.BaseAddress) + m.RegionSize;
    }
    return true;
}

void Log(const char* format, ...)
{
    if (!g_log) return;
    char text[512];
    va_list more;
    va_start(more, format);
    _vsnprintf_s(text, sizeof text, _TRUNCATE, format, more);
    va_end(more);
    g_log(text);
}
