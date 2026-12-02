using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

namespace MiniNinjas.Overlay.Console;

/// <summary>Read-only trace of the game's Caltrops damage event path.</summary>
internal static unsafe class CaltropsDamage
{
    const uint DAMAGE_INFO_EVENT = 0x9e7134;
    static bool _installed, _hpInstalled, _actorInstalled;
    public static float? Override;
    static int _messages, _lastMessageEvent, _events, _lastEvent, _expectedEvent, _lastSource, _lastKind, _lastDamageBits;
    static int _hpHits, _lastHpDeltaBits, _lastHpCaller, _lastHpControl;
    static int _actorDamageCalls, _lastActorSource, _lastActorParam3, _lastActorType, _lastActorDamageBits, _lastActor;

    public static bool Install()
    {
        if (_installed) return true;
        bool ok = CtxHook.Attach(Mem.Va(0x67f060),
            (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&Observe);
        _installed = ok;
        _hpInstalled = CtxHook.Attach(Mem.Va(0x67cb00),
            (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&ObserveHpDelta);
        _actorInstalled = CtxHook.Attach(Mem.Va(0x5ab4d0),
            (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&ObserveActorDamage);
        Win32.Log($"caltrops damage probes: events={(ok ? "installed" : "failed")}, hp-delta={(_hpInstalled ? "installed" : "failed")}, actor={(_actorInstalled ? "installed" : "failed")}");
        return ok && _hpInstalled && _actorInstalled;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void Observe(Regs* r)
    {
        if (!Mem.Readable(Mem.Va(DAMAGE_INFO_EVENT), 4)) return;
        ushort wanted = (ushort)*(uint*)Mem.Va(DAMAGE_INFO_EVENT);
        ushort eventId = *(ushort*)CtxHook.Arg(r, 1);
        Interlocked.Increment(ref _messages);
        Volatile.Write(ref _lastMessageEvent, eventId);
        Volatile.Write(ref _expectedEvent, wanted);
        if (eventId != wanted) return;
        var payload = (IntPtr)(*(uint*)CtxHook.Arg(r, 2));
        if (payload == IntPtr.Zero || !Mem.Readable(payload, 44)) return;
        Interlocked.Increment(ref _events);
        Volatile.Write(ref _lastEvent, eventId);
        Volatile.Write(ref _lastSource, *(int*)payload);
        Volatile.Write(ref _lastKind, *((int*)payload + 2));
        Volatile.Write(ref _lastDamageBits, BitConverter.SingleToInt32Bits(*((float*)payload + 10)));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void ObserveHpDelta(Regs* r)
    {
        float delta = CtxHook.ArgF(r, 1);
        if (delta >= 0) return;
        Interlocked.Increment(ref _hpHits);
        Volatile.Write(ref _lastHpDeltaBits, BitConverter.SingleToInt32Bits(delta));
        Volatile.Write(ref _lastHpCaller, *(int*)(r->EspAtSave + 4));
        Volatile.Write(ref _lastHpControl, unchecked((int)r->Ecx));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void ObserveActorDamage(Regs* r)
    {
        var packet = (IntPtr)(*(uint*)CtxHook.Arg(r, 1));
        if (packet == IntPtr.Zero || !Mem.Readable(packet, 44)) return;
        Interlocked.Increment(ref _actorDamageCalls);
        Volatile.Write(ref _lastActorSource, *(int*)packet);
        Volatile.Write(ref _lastActorType, *((int*)packet + 2));
        Volatile.Write(ref _lastActorParam3, *((int*)packet + 3));
        Volatile.Write(ref _lastActorDamageBits, BitConverter.SingleToInt32Bits(*((float*)packet + 10)));
        Volatile.Write(ref _lastActor, unchecked((int)r->Ecx));
        if (*((int*)packet + 2) == 14 && Override is float damage)
            *((float*)packet + 10) = damage;
    }

    public static string[] StatusLines
    {
        get
        {
            float damage = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastDamageBits));
            float hpDelta = BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastHpDeltaBits));
            string setting = Override is float value ? $"override={value:0.##}" : "override=game default";
            return [
                $"Caltrops {setting}; template candidate=20; probes E/H/A={(_installed ? "on" : "FAIL")}/{(_hpInstalled ? "on" : "FAIL")}/{(_actorInstalled ? "on" : "FAIL")}",
                $"Actor calls={Volatile.Read(ref _actorDamageCalls)}; type={Volatile.Read(ref _lastActorType)}; dmg={BitConverter.Int32BitsToSingle(Volatile.Read(ref _lastActorDamageBits)):0.##}",
                $"src=0x{Volatile.Read(ref _lastActorSource):x}; aux=0x{Volatile.Read(ref _lastActorParam3):x}; victim=0x{Volatile.Read(ref _lastActor):x}",
                $"HP calls={Volatile.Read(ref _hpHits)}; delta={hpDelta:0.##}; ret=0x{Volatile.Read(ref _lastHpCaller):x}",
                $"Event calls={Volatile.Read(ref _messages)}; last=0x{Volatile.Read(ref _lastMessageEvent):x}; info=0x{Volatile.Read(ref _expectedEvent):x}",
                $"Packets={Volatile.Read(ref _events)}; id=0x{Volatile.Read(ref _lastEvent):x}; src=0x{Volatile.Read(ref _lastSource):x}; kind={Volatile.Read(ref _lastKind)}; dmg={damage:0.##}"
            ];
        }
    }

    public static void LogStatus()
    {
        foreach (var line in StatusLines) DevConsole.Log(line);
    }

    public static void Reset() => Override = null;
}
