using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MiniNinjas.Mods;
using MiniNinjas.Studio.IO;

namespace MiniNinjas.Studio.Ava;

public partial class StudioWindow
{
    /// <summary>
    /// <c>--audio-swap-test &lt;folder&gt;</c>: new sounds dropped on the game's the way Explorer drops them (the same events),
    /// with the volume at 0; what happened goes to the error log. Files to try from <c>&lt;folder&gt;/in</c>; it writes in
    /// <c>&lt;folder&gt;/out</c>, which must not be there yet.
    /// </summary>
    async Task AudioSwapTest(string dir)
    {
        var log = new List<string>();
        int bad = 0;
        void Ok(bool ok, string what) { if (!ok) bad++; log.Add((ok ? "ok   " : "BAD  ") + what); }
        async Task Until(Func<bool> f, int ms = 8000) { for (var c = Stopwatch.StartNew(); !f() && c.ElapsedMilliseconds < ms;) await Task.Delay(10); }
        string Said() => (_toast?.Child as TextBlock)?.Text ?? "";
        try
        {
            string inDir = Path.Combine(dir, "in"), outDir = Path.Combine(dir, "out");
            if (Directory.Exists(outDir)) { Ok(false, "the out folder is there already"); return; }
            Directory.CreateDirectory(outDir);
            // pictures of how it looks, drawn by the studio itself (nothing on the screen is touched)
            async Task Shot(string name)
            {
                await Task.Delay(150);
                using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)Bounds.Width, (int)Bounds.Height));
                bmp.Render(this);
                Directory.CreateDirectory(Path.Combine(outDir, "shots"));
                bmp.Save(Path.Combine(outDir, "shots", name + ".png"));
            }
            ShowMode("audio");
            _player.Volume = 0;
            await Until(() => _sounds is not null && _sTree.Count > 0, 30000);
            _sAuto.IsChecked = false;
            _sLanguage.SelectedIndex = 0;
            static Pcm Tone(int ch, int rate, double sec, double hz)
            {
                int n = (int)(rate * sec); var d = new short[n * ch];
                for (int i = 0; i < n; i++) for (int c = 0; c < ch; c++) d[i * ch + c] = (short)(9000 * Math.Sin(2 * Math.PI * hz * (c + 1) * i / rate));
                return new Pcm(d, ch, rate);
            }
            string Put(string name, Pcm p) { var f = Path.Combine(outDir, name); File.WriteAllBytes(f, Wav.Write(p)); return f; }
            var tone = Put("my tone.wav", Tone(2, 48000, 1.2, 440));
            var four = Put("four minutes.wav", Tone(2, 44100, 240, 300));

            var whoosh = _sounds!.First(s => s.Name.Equals("SFX/Movement/Whoosh/Whoosh_001.wav", StringComparison.OrdinalIgnoreCase));
            var clash = _sounds!.First(s => s.Title == "SwordClashes_01");
            var koto = _sounds!.First(s => s.Title == "KotoStrum_001");
            var never = _sounds!.First(Never);
            Ok(!whoosh.Streamed && !clash.Streamed && koto.Streamed && Never(never), $"sounds to try: {whoosh.Title} ({whoosh.Data("").Channels} ch), {clash.Title} ({clash.Data("").Channels} ch), {koto.Title} (streamed), {never.Title} (never played)");

            async Task<Control> RowOf(GameSound s)
            {
                _sFolders.SelectedIndex = 0; _sSearch.Text = s.Title.Replace('_', ' '); await Task.Delay(80);
                int i = _sShown.IndexOf(s); _sList.ScrollIntoView(i); await Task.Delay(150);
                return _sRows[s].Box;
            }
            async Task<DataObject> Files(params string[] paths)
            {
                var items = new List<IStorageItem>();
                foreach (var p in paths)
                    items.Add(Directory.Exists(p) ? (IStorageItem)(await StorageProvider.TryGetFolderFromPathAsync(p))! : (await StorageProvider.TryGetFileFromPathAsync(p))!);
                var d = new DataObject();
#pragma warning disable CS0618
                d.Set(DataFormats.Files, items);
#pragma warning restore CS0618
                return d;
            }
            DragEventArgs Drag(RoutedEvent<DragEventArgs> ev, Control on, DataObject data)
            {
#pragma warning disable CS0618
                var e = new DragEventArgs(ev, data, on, new Point(on.Bounds.Width / 2, on.Bounds.Height / 2), KeyModifiers.None) { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
#pragma warning restore CS0618
                on.RaiseEvent(e);
                return e;
            }
            static string Hex(IBrush? b) => b is ISolidColorBrush s ? (s.Color.A == 0 ? "clear" : s.Color.ToString()) : "-";

            // 1. held over a row: it lights up, and shows the name it would get
            var row = await RowOf(whoosh);
            var data = await Files(tone);
            var e1 = Drag(DragDrop.DragOverEvent, row, data);
            var r = _sRows[whoosh];
            Ok(_sDropOn == whoosh && r.News.Text == "↓ my tone.wav" && r.News.IsVisible && Hex(r.Box.BorderBrush) == "#ff4fa085" && e1.DragEffects == DragDropEffects.Copy,
               $"held over {whoosh.Title}: \"{r.News.Text}\", border {Hex(r.Box.BorderBrush)}, {e1.DragEffects}; status {_stViewer.Text}");
            await Shot("1 held over");
            Drag(DragDrop.DragLeaveEvent, row, data);
            Ok(_sDropOn is null && !r.News.IsVisible && Hex(r.Box.BorderBrush) == "clear", $"moved away: \"{r.News.Text}\", border {Hex(r.Box.BorderBrush)}");

            // 2. dropped: the game's name stays, the new one is beside it in green, the length is the new one's
            Drag(DragDrop.DragOverEvent, row, data);
            Drag(DragDrop.DropEvent, row, data);
            await Until(() => NewOf(whoosh) is not null);
            var n = NewOf(whoosh);
            r = _sRows[whoosh];
            var name = ((r.News.Parent as DockPanel)!.Children[0] as TextBlock)!.Text;
            Ok(n is { File: "my tone.wav" } && n.Pcm.Channels == whoosh.Data("").Channels && n.Pcm.Rate == 44100 && Math.Abs(n.Pcm.Seconds - 1.2) < 0.001,
               $"dropped: {n?.File}, made {n?.Pcm.Channels} ch at {n?.Pcm.Rate} Hz, {n?.Pcm.Seconds:0.000} s (from 2 ch at 48 kHz); said \"{Said()}\"");
            Ok(name == Words(whoosh) && r.News.Text == "my tone.wav" && r.News.IsVisible && Hex(r.News.Foreground) == "#ff7fdb94" && r.Time.Text == Clock(1.2) && Hex(r.Time.Foreground) == "#ff7fdb94" && _sDropOn is null,
               $"the row: \"{name}\" then \"{r.News.Text}\" in {Hex(r.News.Foreground)}, {r.Time.Text}");
            var labels = _sFolders.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Text is "All sounds" or "Music" or "Replaced").ToList();
            Ok(labels.Count == 3 && labels.All(t => t.Foreground is not null), "folder names drawn: " + string.Join(", ", labels.Select(t => $"{t.Text} {Hex(t.Foreground)}")));
            Ok(_sTree[1] is { Label: "Replaced", Count: 1 } && _levelDirty && _projState.Text!.Contains("1 NEW SOUND"), $"folders: {_sTree[1].Label} {_sTree[1].Count}; header {_projName.Text} {_projState.Text}");

            // 3. the player plays the new one, and the game's own when asked
            _sList.Selection.Clear(); _sList.Selection.Select(_sShown.IndexOf(whoosh));
            await Until(() => _sNow == whoosh && Math.Abs(_player.Length - 1.2) < 0.01);
            Ok(_sNow == whoosh && Math.Abs(_player.Length - 1.2) < 0.01 && _sNewName is { IsVisible: true, Text: "my tone.wav" } && _sOrig.IsVisible, $"player: {_sName.Text} + {_sNewName.Text}, {_player.Length:0.00} s");
            await Shot("2 replaced");
            _sOrig.IsChecked = true;
            await Until(() => Math.Abs(_player.Length - whoosh.Data("").Seconds) < 0.01);
            Ok(Math.Abs(_player.Length - whoosh.Data("").Seconds) < 0.01 && !_sNewName.IsVisible, $"the game's own: {_player.Length:0.00} s");
            _sOrig.IsChecked = false;
            await Until(() => Math.Abs(_player.Length - 1.2) < 0.01);
            var texts = _sDetails.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            var buttons = _sDetails.GetLogicalDescendants().OfType<Button>().Select(b => b.Content as string).ToList();
            Ok(texts.Contains("my tone.wav") && buttons.Contains("Put the original back") && buttons.Contains("Replace with…"), "details: " + string.Join(" | ", buttons));

            // 4. one the game never plays: refused, and said
            row = await RowOf(never);
            var e4 = Drag(DragDrop.DragOverEvent, row, data);
            Ok(_sRows[never].News.Text == "the game never plays this one" && e4.DragEffects == DragDropEffects.None, $"held over {never.Title}: \"{_sRows[never].News.Text}\", {e4.DragEffects}");
            Drag(DragDrop.DropEvent, row, data); await Task.Delay(300);
            Ok(NewOf(never) is null && Said().Contains("never plays"), "dropped there: " + Said());

            // 5. too long for a sound kept in memory; fine for a streamed one
            row = await RowOf(clash);
            var big = await Files(four);
            Drag(DragDrop.DropEvent, row, big);
            await Until(() => Said().Contains("at most"));
            Ok(NewOf(clash) is null && Said().Contains("at most"), "4 minutes on a sound in memory: " + Said());
            row = await RowOf(koto);
            Drag(DragDrop.DropEvent, row, big);
            await Until(() => NewOf(koto) is not null);
            Ok(NewOf(koto) is { } k && Math.Abs(k.Pcm.Seconds - 240) < 0.01 && k.Pcm.Channels == koto.Data("").Channels, $"and on a streamed one: {NewOf(koto)?.Pcm.Seconds:0} s; {Said()}");

            // 6. files Windows decodes (from in/), and one that is no sound
            foreach (var f in Directory.Exists(inDir) ? Directory.GetFiles(inDir) : [])
            {
                var s = _sounds!.Where(x => !Never(x) && !x.Streamed && NewOf(x) is null && x.Data("").Channels == 1).Skip(Array.IndexOf(Directory.GetFiles(inDir), f) * 3).First();
                row = await RowOf(s);
                var c = Stopwatch.StartNew();
                Drag(DragDrop.DropEvent, row, await Files(f));
                await Until(() => NewOf(s) is not null || Said().Contains(Path.GetFileName(f)), 20000);
                Ok(NewOf(s) is { } m ? m.Pcm.Seconds > 0.2 && m.Pcm.Data.Any(x => x != 0) : Said().Contains("Windows") || Said().Contains("at most"),
                   $"{Path.GetFileName(f)} on {s.Title}: {(NewOf(s) is { } m2 ? $"{m2.Pcm.Seconds:0.0} s, {m2.Pcm.Rate} Hz, {Chan(m2.Pcm.Channels)}, kept {m2.KeptAs} ({m2.Kept.Length / 1024} KB)" : "not used")} in {c.ElapsedMilliseconds} ms; said \"{Said()}\"");
            }
            var junk = Path.Combine(outDir, "not a sound.mp3"); File.WriteAllText(junk, "hello");
            var other = _sounds!.First(x => !Never(x) && NewOf(x) is null && x.Folder.StartsWith("SFX/Movement"));
            row = await RowOf(other);
            Drag(DragDrop.DropEvent, row, await Files(junk));
            await Until(() => Said().Contains("not a sound.mp3"));
            Ok(NewOf(other) is null && Said().Contains("could not be used"), "no sound in it: " + Said());

            // 7. a folder of files named like the game's sounds (as Export as WAV names them): each to its own
            var two = _sounds!.Where(x => x.Folder == "SFX/Movement/Whoosh" && !Never(x) && NewOf(x) is null).Take(2).ToList();
            var named = Path.Combine(outDir, "by name"); Directory.CreateDirectory(named);
            foreach (var s in two) Put(Path.Combine("by name", FbxFile.SafeName(s.Title) + ".wav"), Tone(1, 22050, 0.5, 700));
            Put(Path.Combine("by name", "No Such Sound.wav"), Tone(1, 22050, 0.5, 700));
            row = await RowOf(koto);
            Drag(DragDrop.DropEvent, row, await Files(named));
            await Until(() => two.All(s => NewOf(s) is not null));
            Ok(two.All(s => NewOf(s)?.File == FbxFile.SafeName(s.Title) + ".wav") && Said().Contains("No Such Sound") && NewOf(koto)?.File == "four minutes.wav",
               $"a folder: {string.Join(", ", two.Select(s => s.Title + " <- " + NewOf(s)?.File))}; said \"{Said()}\"");

            // 8. the right-click menu
            row = await RowOf(whoosh);
            _sList.Selection.Clear(); _sList.Selection.Select(_sShown.IndexOf(whoosh));
            var menu = SoundMenu([whoosh]);
            Ok(menu.Items.OfType<MenuItem>().Select(m => m.Header as string).ToList() is var heads && heads.Contains("Replace with…") && heads.Contains("Put the original back"), "menu: " + string.Join(" / ", menu.Items.OfType<MenuItem>().Select(m => m.Header)));

            // 9. the project keeps them: saved, opened again, the same sounds
            var before = _newSounds.ToDictionary(k => k.Key, k => (k.Value.File, Pcm: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(k.Value.Pcm.Data.AsSpan())))));
            var text = ProjectFile().ToJsonString();
            var clock = Stopwatch.StartNew();
            var restored = await RestoreProjectSounds((JsonObject)JsonNode.Parse(text)!);
            var after = _newSounds.ToDictionary(k => k.Key, k => (k.Value.File, Pcm: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(k.Value.Pcm.Data.AsSpan())))));
            Ok(restored == before.Count && before.All(b => after.TryGetValue(b.Key, out var a) && a == b.Value), $"the project: {before.Count} kept ({text.Length / 1024} KB), {restored} made again the same, in {clock.ElapsedMilliseconds} ms");
            Ok(_sRows[whoosh].News.Text == "my tone.wav" && _sTree[1] is { Label: "Replaced" } && _sTree[1].Count == before.Count, $"and shown again: {_sTree[1].Label} {_sTree[1].Count}");
            _sSearch.Text = ""; await Task.Delay(80); _sFolders.SelectedIndex = 1; await Task.Delay(150);
            _sList.Selection.Clear(); _sList.Selection.Select(_sShown.IndexOf(whoosh));
            await Shot("3 replaced folder");

            // 10. Mod Builder: what it lists, what it writes, and what the launcher makes of it
            _modView ??= BuildModBuilder();
            FillModSummary();
            var lines = _modSummary.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").Where(t => t.StartsWith("Sound")).ToList();
            Ok(lines.Count == before.Count && lines.Any(l => l.Contains("my tone.wav")), "Will export: " + string.Join(" | ", lines.Take(3)));
            ShowMode("mod"); await Shot("4 mod builder"); ShowMode("audio");
            var zip = Path.Combine(outDir, "sounds_mod.zip");
            var sounds = CollectSoundExports();
            var what = await Task.Run(() => ModExport.Write(zip, "sounds", "1.0", "test", "", new Dictionary<string, byte[]>(), [], null, null, sounds));
            using (var pkg = ModPackage.Open(zip))
            {
                var o = new ModCompiler().Compile(pkg, ArchiveInventory.Scan(Path.Combine(outDir, "none")));
                bool same = sounds.All(x => o.Items.TryGetValue(SoundSwap.Key(x.Name), out var v) && v.Bytes!.AsSpan().SequenceEqual(x.Wav));
                Ok(pkg.Manifest?.changes?.sounds?.Count == before.Count && o.Items.Count == before.Count && same && ReadRaw(zip, "min_launcher") == "2.8",
                   $"the mod: {what}; {new FileInfo(zip).Length / 1024} KB, launcher {ReadRaw(zip, "min_launcher")}; the launcher reads {o.Items.Count} back the same: {same}");
            }

            // 11. all back
            PutBack([.. _sounds!.Where(s => NewOf(s) is not null)]);
            Ok(_newSounds.Count == 0 && _sTree.All(f => f.Path != NewFolder) && !_sRows[whoosh].News.IsVisible && _sRows[whoosh].Time.Text == Clock(whoosh.Data("").Seconds), $"all put back: {Said()}");
            _sSearch.Text = "";
        }
        catch (Exception e) { bad++; log.Add("FAILED " + e); }
        finally { App.Log("audio swap test", new Exception($"{log.Count - bad} ok, {bad} bad" + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", log))); }

        static string ReadRaw(string zip, string key)
        {
            using var z = ZipFile.OpenRead(zip);
            using var s = z.GetEntry("mod.json")!.Open();
            return JsonNode.Parse(s)?[key]?.ToString() ?? "";
        }
    }
}
