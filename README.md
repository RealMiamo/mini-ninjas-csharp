# Mini Ninjas modding — C# apps

Source for the C# side of a Mini Ninjas (PC, 2009) modding project:

| Folder | What it is |
|---|---|
| `core/` | Shared library: PRM/PRP/TEX readers and writers, zip handling, mod overrides |
| `mini ninjas launcher/src/ava/` | **Mod launcher** (Avalonia UI): installs mods, builds the modded game copy, starts it |
| `mini ninjas launcher/src/overlay/` | **In-game overlay** (NativeAOT x86 DLL): D3D9 console, hooks, co-op client |
| `mini ninjas launcher/src/injector/` | Starts the game and injects the overlay |
| `mini ninjas launcher/src/shared/` | Code shared by the launcher and the overlay |
| `mini ninjas launcher/src/` (`MiniNinjasMods.csproj`) | `mnmods`, the command-line mod compiler |
| `mini ninjas studio/src/ava/` | **Mod Studio** (Avalonia): model browser, reskins, model import, Level Editor, animation viewer, mod export |
| `mini ninjas server/src/` | **Co-op session server** — see its [README](mini%20ninjas%20server/README.md) |

`src/app/` folders are older WebView2 builds, kept for reference. Two projects don't build at the
moment: the old WebView2 launcher (`mini ninjas launcher/src/app`, its page was retired) and
`src/hooktest` (an old hook test harness). Everything listed above does.

## Building

- **.NET 10 SDK**, Windows.
- Launcher: `dotnet publish "mini ninjas launcher/src/ava/MiniNinjasAva.csproj" -c Release`
- Mod Studio: `dotnet publish "mini ninjas studio/src/ava/MiniNinjasStudioAva.csproj" -c Release`
- Server: `dotnet publish "mini ninjas server/src/MiniNinjasServer.csproj" -c Release`
- Overlay + injector: `mini ninjas launcher/build-overlay.cmd` (NativeAOT, 32-bit, like the game)

## Game files

**No game files are included.** You need your own copy of Mini Ninjas; the apps read everything
from it. All game assets belong to IO Interactive / Square Enix.

All addresses in the code are for the Steam PC `ninja.exe` (MD5 `4c252794572b1bb534e48c4a928cb9d6`).

## Credits

- **greyshim** — reverse engineering of the samurai AI's targeting, perception, team and combat-slot
  systems.
- **[ReGlacier](https://github.com/ReGlacier)** — Glacier 1 tooling (HBM_GMSTool, BMEdit, ReHitman)
  this work builds on.

A Python version of the launcher and studio lives in the companion repo, `mini-ninjas-python`.
