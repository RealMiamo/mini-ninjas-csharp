# Achievements tab — tests

Three tests, because the tab has three halves that fail in different ways.

## 0. The real API, without opening a window (`--dump`)

The launcher is a WinExe, so the window is normally the only way to reach the API — which leaves
whatever it computes testable only by eye. `--dump` answers one API call and exits:

```bash
"./Mini Ninjas Magic Mod Launcher.exe" --dump achievements out.json
```

That is the only check that covers the **icon loading**, since the page tests stub the API. Expect
`icons_found` to equal the number of images in `achievements/`, every `icon` to be a
`data:image/...;base64,` URI whose decoded bytes start with the right magic, and `ePLATINUM` to be
the one entry without one (it is a PS3 trophy, so the Xbox icon sets do not include it).

## 1. The parser (`ParserMain.cs`)

Reads the real `playerprofiles.bin` through `src/app/Achievements.cs` and prints all 36 rows.
`Achievements.cs` has no dependencies beyond the BCL, so it compiles on its own:

```bash
dotnet new console -o /tmp/achvtest     # or any throwaway project
# add to the csproj:
#   <Compile Include="../../src/app/Achievements.cs" />
cp ParserMain.cs /tmp/achvtest/Program.cs
dotnet run --project /tmp/achvtest
```

Expect the counters to agree with their own flags — that is the whole correctness argument.
A block where `iUniqueTreesShaken` is 15 but Tree Hugger is unearned means `Locate` picked the
wrong window.

## 2. The page (`mkharness.py` + `harness.js` + `extract.py`)

⚠ **The launcher is a windowed WebView2 with no console, so a JS error is INVISIBLE** — a dead
tab is the only symptom. This renders `ui/index.html` in headless Chrome with `pywebview` stubbed
by the real save data and dumps the result into a `<pre id="RESULT">`.

```bash
python -I mkharness.py ../../ui/index.html /tmp/page.html
chrome --headless --disable-gpu --virtual-time-budget=6000 --dump-dom file:///tmp/page.html \
  | python -I extract.py
```

Pass `--icons N` to give the first N achievements a stand-in image, so the `<img>` path, the
drawn-badge path and the mixed case can all be exercised — or `--real <dir>` to load the actual
artwork, which is what proves the shipped files decode and lay out:

```bash
python -I mkharness.py ../../ui/index.html /tmp/page.html --icons 36
python -I mkharness.py ../../ui/index.html /tmp/page.html --real ../../achievements
```

With the real set: `imgBadges=35 imgDecoded=35 imgBroken=[] imgNaturalSizes={"64x64":35}` and
`badges=1` — the one drawn badge being `ePLATINUM`.

⚠ **A broken image is silent.** A corrupt or wrongly-typed file renders as an empty box with no
error anywhere, so the harness waits for every `<img>` to settle and reports `naturalWidth`
rather than trusting that the elements exist.

A clean run against a save with 23 of 35 earned and nothing dropped into `achievements/`:

```
rows=36            badges=36          imgBadges=0        rowsMissingBadge=0
badgeSize=64x64    panelDir=column    rowHeights=91      listScrolls=true
titleFont=14px     descFont=12px      iconHint=true
earnedRows=23      lockedRows=13      progressBars=7
pct=66%            sub=23 of 35 earned
tiers=Bronze 15/21 Silver 7/9 Gold 1/5
glyphlessBadges=[] unknownGlyphNames=[] unusedGlyphs=[]
filterGot=23       filterNot=13       filterAll=36
navButton="Achievements"  panelDisplay=flex  navActive=true
visiblePanels=["achv-panel"]
jsErrors=[]
```

With `--icons 36`: `badges=0 imgBadges=36 iconHint=false`, everything else unchanged.

### Measure only with the panel on screen

`rowHeights` and `badgeSize` are the two assertions that can pass **vacuously**. Every panel
starts `display:none`, and `render()` hides the whole tab body until a game path is configured —
which the stub has none of. A `getBoundingClientRect` taken through either reports `0x0`. The
harness therefore un-hides `no-path`/`tab-bar`/`tab-body` and calls `switchTab('achv')` before
measuring anything.

This is what caught a real bug: `#achv-panel` was missing from the shared panel rule that gives
every panel `flex-direction:column`, so it defaulted to `row` and laid the header beside the list.
The only symptom was `rowHeights=175` instead of a uniform `91`.

### Why `unknownGlyphNames` is checked separately

`achvBadge` falls back to the `star` glyph for a name it does not know, so a typo in either the
C# `Table` or the JS `ACHV_GLYPH` renders a **plausible wrong icon** rather than nothing. Counting
rendered `<path>`s cannot catch that; comparing the two lists head-on can. Verified by misspelling
one key and confirming the test reports it.

### Proving the test still has teeth

Break the page on purpose and check it complains:

```bash
sed -e '/data-tab="achv"/d' -e 's/function refreshAchievements/function refreshAchievementsXX/' \
    ../../ui/index.html > /tmp/broken.html     # -> THREW: refreshAchievements is not defined
sed -e 's/^  temple: /  templeXX: /' ../../ui/index.html > /tmp/broken2.html
                                               # -> unknownGlyphNames=["temple"]
```

## Rebuilding after a change

`ui/index.html` is an `<EmbeddedResource>`, so editing it changes nothing until the exe is
republished:

```bash
dotnet publish src/app/MiniNinjasLauncher.csproj -c Release -r win-x64 --self-contained false
```

`EnableCompressionInSingleFile` is on, so grepping the published exe for a string finds nothing
even when the string is there. Check
`src/app/obj/Release/net10.0-windows/win-x64/Mini Ninjas Magic Mod Launcher.dll` instead — C#
strings are UTF-16 in it, the embedded HTML is UTF-8.
