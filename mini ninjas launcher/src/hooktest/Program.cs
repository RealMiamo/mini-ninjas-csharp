using US = MiniNinjas.Overlay.Console.UserSave;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MiniNinjas.Overlay.Hooking;

// Self-test for the hook engine. A length decoder that is quietly wrong is worse than none:
// it produces a detour that works on the functions you tried and kills the process on the rest.
unsafe class Program
{
    static int _fail;

    static void Len(string hex, int want)
    {
        var bytes = hex.Split(' ').Select(h => Convert.ToByte(h, 16)).ToArray();
        fixed (byte* p = bytes)
        {
            int got = Ldasm.Length(p);
            bool ok = got == want;
            if (!ok) _fail++;
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} len({hex,-26}) = {got}, want {want}");
        }
    }

    static void Steal(string hex, int want, string note)
    {
        var bytes = hex.Split(' ').Select(h => Convert.ToByte(h, 16)).ToArray();
        fixed (byte* p = bytes)
        {
            int got = Ldasm.SafeSteal(p, 5);
            bool ok = got == want;
            if (!ok) _fail++;
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} steal({hex,-26}) = {got}, want {want}   {note}");
        }
    }

    [DllImport("kernel32.dll")] static extern uint GetTickCount();

    static IntPtr _origTick;
    static int _hits;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    static uint TickDetour()
    {
        _hits++;
        return ((delegate* unmanaged[Stdcall]<uint>)_origTick)() + 1000;
    }

    static int Main(string[] args)
    {
        if (args is ["online", var server]) return OnlineTests.Live(server);
        if (args is ["draw"]) return DrawTests.Run();
        Console.WriteLine("== instruction lengths ==");
        Len("6a 14", 2);                               // push 0x14
        Len("b8 89 de 4e 65", 5);                      // mov eax, imm32
        Len("e8 95 e3 01 00", 5);                      // call rel32
        Len("8b ff", 2);                               // mov edi, edi
        Len("55", 1);                                  // push ebp
        Len("8b ec", 2);                               // mov ebp, esp
        Len("83 ec 20", 3);                            // sub esp, 0x20
        Len("8b 45 08", 3);                            // mov eax, [ebp+8]
        Len("89 4d fc", 3);                            // mov [ebp-4], ecx
        Len("68 44 33 22 11", 5);                      // push imm32
        Len("ff 75 08", 3);                            // push [ebp+8]
        Len("64 a1 00 00 00 00", 6);                   // mov eax, fs:[0]
        Len("66 8b 45 08", 4);                         // mov ax, [ebp+8]  (66 prefix)
        Len("c7 45 fc 00 00 00 00", 7);                // mov dword [ebp-4], 0
        Len("f7 d8", 2);                               // neg eax  (grp3 /3, no imm)
        Len("f7 c0 01 00 00 00", 6);                   // test eax, imm32 (grp3 /0)
        Len("0f b6 45 08", 4);                         // movzx eax, byte [ebp+8]
        Len("0f 84 11 22 33 44", 6);                   // jz rel32
        Len("8b 04 8d 00 00 00 00", 7);                // mov eax,[ecx*4+disp32] (SIB, no base)
        Len("c2 08 00", 3);                            // ret 8

        Console.WriteLine();
        Console.WriteLine("== how many bytes a detour may safely steal (needs >= 5) ==");
        Steal("6a 14 b8 89 de 4e 65 e8 95", 7, "the real d3d9 EndScene prologue");
        Steal("8b ff 55 8b ec 83 ec 20", 5, "classic hotpatch prologue");
        Steal("55 8b ec 83 ec 20", 6, "push ebp; mov ebp,esp; sub esp,20");
        Steal("e9 11 22 33 44 90", 0, "starts with jmp rel32 -> REFUSED (correct)");
        Steal("e8 11 22 33 44 90", 0, "starts with call rel32 -> REFUSED (correct)");
        Steal("74 05 55 8b ec 90", 0, "starts with jz rel8 -> REFUSED (correct)");

        Console.WriteLine();
        Console.WriteLine("== live detour on a real function ==");
        var k32 = GetModuleHandleW("kernel32.dll");
        var tick = GetProcAddress(k32, "GetTickCount");
        Console.WriteLine($"  GetTickCount at 0x{tick:x}");
        uint before = GetTickCount();
        delegate* unmanaged[Stdcall]<uint> d = &TickDetour;
        _origTick = Detour.Install(tick, (IntPtr)d);
        if (_origTick == IntPtr.Zero)
        {
            Console.WriteLine("  FAIL could not install (prologue refused)");
            _fail++;
        }
        else
        {
            uint hooked = GetTickCount();
            bool called = _hits > 0;
            bool shifted = hooked >= before + 1000;
            if (!called || !shifted) _fail++;
            Console.WriteLine($"  {(called ? "ok  " : "FAIL")} detour ran ({_hits} hit(s))");
            Console.WriteLine($"  {(shifted ? "ok  " : "FAIL")} trampoline returned the real value (+1000 applied)");
            Detour.Remove(tick);
            uint after = GetTickCount();
            bool restored = after < before + 1000;
            if (!restored) _fail++;
            Console.WriteLine($"  {(restored ? "ok  " : "FAIL")} unhooked cleanly");
        }


        Console.WriteLine();
        Console.WriteLine("== register-context hook (what Frida's this.context gives) ==");
        // GetSystemMetrics(int) is stdcall with one stack argument and a pure, deterministic
        // result, so overriding the argument is checkable against a value read beforehand.
        //
        // ⚠ NOT SetLastError, AND NOT ANYTHING THE RUNTIME USES ITSELF. The first attempt hooked
        // SetLastError, which .NET calls on every P/Invoke transition - so the callback re-entered
        // managed code while a thread was still mid-transition and the process died with "attempted
        // to call a UnmanagedCallersOnly method from managed code". That is a property of the
        // TARGET, not of the stub: inside the game these hooks sit on engine functions the runtime
        // knows nothing about.
        var u32 = GetModuleHandleW("user32.dll");
        var gsm = GetProcAddress(u32, "GetSystemMetrics");
        Console.WriteLine($"  GetSystemMetrics at 0x{gsm:x}");
        int wantW = GetSystemMetrics(0), wantH = GetSystemMetrics(1);
        if (!CtxHook.Attach(gsm, (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&CtxSpy))
        {
            Console.WriteLine("  FAIL could not attach (prologue refused)");
            _fail++;
        }
        else
        {
            _ctxSeen = 0xffffffff; _ctxForce = -1;
            int gotW = GetSystemMetrics(0);
            bool read = _ctxSeen == 0;
            bool through = gotW == wantW;
            if (!read) _fail++;
            if (!through) _fail++;
            Console.WriteLine($"  {(read ? "ok  " : "FAIL")} argument 1 read as {(int)_ctxSeen}, want 0");
            Console.WriteLine($"  {(through ? "ok  " : "FAIL")} function still returns the real value ({gotW}, want {wantW})");

            _ctxForce = 1;                       // rewrite SM_CXSCREEN into SM_CYSCREEN
            int swapped = GetSystemMetrics(0);
            bool wrote = swapped == wantH && wantH != wantW;
            if (!wrote) _fail++;
            Console.WriteLine($"  {(wrote ? "ok  " : "FAIL")} argument 1 overridden -> got {swapped}, want {wantH}");

            bool sane = _ctxSane;
            if (!sane) _fail++;
            Console.WriteLine($"  {(sane ? "ok  " : "FAIL")} register block captured (saved esp + flags look real)");

            _ctxForce = -1;
            Detour.Remove(gsm);
            bool restored = GetSystemMetrics(0) == wantW;
            if (!restored) _fail++;
            Console.WriteLine($"  {(restored ? "ok  " : "FAIL")} unhooked cleanly");
        }


        Console.WriteLine();
        Console.WriteLine("== globalUserSaveFile round-trip ==");
        // ⚠ THIS WRITES THE USER'S REAL SETTINGS FILE, shared with the Python launcher, so the
        // thing that actually matters is that keys this build knows nothing about survive a write.
        // The sample below is a verbatim copy of a real file, including the nested array values
        // that a naive line-based parser mangles.
        const string sample = """
        {
          "binds": {},
          "shading_on": false,
          "player_pos_overlay": true,
          "player_pos_off": 1112,
          "platform_pos": [
            -11542.2998047,
            2105.1000977,
            1054.3699951
          ],
          "platform_prim": 14219,
          "spawn_point": [
            -10032.19,
            2205,
            2683.14
          ],
          "input_scan_ms": 40109,
          "pov": 500
        }
        """;
        var dir = Path.Combine(Path.GetTempPath(), "mn_save_test_" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "globalUserSaveFile");
        File.WriteAllText(file, sample);

        bool parsed = US.LoadFrom(file);
        if (!parsed) _fail++;
        Console.WriteLine($"  {(parsed ? "ok  " : "FAIL")} the file parsed");

        bool readPov = US.Num("pov") == 500f;
        bool readBool = US.Bool("shading_on") == false;
        bool readArr = (US.Raw("platform_pos") ?? "").StartsWith("[");
        if (!readPov) _fail++;
        if (!readBool) _fail++;
        if (!readArr) _fail++;
        Console.WriteLine($"  {(readPov ? "ok  " : "FAIL")} pov read as 500");
        Console.WriteLine($"  {(readBool ? "ok  " : "FAIL")} shading_on read as false");
        Console.WriteLine($"  {(readArr ? "ok  " : "FAIL")} the multi-line array survived as one value");

        US.Set("fov", "90");
        US.Set("pov", "1200");
        US.Set("binds", "{ \"pageup\": \"pov +50\" }");
        US.Flush();

        var saved = File.ReadAllText(file);
        bool keptPlatform = saved.Contains("platform_prim") && saved.Contains("14219");
        bool keptSpawn = saved.Contains("spawn_point") && saved.Contains("-10032.19");
        bool keptScan = saved.Contains("input_scan_ms") && saved.Contains("40109");
        bool wroteFov = saved.Contains("\"fov\": 90");
        bool wrotePov = saved.Contains("\"pov\": 1200") && !saved.Contains("\"pov\": 500");
        bool wroteBind = saved.Contains("pageup") && saved.Contains("pov +50");
        foreach (var b in new[] { keptPlatform, keptSpawn, keptScan, wroteFov, wrotePov, wroteBind })
            if (!b) _fail++;
        Console.WriteLine($"  {(keptPlatform ? "ok  " : "FAIL")} platform_prim preserved");
        Console.WriteLine($"  {(keptSpawn ? "ok  " : "FAIL")} spawn_point preserved");
        Console.WriteLine($"  {(keptScan ? "ok  " : "FAIL")} input_scan_ms preserved");
        Console.WriteLine($"  {(wroteFov ? "ok  " : "FAIL")} fov written");
        Console.WriteLine($"  {(wrotePov ? "ok  " : "FAIL")} pov replaced, not duplicated");
        Console.WriteLine($"  {(wroteBind ? "ok  " : "FAIL")} binds written in the launcher's shape");

        // and it must still be parseable by the same code that wrote it
        bool reparsed = US.LoadFrom(file) && US.Num("fov") == 90f
                        && (US.Raw("platform_pos") ?? "").StartsWith("[");
        if (!reparsed) _fail++;
        Console.WriteLine($"  {(reparsed ? "ok  " : "FAIL")} the written file reads back");
        try { Directory.Delete(dir, true); } catch { }


        Console.WriteLine();
        Console.WriteLine("== .tpf container ==");
        // Ground truth from the proven Python reader (scripts/python/tpf_reader.py), so this
        // compares against a known-good decode rather than checking the port against itself.
        // Forward slashes throughout: Windows accepts them and they survive every quoting layer.
        const string tpfBase = "F:/SteamLibrary/steamapps/common/mini claude/apps/python/"
            + "magic mod launcher/released versions/Mini Ninjas Magic Mod launcher V.1.7/ModdedGame";
        (string Path, uint Hash, string File, int Len)[] want =
        [
            ("Hiro Gray Camo/Hiro Gray Camo.tpf", 0xae8a6f66, "NINJA.EXE_0xAE8A6F66.png", 180932),
            ("mods/cobblestone.tpf",              0xe1bffc33, "NINJA.EXE_0xE1BFFC33.png", 13399),
            ("mods/bloe rock.tpf",                0xe7502a0e, "NINJA.EXE_0xE7502A0E.png", 100049),
        ];
        foreach (var w in want)
        {
            var full = tpfBase + "/" + w.Path;
            if (!File.Exists(full)) { Console.WriteLine($"  skip (not here) {w.Path}"); _fail++; continue; }
            var got = MiniNinjas.Overlay.Tpf.TpfFile.Read(full);
            bool one = got.Count == 1;
            bool hash = got.ContainsKey(w.Hash);
            bool name = hash && got[w.Hash].FileName == w.File;
            bool len = hash && got[w.Hash].Data.Length == w.Len;
            bool png = hash && got[w.Hash].Data.Length > 4 && got[w.Hash].Data[0] == 0x89
                       && got[w.Hash].Data[1] == (byte)'P';
            foreach (var b in new[] { one, hash, name, len, png }) if (!b) _fail++;
            Console.WriteLine($"  {(one && hash && name && len && png ? "ok  " : "FAIL")} " +
                              $"{System.IO.Path.GetFileName(w.Path),-24} entries={got.Count} " +
                              $"hash={(hash ? "yes" : "NO")} name={(name ? "yes" : "NO")} " +
                              $"bytes={(hash ? got[w.Hash].Data.Length : -1)}/{w.Len} png={(png ? "yes" : "NO")}");
        }

        // ⚠ AND THE ZIP-WRAPPED CASE, which is what Browse actually downloads: GameBanana serves
        // "Hiro Gray Camo" as a zip containing "Hiro Gray Camo/Hiro Gray Camo.tpf".
        var wrapped = "%USERPROFILE%/AppData/Local/Temp/claude/f--SteamLibrary-steamapps-common-mini-claude/bed1f8ed-47a3-4f71-891f-df9ab429d2c8/scratchpad/gb_test.zip";
        if (File.Exists(wrapped))
        {
            var got = MiniNinjas.Overlay.Tpf.TpfFile.Read(wrapped);
            bool ok1 = got.Count == 1 && got.ContainsKey(0xae8a6f66)
                       && got[0xae8a6f66].Data.Length == 180932;
            if (!ok1) _fail++;
            Console.WriteLine($"  {(ok1 ? "ok  " : "FAIL")} zip-wrapped .tpf unwrapped, entries={got.Count}");
        }
        else { Console.WriteLine("  skip (no wrapped sample)"); }

        Console.WriteLine();
        Console.WriteLine("== PNG decode ==");
        // Ground truth from PIL on the very same bytes. The three cover colour type 2 (truecolour)
        // and type 3 (palette), which take different paths through the decoder.
        const string pngDir = "%USERPROFILE%/AppData/Local/Temp/claude/"
            + "f--SteamLibrary-steamapps-common-mini-claude/"
            + "bed1f8ed-47a3-4f71-891f-df9ab429d2c8/scratchpad/tpf";
        (string Name, int W, int H, (int X, int Y, int R, int G, int B)[] Px)[] pngs =
        [
            ("ae8a6f66.png", 1024, 512,
                [(0, 0, 187, 165, 149), (512, 256, 58, 58, 58), (1023, 511, 57, 57, 57)]),
            ("e1bffc33.png", 256, 256,
                [(0, 0, 109, 109, 109), (128, 128, 161, 161, 161), (255, 255, 109, 109, 109)]),
            ("e7502a0e.png", 256, 256,
                [(0, 0, 187, 195, 184), (128, 128, 190, 199, 181), (255, 255, 186, 190, 172)]),
        ];
        foreach (var t in pngs)
        {
            var pngFile = pngDir + "/" + t.Name;
            if (!File.Exists(pngFile)) { Console.WriteLine($"  skip (not here) {t.Name}"); _fail++; continue; }
            var bgra = MiniNinjas.Overlay.Tpf.Png.Decode(File.ReadAllBytes(pngFile), out int w, out int h);
            if (bgra is null) { Console.WriteLine($"  FAIL {t.Name} did not decode"); _fail++; continue; }
            bool dims = w == t.W && h == t.H;
            if (!dims) _fail++;
            Console.WriteLine($"  {(dims ? "ok  " : "FAIL")} {t.Name} {w}x{h}, want {t.W}x{t.H}");
            foreach (var q in t.Px)
            {
                int o = (q.Y * w + q.X) * 4;
                // the decoder emits BGRA, which is the byte order D3D's A8R8G8B8 expects
                int b = bgra[o], g = bgra[o + 1], r = bgra[o + 2];
                bool hit = r == q.R && g == q.G && b == q.B;
                if (!hit) _fail++;
                Console.WriteLine($"    {(hit ? "ok  " : "FAIL")} ({q.X},{q.Y}) = {r},{g},{b}" +
                                  $"  want {q.R},{q.G},{q.B}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("== DXT1 encode ==");
        // Byte-for-byte against the proven Python encoder on the same decoded pixels, at native
        // size so no resampling is involved and any difference is the compressor's alone.
        foreach (var nm in new[] { "e1bffc33", "e7502a0e" })
        {
            var src = pngDir + "/" + nm + ".png";
            var refFile = pngDir + "/" + nm + ".dxt1";
            if (!File.Exists(src) || !File.Exists(refFile))
            { Console.WriteLine($"  skip (not here) {nm}"); _fail++; continue; }

            var bgra = MiniNinjas.Overlay.Tpf.Png.Decode(File.ReadAllBytes(src), out int w, out int h);
            if (bgra is null) { Console.WriteLine($"  FAIL {nm} png"); _fail++; continue; }
            var mine = MiniNinjas.Overlay.Tpf.Encode.Dxt1(bgra, w, h);
            var theirs = File.ReadAllBytes(refFile);

            bool size = mine.Length == theirs.Length;
            int diff = 0, firstAt = -1;
            if (size)
                for (int i = 0; i < mine.Length; i++)
                    if (mine[i] != theirs[i]) { diff++; if (firstAt < 0) firstAt = i; }
            bool same = size && diff == 0;
            if (!same) _fail++;
            Console.WriteLine($"  {(same ? "ok  " : "FAIL")} {nm} {mine.Length}/{theirs.Length} bytes" +
                              (same ? ", identical" : $", {diff} differing (first at {firstAt})"));
        }

        Console.WriteLine();
        Console.WriteLine("== nested preset objects (entity_presets) ==");
        // The legacy shading presets are an object OF objects, which needs one more level of
        // parsing than a flat key does - and a wrong level here silently imports nothing.
        var pdir = Path.Combine(Path.GetTempPath(), "mn_preset_test_" + Environment.ProcessId);
        Directory.CreateDirectory(pdir);
        var pfile = Path.Combine(pdir, "globalUserSaveFile");
        File.WriteAllText(pfile, """
        {
          "pov": 500,
          "entity_presets": {
            "Soft": { "v4SpecularPower": 18, "fRimLightPower": 6.5 },
            "Harsh": { "v4SpecularPower": 100, "fRimLightPower": 32 }
          },
          "entity_preset_active": "Soft",
          "shading_on": true
        }
        """);
        US.LoadFrom(pfile);
        var sets = US.Object("entity_presets");
        bool two = sets.Count == 2;
        if (!two) _fail++;
        Console.WriteLine($"  {(two ? "ok  " : "FAIL")} two presets found ({sets.Count})");
        if (two)
        {
            var soft = US.ObjectIn(sets[0].Value);
            bool nm = sets[0].Key == "Soft";
            bool spec = soft.Any(k => k.Key == "v4SpecularPower" && k.Value == "18");
            bool rim = soft.Any(k => k.Key == "fRimLightPower" && k.Value == "6.5");
            foreach (var b in new[] { nm, spec, rim }) if (!b) _fail++;
            Console.WriteLine($"  {(nm ? "ok  " : "FAIL")} first is \"Soft\" (got \"{sets[0].Key}\")");
            Console.WriteLine($"  {(spec ? "ok  " : "FAIL")} its specular is 18");
            Console.WriteLine($"  {(rim ? "ok  " : "FAIL")} its rim is 6.5");
        }
        bool act = US.Unquote(US.Raw("entity_preset_active") ?? "") == "Soft";
        bool on = US.Bool("shading_on") == true;
        bool kept = US.Num("pov") == 500f;
        foreach (var b in new[] { act, on, kept }) if (!b) _fail++;
        Console.WriteLine($"  {(act ? "ok  " : "FAIL")} active preset reads as Soft");
        Console.WriteLine($"  {(on ? "ok  " : "FAIL")} shading_on reads as true");
        Console.WriteLine($"  {(kept ? "ok  " : "FAIL")} an unrelated key still reads (pov 500)");
        try { Directory.Delete(pdir, true); } catch { }

        Console.WriteLine();
        Console.WriteLine("== the session protocol, as the server really writes it ==");
        MpTests.Protocol();

        Console.WriteLine();
        Console.WriteLine("== what the launcher tells a copy to be ==");
        MpTests.StartupOptions();
        _fail += MpTests.Fail;
        OnlineTests.Reading();
        OnlineTests.Rate();
        _fail += OnlineTests.Fail;
        SamuraiTrackTests.All();
        _fail += SamuraiTrackTests.Fail;

        Console.WriteLine();
        MidHook();
        Console.WriteLine(_fail == 0 ? "ALL PASS" : $"{_fail} FAILURE(S)");
        return _fail;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string n);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr GetProcAddress(IntPtr m, [MarshalAs(UnmanagedType.LPStr)] string n);

    // ── a hook in the MIDDLE of a function: the tail of ZFFActor::OnDamageInfo (EnemyHits, 0x5ab80b) ──
    static uint _midEsi, _midEbp; static float _midF; static int _midN;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void MidSpy(Regs* r)
    {
        _midN++; _midEsi = r->Esi; _midEbp = r->Ebp;
        _midF = ((delegate* unmanaged[Cdecl]<float>)_fld)();       // the game's GetHitpoints answers in ST0 too
    }
    static IntPtr _fld;

    static void MidHook()
    {
        Console.WriteLine("\n-- hook in the middle of a function (the hit's tail) --");
        var word = (ushort*)Mem.Alloc(16); *word = 0xbeef;
        var f = (byte*)Mem.Alloc(16); int k = 0;                    // fld1; ret
        f[k++] = 0xd9; f[k++] = 0xe8; f[k++] = 0xc3;
        Mem.MakeExecutable((IntPtr)f, k); _fld = (IntPtr)f;
        byte[] code =
        [
            0x55, 0x56, 0x57,                                       // push ebp / esi / edi
            0x8b, 0x6c, 0x24, 0x10, 0x8b, 0x74, 0x24, 0x14,         // ebp = arg 1 (the samurai), esi = arg 2 (the hit)
            0xd9, 0xee, 0xd8, 0x5e, 0x28, 0xdf, 0xe0, 0xf6, 0xc4, 0x05,   // fldz; fcomp [esi+28]; fnstsw ax; test ah,5
            0x7a, 0x02, 0x90, 0x90,                                 // jp +2 (no damage: no flash) ; the flash
            0x0f, 0xb7, 0x05, 0, 0, 0, 0,                           // movzx eax, word [abs]   <- the hook, and the jump's target
            0x5f, 0x5e, 0x5d, 0xc2, 0x08, 0x00,                     // pop edi / esi / ebp; ret 8
        ];
        var p = (byte*)Mem.Alloc(64);
        for (int i = 0; i < code.Length; i++) p[i] = code[i];
        int at = Array.IndexOf(code, (byte)0x0f);
        *(uint*)(p + at + 3) = (uint)(nint)word;
        Mem.MakeExecutable((IntPtr)p, code.Length);
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint>)p;
        var info = (float*)Mem.Alloc(0x40);
        bool ok = CtxHook.Attach((IntPtr)(p + at), (IntPtr)(delegate* unmanaged[Cdecl]<Regs*, void>)&MidSpy);
        Say(ok, "attached");
        if (!ok) return;
        foreach (float dmg in new[] { 24f, 0f, 24f })
        {
            info[10] = dmg; _midN = 0; _midEsi = _midEbp = 0; _midF = 0;
            uint got = 0;
            for (int i = 0; i < 2000; i++) got = fn((IntPtr)0x12345, (IntPtr)info);      // 2000: an x87 stack that leaks shows
            Say(got == 0xbeef && _midN == 2000 && _midEbp == 0x12345 && _midEsi == (uint)(nint)info && _midF == 1f,
                $"damage {dmg}: called {_midN}x, the hit and the samurai read, the function goes on ({got:x})");
        }
    }
    static void Say(bool ok, string what) { if (!ok) _fail++; Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}"); }

    // ── the register-context hook's spy ──────────────────────────────────────────────────────
    static uint _ctxSeen;
    static int _ctxForce = -1;
    static bool _ctxSane;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void CtxSpy(Regs* r)
    {
        _ctxSeen = *(uint*)CtxHook.Arg(r, 1);
        // the saved block must look like a real register set, not zeroes or junk from a bad esp
        _ctxSane = r->EspAtSave > 0x1000 && (r->EFlags & 0x2) == 0x2;   // bit 1 reads as 1 on x86
        if (_ctxForce >= 0) *(int*)CtxHook.Arg(r, 1) = _ctxForce;
    }

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int index);
}
