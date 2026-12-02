using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MiniNinjas.Overlay.Hooking;

/// <summary>
/// The registers a hooked function was entered with, and its stack arguments.
/// </summary>
/// <remarks>
/// Laid out to match what <c>PUSHAD</c> writes, so the stub needs no marshalling: the callback is
/// handed a pointer straight into the saved block. Writing a field here therefore CHANGES the
/// register, because <c>POPAD</c> reads the same bytes back on the way out — which is the whole
/// point. Forcing a value onto an argument is how the engine is stopped from resetting the FOV.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct Regs
{
    public uint Edi, Esi, Ebp, EspAtSave, Ebx, Edx, Ecx, Eax, EFlags;
}

/// <summary>
/// An inline hook that gives the callback the processor state, the way Frida's
/// <c>Interceptor.attach</c> does with <c>this.context</c>.
/// </summary>
/// <remarks>
/// <see cref="Detour"/> can only hook a function whose signature is known, because it calls the
/// original through a typed pointer — get the arity wrong and the stack is wrecked. Most of the
/// console's 65 hook sites are on engine functions whose arity nobody knows; they only want to
/// read <c>ecx</c> (the <c>this</c>) or poke a stack argument, then let the function run normally.
/// <para>
/// So this builds a stub, in machine code, that is signature-agnostic:
/// </para>
/// <code>
///   pushfd                  ; flags
///   pushad                  ; EDI ESI EBP ESP EBX EDX ECX EAX
///   push esp                ; -> the saved block = the Regs pointer
///   call &lt;managed callback&gt;  ; cdecl, one argument
///   add esp, 4
///   popad                   ; registers back, INCLUDING anything the callback changed
///   popfd
///   jmp &lt;trampoline&gt;        ; the displaced prologue, then back into the function
/// </code>
/// <para>
/// ⚠ THE CALLBACK MUST NOT DISTURB THE STACK ARGUMENTS, and it must be cdecl: the stub cleans up
/// the one argument itself. It also must not throw — an exception unwinding through hand-written
/// machine code with a half-restored register set does not produce a diagnosable crash.
/// </para>
/// <para>
/// Stack arguments are reached through <see cref="Arg"/>: at entry <c>esp</c> held the return
/// address, so argument 1 sits one slot past it. The saved <c>esp</c> is four bytes below entry
/// (the <c>pushfd</c>), which is where the +4 in <see cref="Arg"/> comes from.
/// </para>
/// </remarks>
internal static unsafe class CtxHook
{

    /// <summary>Address of stack argument <paramref name="n"/> (1-based) for this call.</summary>
    public static IntPtr Arg(Regs* r, int n) => (IntPtr)(r->EspAtSave + 4 + 4u * (uint)n);

    /// <summary>Read a stack argument as a float.</summary>
    public static float ArgF(Regs* r, int n) => *(float*)Arg(r, n);

    /// <summary>Overwrite a stack argument with a float, before the function sees it.</summary>
    public static void SetArgF(Regs* r, int n, float v) => *(float*)Arg(r, n) = v;

    /// <summary>
    /// Hook <paramref name="target"/> so <paramref name="callback"/> runs first with the registers.
    /// </summary>
    /// <remarks>
    /// ⚠ THE CALLBACK IS A RAW FUNCTION POINTER, NOT A DELEGATE, AND IT MUST BE CDECL:
    /// <code>
    ///   [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    ///   static void Mine(Regs* r) { ... }
    ///   CtxHook.Attach(addr, (IntPtr)(delegate* unmanaged[Cdecl]&lt;Regs*, void&gt;)&amp;Mine);
    /// </code>
    /// A managed delegate put through <c>GetFunctionPointerForDelegate</c> is wrong twice over: the
    /// thunk it produces is STDCALL, so the callee pops the argument that the stub also pops and
    /// the stack ends up four bytes out - which then corrupts the register set POPAD restores. The
    /// stub cleans up its own argument, so the callback must not.
    /// </remarks>
    /// <returns>True when the hook went in; false leaves the function untouched.</returns>
    public static bool Attach(IntPtr target, IntPtr callback)
    {
        if (target == IntPtr.Zero || callback == IntPtr.Zero) return false;
        var cbPtr = callback;

        var stub = Mem.Alloc(64);
        if (stub == IntPtr.Zero) return false;

        // The trampoline must exist before the stub's exit jump can be written, and the target
        // must not be redirected until the stub is finished - hence the two phases.
        var tramp = Detour.Prepare(target, out var pending);
        if (tramp == IntPtr.Zero) return false;

        var p = (byte*)stub;
        int i = 0;
        p[i++] = 0x9c;                                   // pushfd
        p[i++] = 0x60;                                   // pushad
        p[i++] = 0x54;                                   // push esp
        p[i++] = 0xb8;                                   // mov eax, <cb>
        *(uint*)(p + i) = (uint)cbPtr; i += 4;
        p[i++] = 0xff; p[i++] = 0xd0;                    // call eax
        p[i++] = 0x83; p[i++] = 0xc4; p[i++] = 0x04;     // add esp, 4
        p[i++] = 0x61;                                   // popad
        p[i++] = 0x9d;                                   // popfd
        p[i++] = 0xe9;                                   // jmp <tramp>
        *(int*)(p + i) = (int)((nint)tramp - ((nint)stub + i + 4)); i += 4;

        return Mem.MakeExecutable(stub, i) && Detour.Commit(pending, stub);
    }
}
