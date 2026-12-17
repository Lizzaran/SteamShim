# SteamShim

SteamShim is a thin forwarder — a *shim* — that sits between a game and the
real Steam client. It mirrors the real client's vtables slot by slot and
intercepts only what ownership emulation needs: AppID, ownership/SubscribedApp
queries, DLC and persona. It never fabricates a response: any slot that is not
explicitly verified as owned by our intercept registry runs through raw to the
original client. The desktop applications target Windows x64.
The optional x86 (WOW64) components have known runtime limitations.
The offline tests provide no x86 compatibility guarantee.

## Project structure

| Path | Purpose |
|---|---|
| `src/SteamShim.Core` | managed emulation core (configuration, persistence, Steam interface model, security) |
| `src/SteamShim.Native` | NativeAOT DLL — the actual `SteamShim.dll`: bootstrap, registry/file hooks, dynamic vtable wrapping |
| `src/SteamShim.Loader` | `SteamShimLoader.exe` — startup loader that launches the game and injects the DLL (see its [README](src/SteamShim.Loader/README.md)) |
| `src/SteamShim.Overlay` | `SteamShim.Overlay.dll` — in-process Steam overlay host, host-driven via its exports (pure managed, no C++) |
| `src/SteamShim.Configurator` | Standalone [profile editor](src/SteamShim.Configurator/README.md) for Windows x64, built as `SteamShim.Configurator.exe` |
| `src/SteamShim.Launcher` | `SteamShim.Launcher.exe` owns the library window, game records, artwork cache and profile integration. |
| `src/SteamShim.Shell` | Shared Avalonia editor, dialogs, styles, profile storage and store search. See the [desktop guide](src/SteamShim.Shell/README.md). |
| `src/SteamShim.Common` | Shared INI models, key schema and atomic file writes used by the desktop and runtime projects without an Avalonia dependency |
| [build-release.ps1](build-release.ps1) | Entry point for all build tasks |
| `build/` | Internal scripts, build settings and generator inputs |
| `tests/` | One `SteamShim.<Component>.Tests` directory per suite. Shared helpers and contract snapshots live in `tests/Shared`. See [test notes](tests/QUALITY.md). |
| [tools/](tools/README.md) | Code generators, API verification and optional development utilities |

Configurator and Launcher each own their entry point. They share the Avalonia controls in Shell and the build settings in [Desktop.props](build/Desktop.props) and [Desktop.targets](build/Desktop.targets). Core stays independent of the UI, and Native provides its platform-specific entry points.

## Quick start

1. Put `SteamShim.dll` and `SteamShim.Overlay.dll` (plus the `x86\` siblings for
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
  loader's explicit `SteamShim_Attach` call remains as an idempotent
  synchronization barrier for the paths that need it (`x86`, `--attach`,
  `--debug`, watch mode and custom bootstrap exports). x64 direct launches
  announce themselves through a readiness event, so the module initializer can
  bootstrap and cloak the module before the game's first instruction; any
  plain `LoadLibrary` injection still yields a fully initialized shim.

## Build

Run [build-release.ps1](build-release.ps1) from PowerShell 7 or later. Run
`./build-release.ps1 Help` for the available tasks and options.

| Task | Result |
|---|---|
| `./build-release.ps1` | Replace `release/` with the finished package. Add `-Zip` for an archive in the same folder or `-SkipGui` to omit both desktop apps. |
| `./build-release.ps1 Build` | Update the development distributions and test fixtures in `artifacts/` without changing `release/`. Replaces the old `build-all.ps1` command. |
| `./build-release.ps1 Desktop` | Publish and verify both desktop apps, or select one with `-Application Launcher` or `-Application Configurator`. |
| `./build-release.ps1 Test -Quick` | Run the isolated Launcher and Shell tests and check desktop staging. No desktop publish is required. |
| `./build-release.ps1 Test` | Run the full verification pipeline. This includes generation and formatting and can change source files. |
| `./build-release.ps1 Format -Check` | Check formatting. Omit `-Check` to apply the changes. |
| `./build-release.ps1 Generate` | Refresh generated sources and format the project. |

Keep personal files outside `release/`. The default task publishes in Release
configuration, reuses up-to-date build intermediates and skips the development
test fixtures. It assembles the package separately and only replaces the
previous folder once assembly succeeds. The console reports elapsed time,
unpacked size and per-file changes from the previous release.
The development distribution and launcher bundle include `MinHook-LICENSE.txt`.
Both `release/` and the optional ZIP omit this file. When distributing either
package, include the [MinHook license](dependencies/MinHook/LICENSE.txt) in
the accompanying documentation.
The distribution INI is refreshed from `config/SteamShim.ini` on each build.
Keep local settings outside the generated output directories.

- `-Clean` compiles into a fresh temporary directory. This leaves the usual
  compilation cache intact and does not run code generation or the test suite.
- `-Strict` stops before replacement if any requested component is missing.
  An explicit `-SkipGui` still excludes both apps. The options can be combined.
- By default, missing optional x86 libraries produce warnings. A desktop
  publish failure omits both applications and prints a warning. The separate
  `Desktop` task always treats a publish failure as an error.

The desktop apps favor executable size. The overlay and main library favor
execution speed in Release builds.

The Windows builds use the .NET SDK selected by [global.json](global.json)
and the Visual Studio C++ toolchain for NativeAOT. Generation and verification
also use Python. Run the full verification task from a Developer PowerShell
with the compiler and linker on the path.

## Library and file safety

Local game data defaults to `%LOCALAPPDATA%\SteamShim\<RealAppId>` for each Windows user.
Existing shared saves stay in their previous location. To keep using them, set
`DataDirectory` under `[Storage]` to the existing absolute directory.
Only a leading `%LOCALAPPDATA%` path component expands. Relative paths start at the INI directory.

The local save folder has a 100 MiB quota. Instances in the same Windows session coordinate writes to the same folder. The first accepted nonempty stream block replaces the previous contents. An empty stream or a rejected first block leaves the old save intact. Other programs that edit files directly can still change the amount of free space.

Use `Ctrl+F` in the launcher to search the library by title, executable name or App ID. Press `Esc` in the search field to clear the filter. Arrow keys move the selection in the list. Missing artwork falls back to a local illustration. See the [artwork cache settings](src/SteamShim.Shell/README.md#library-actions-and-artwork) for details.

The library stores a previous version when updating an existing JSON file. The first save has no previous version. Library edits retain unknown JSON fields and reject duplicate folder paths. Reload the library before retrying a conflicting save.

Removing a library entry leaves the game directory alone.

The editor asks whether to save, discard or cancel before switching files or closing a modified document. Validation and write failures leave edits open. The editor preserves the input encoding and line endings, rejects duplicate keys and unknown Boolean values, and reports write conflicts. A file without a byte-order mark is interpreted as UTF-8 if valid, otherwise as Windows-1252.

### Library recovery

1. Close all launcher windows. Copy the entire `%LOCALAPPDATA%\SteamShim` directory to a separate backup folder, including any database sidecar files.
2. If `library.json` is missing or damaged and `library.json.previous` exists, reopen the launcher. Choose **Restore backup**, check the game count and confirm with **Restore**. The launcher validates the backup and retains a damaged primary file under `library.json.damaged-…`. It refuses to overwrite a readable library or one from a newer format. If the backup changes during confirmation, review it again.
3. If the previous snapshot is unusable, keep the backup and recover from a known good copy of `library.json` with the launcher closed. Keep the existing files under separate names before restoring. Reopen the library and verify the titles and folders.
4. For legacy `launcher.db` or `launcher.db.bak` files, keep both originals. The repository has no verified legacy schema. There is no automatic database conversion. Inspect a copy in a read-only SQLite viewer, export the game titles and folder paths, then recreate the missing library entries manually. Compare the entries with the export before retiring the old database. Renaming a database to `library.json` will not convert it.

## Verification chain

- **Offline checks** (`./tests/Check-Offline.ps1`) cover the storage template, Core, both desktop suites and package assembly with disposable test data.
- **Library and editor checks** (`tests/SteamShim.Launcher.Tests` and `tests/SteamShim.Shell.Tests`) use disposable directories. See [test notes](tests/QUALITY.md).
- **Core checks** (`tests/SteamShim.Core.Tests`) cover callbacks, inventory, workshop and storage.
- **Native checks** (`tests/SteamShim.Native.Tests`) cover the native interfaces, configuration and UTF-8 buffers.
- **Overlay checks** (`tests/SteamShim.Overlay.Tests`) run offline with test doubles.
- **Loader tests** are a separate suite. The offline checks do not run them.
- **Full pipeline** (`./build-release.ps1 Test`) runs generation → build → contracts →
  NativeAOT publish → PE finalization/verification → native smoke, the SDK
  lifetime probe and the protocol snapshot against the frozen contract.
- **Live shim checks** (`tests/Check-Shim.ps1`) run the published x64/x86 demo through the
  loader and the explicitly injected Core/Native checks, covering all nine Core interface
  groups, the AppTicket ownership-ticket path and an AppTicket-disabled pass-through run. They
  need the `Build` and `Demo` artifacts plus a running, signed-in Steam client.
- **Live stealth checks** (`tests/Check-Stealth.ps1`) run the published demo in normal mode
  with its anti-injection, anti-tamper and anti-debug protection active. They cover every
  injection method on x64/x86, `HideModule`, overlay, bootstrap, verify, no-wait, parent
  spoofing, an INI-driven start and the functional `--shim-test`/`--attach`/watch paths.
  They need the same artifacts and a running, signed-in Steam client.
- **Live compatibility testing** against third-party games stays OUTSIDE this repository on purpose: the
  compatibility matrix runs against the local games folder of whoever is
  testing ( no game assets or machine-specific paths are committed ).

Further documentation: [SteamShim.Loader README](src/SteamShim.Loader/README.md)
(loader, INI, injection methods, stealth) ·
[SteamShim.Configurator README](src/SteamShim.Configurator/README.md) ·
[tests/QUALITY.md](tests/QUALITY.md) (overlay and tool test suite).
