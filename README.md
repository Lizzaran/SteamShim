# SteamShim

SteamShim is a thin forwarder — a *shim* — that sits between a game and the
real Steam client. It mirrors the real client's vtables slot by slot and
intercepts only what ownership emulation needs: AppID, ownership/SubscribedApp
queries, DLC and persona. It never fabricates a response: any slot that is not
explicitly verified as owned by our intercept registry runs through raw to the
original client. SteamShim supports x64 and x86 (WOW64) targets.

## Project structure

| Path | Purpose |
|---|---|
| `src/SteamShim.Core` | managed emulation core (configuration, persistence, Steam interface model, security) |
| `src/SteamShim.Native` | NativeAOT DLL — the actual `SteamShim.dll`: bootstrap, registry/file hooks, dynamic vtable wrapping |
| `src/SteamShim.Loader` | `SteamShimLoader.exe` — startup loader that launches the game and injects the DLL (see its [README](src/SteamShim.Loader/README.md)) |
| `src/SteamOverlay` | `SteamOverlay.dll` — in-process Steam overlay host, host-driven via its exports (pure managed, no C++) |
| `src/SteamShim.Configurator` | Avalonia GUI to edit the `SteamShim.ini` with validation and CLI preview (see its [README](src/SteamShim.Configurator/README.md)) |
| `tests/` | core test suite, loader checks, overlay checks, tool tests (see [QUALITY.md](tests/QUALITY.md)) |
| `src/SteamShim.Shell` | shared GUI layer between launcher and configurator: configuration editor, JSON game library, game-folder scanner, keyless Steam store lookups, standalone deployment and loader interop |
| `src/SteamShim.Common` | shared primitives ( root namespace ): verbatim INI editor model, normalizing INI document, `SteamShim.ini` key schema, atomic file writer |
| `src/SteamShim.Launcher` | `SteamShimLauncher.exe` — Avalonia launcher: manages the game library (`%LOCALAPPDATA%\SteamShim\launcher.db`), per-game INI settings via the shared editor, AppID/DLC search helpers and one-click standalone deployment into game folders |
| `tools/` | Python generators: flat slot registry extraction from real `steam_api64.dll` versions, legacy table generation, contract verification, source formatting |

## Quick start

1. Put `SteamShim.dll` and `SteamOverlay.dll` (plus the `x86\` siblings for
   32-bit games) into the game folder — MinHook is linked statically inside
   `SteamShim.dll`, no extra hooking DLL ships.
2. Place an `SteamShim.ini` next to them:

   ```ini
   [Main]
   RealAppId=5472080

   [Loader]
   Exe=MyGame.exe
   Dll=SteamShim.dll
   ```

3. Double-click `SteamShimLoader.exe` (or run
   `SteamShimLoader.exe MyGame.exe` from the command line). The loader starts
   the game, injects the DLL and stays out of the way.

## Architecture highlights

- **Dynamic vtables + live slot registry.** For every interface version,
  `Bootstrap/DynamicTables.cs` builds the vtable slot by slot from the real
  client's vtable and overlays only registry-verified intercepts. The ABI is
  read at runtime from the game's own `steam_api` (export thunks + byte
  patterns), so new Steam client versions work on day one without any
  per-version maintenance.
- **x86 thiscall.** The same pass-through thunks exist for 32-bit targets,
  where the real steamclient serves its vtables with thiscall (`this` in ECX).
  The x64 loader automatically delegates x86 games to its x86 sibling.
- **GoldSrc `steam_appid.txt` trap + RemoveSteamAppId.** An existing
  `steam_appid.txt` makes Steam relaunch the game authentically and silently
  bypasses the emulation. `[Loader] RemoveSteamAppId=true` moves the file
  aside for the duration of the run and restores it afterwards, so GoldSrc
  titles are guaranteed to start through the shim.
- **Module-initializer bootstrap is the standard.** On DLL load, the module
  initializer (the managed `DllMain` equivalent) spawns a worker thread that
  performs the full attach by itself — configuration, hooks, overlay. The
  loader's explicit `SteamShim_Attach` call remains purely as an idempotent
  synchronization barrier; any plain `LoadLibrary` injection yields a fully
  initialized shim.

## Build

```powershell
# everything at once: publishes all components and assembles
# artifacts\steamshim-dist and artifacts\loader-dist
./build-all.ps1
```

All components are plain `dotnet publish` builds (NativeAOT, .NET 11 —
`global.json` pins the SDK). The historical MSVC-only exception ( the C++
overlay startup object ) is gone: SteamOverlay is pure managed now, the
overlay is host-driven ( SteamShim's OverlayHost calls its exports
explicitly ). NativeAOT still uses the MSVC link toolchain from the
Visual Studio C++ workload ( the build scripts wire it up automatically if
vswhere cannot see the classic VC tools component ).

## Verification chain

- **4,650+ core tests** (`tests/SteamShim.Tests`) covering the emulation
  interfaces, configuration, UTF-8 buffers, tickets, inventory and storage.
- **11/11 loader suite** (`tests/LoaderChecks/run-loader-checks.ps1`):
  direct launch, launcher injection, debug mode, x86 delegation, all four
  injection methods and the zero-argument INI start.
- **Full pipeline** (`build/Build.ps1`): generate → build → contracts →
  NativeAOT publish → PE finalization/verification → native smoke, the SDK
  lifetime probe and the protocol snapshot against the frozen contract.
- **Live game testing** stays OUTSIDE this repository on purpose: the
  compatibility matrix runs against the local games folder of whoever is
  testing ( no game assets or machine-specific paths are committed ).

Further documentation: [SteamShim.Loader README](src/SteamShim.Loader/README.md)
(loader, INI, injection methods, stealth) ·
[SteamShim.Configurator README](src/SteamShim.Configurator/README.md) ·
[tests/QUALITY.md](tests/QUALITY.md) (overlay and tool test suite).
