# SteamShim

[![Latest release](https://img.shields.io/github/v/release/Lizzaran/SteamShim?label=latest%20release&color=6f55d7)](https://github.com/Lizzaran/SteamShim/releases/latest)
[![Windows offline checks](https://github.com/Lizzaran/SteamShim/actions/workflows/offline.yml/badge.svg)](https://github.com/Lizzaran/SteamShim/actions/workflows/offline.yml)
[![Total release downloads](https://img.shields.io/github/downloads/Lizzaran/SteamShim/total?color=238636)](https://github.com/Lizzaran/SteamShim/releases)
[![Windows x64 and x86](https://img.shields.io/badge/Windows-x64%20%2F%20x86-0078D4)](build/README.md#outputs)
[![.NET SDK](https://img.shields.io/badge/dynamic/json?url=https://raw.githubusercontent.com/Lizzaran/SteamShim/master/global.json&query=%24.sdk.version&label=.NET%20SDK&color=512BD4)](global.json)

**[Download](https://github.com/Lizzaran/SteamShim/releases/latest)** ·
[Configuration](#configuration-and-local-data) ·
[Launcher](src/SteamShim.Launcher/README.md) ·
[Updater](src/SteamShim.Updater/README.md) ·
[Configurator](src/SteamShim.Configurator/README.md) ·
[Demo](src/SteamShim.Demo/README.md) ·
[Changelog](CHANGELOG.md) ·
[Build](#build) ·
[Report Issue](https://github.com/Lizzaran/SteamShim/issues/new)

SteamShim is a Windows toolkit for running games against a locally configured Steam
profile. A startup loader injects a thin NativeAOT shim into the game. The shim handles
app identity, ownership, local game data and a small set of related Steam interfaces,
and forwards the rest of the Steam API to the installed Steam client. The bundled
[Solar Run demo](src/SteamShim.Demo/README.md) is both a playable game and the security
test fixture for the shim.

Windows x64 is the primary target. The repository also builds x86 runtime binaries and
has deterministic x86 tests; compatibility with an individual third-party game still
needs live testing against that game and the installed Steam client.

## Desktop apps

| [Launcher](src/SteamShim.Launcher/README.md) | [Configurator](src/SteamShim.Configurator/README.md) | [Updater](src/SteamShim.Updater/README.md) |
|---|---|---|
| [![Solar Run selected in the Launcher library][library]][library] | [![Configurator showing an unsaved change to the launch settings][editor]][editor] | [![Updater showing an example release][updater]][updater] |
| Launch games and manage their configurations. | Edit an INI or JSON profile outside the library. | Review, update and repair an installation. |

[library]: assets/screenshots/launcher-library.png
[editor]: assets/screenshots/configurator-launch.png
[updater]: assets/screenshots/updater.png

The Launcher checks for stable releases in the background. Choose **Update**, **Later** or
**Skip this version**. The **Updates** menu also offers a manual check and a startup toggle.
Run [SteamShim.Updater.exe](src/SteamShim.Updater/README.md) directly to read release notes or
repair a portable installation. Downloads always require your approval.

For games set to **In game folder**, an amber warning marks a pending SteamShim update.
Select the game and choose **Update files…** to refresh just that folder from your local
installation. [See the per-game update screen](src/SteamShim.Launcher/README.md#update-one-game-folder).

## Release notes

<details open>
<summary><strong>SteamShim 1.2.0</strong> · 20 December 2026 · Desktop updates and repair</summary>

The release ZIP contains the x64/x86 runtime, loaders, default INI and the Launcher,
Configurator and Updater for Windows x64. The Updater downloads that release ZIP from
GitHub to install or repair its files.

- Review GitHub release notes and update or repair your installation in the new Updater.
- Decide when to download an update in the Launcher, or skip a version.
- Refresh a single game folder without changing its settings or other games.
- Get an App ID suggestion when there is one game result or one exact title match.
- Find the same title bar controls in all three desktop apps.

[Updater guide](src/SteamShim.Updater/README.md) · [Full changelog](CHANGELOG.md)

</details>

<details>
<summary><strong>SteamShim 1.1.0</strong> · 20 December 2026 · Compatibility and SDK tooling</summary>

- Added 91 historical interface versions. The catalog now covers 101 versions and 3,928 methods.
- Added tools for checking and importing the 66 partner SDK archives, with rollback if an import fails.
- Tightened interface compatibility checks and corrected the handling of a renamed connection method.
- Centralized the product version across the assemblies and desktop apps.

[Detailed changelog](CHANGELOG.md#110---2026-12-20) ·
[Original GitHub release](https://github.com/Lizzaran/SteamShim/releases/tag/v1.1.0) ·
[All changes](CHANGELOG.md)

</details>

## Architecture

```text
Game process
├─ SteamShim.dll (Native, NativeAOT)
│  ├─ SteamShim.Core ─ SteamShim.Common      configuration and local game state
│  ├─ SteamShim.Overlay.dll                  optional in-process overlay host
│  └─ wrapped Steam interfaces ─────────────▶ installed Steam client
└─ game code and its steam_api

SteamShim.Loader.exe ── starts and injects ──▶ Game process

SteamShim.Launcher.exe ─────┬─ SteamShim.Updates
SteamShim.Updater.exe ──────┘

All three desktop apps ─────── SteamShim.Shell ─ SteamShim.Common
```

The loader and the native shim are separate components. The loader starts the target,
chooses a compatible DLL, injects it and coordinates the attach handshake; it is not
loaded into the game. `SteamShim.dll` owns the in-process hooks, interface wrappers and
bootstrap. It loads the overlay library when `[Misc] Overlay` is enabled and calls the
overlay through its C ABI. Core contains no UI, hooking or native Steam exports; it is
also used by tests and includes Windows-specific storage file-safety checks with portable
fallbacks. Shell is a library shared by the three desktop entry points and has no reference
back to the applications.

## Projects

| Project | Output | Responsibilities |
|---|---|---|
| [SteamShim.Native](src/SteamShim.Native/README.md) | `SteamShim.dll` (x64/x86) | Module-initializer bootstrap, registry and `LoadLibrary` hooks, runtime interface wrapping, Steam-specific emulation and overlay startup. |
| [SteamShim.Core](src/SteamShim.Core/README.md) | Library | Managed configuration model and emulation state: storage, statistics, inventory, workshop, callbacks, tickets and schema catalog. |
| [SteamShim.Common](src/SteamShim.Common/README.md) | Library | INI document model, value schema, data-path resolution, named-map access and atomic file changes. |
| [SteamShim.Loader](src/SteamShim.Loader/README.md) | `SteamShim.Loader.exe` (x64/x86) | Starts or attaches to game processes, injects configured DLLs, runs watch/debug modes and applies the elevated-run trust policy. |
| [SteamShim.Overlay](src/SteamShim.Overlay/README.md) | `SteamShim.Overlay.dll` | Host-driven bridge that starts Valve's overlay renderer and attaches it to a game-owned or overlay-owned Steam session. |
| [SteamShim.Shell](src/SteamShim.Shell/README.md) | Library | Shared Avalonia views, profile editor and format handling, store search, dialogs and window/theme services. |
| [SteamShim.Launcher](src/SteamShim.Launcher/README.md) | `SteamShim.Launcher.exe` | Library storage, profile integration and move/recovery, game scanning, launches, shortcuts, artwork and metadata. |
| [SteamShim.Updater](src/SteamShim.Updater/README.md) | `SteamShim.Updater.exe` | Standalone Avalonia release browser, updater and repair tool. |
| [SteamShim.Updates](src/SteamShim.Updates) | Library | GitHub release discovery, launcher approval, package verification and installation recovery. |
| [SteamShim.Configurator](src/SteamShim.Configurator/README.md) | `SteamShim.Configurator.exe` | Standalone profile editor built on Shell. |
| [SteamShim.Demo](src/SteamShim.Demo/README.md) | Solar Run packages (x64/x86) | Standalone Steamworks game and a probing, integrity-auditing fixture for live shim tests. |

Supporting directories:

| Directory | Purpose |
|---|---|
| [tests](tests/README.md) | Unit, integration, native, loading, overlay and live harnesses. Start with the [test guide](tests/README.md); [coverage notes](tests/QUALITY.md) record suite-specific details. |
| [tools](tools/README.md) | Generator, ABI/SDK import utilities, PE finalizers, API contract verifier and manual diagnostics. |
| [build](build/README.md) | Publishing, packaging, release and verification scripts plus generation metadata. |
| [config](config/SteamShim.ini) | Commented default template and reference for common runtime and loader settings. The Core guide documents optional `[UGC]` titles; the Demo guide documents the test-only `[ShimTest] Enable` switch. |
| [dependencies](dependencies) | Pinned MinHook and UPX binaries and provenance. MinHook is linked statically into the shim. |
| [assets/icons](assets/icons) | Application icon sources and generated ICO/PNG files. |

The product projects are in [SteamShim.sln](SteamShim.sln). [tests/Quality.slnx](tests/Quality.slnx)
adds the managed test graph and most loader fixtures. `tests/Offline.slnf` and `tests/Desktop.slnf`
select the dependency sets used by the offline and desktop checks.

## Startup and runtime model

1. The loader resolves its configuration and target, then starts the game suspended.
   A direct x64 launch lets Native's load-time bootstrap initialize the shim before
   the game runs; other paths use a thread, APC, debug event or the explicit
   `SteamShim_Attach` barrier. x86 targets are delegated to the x86 loader sibling.
2. Native reads the effective runtime INI from a named mapping or the `SteamShim.ini`
   beside the DLL, installs its hooks, and resolves the real Steam client and its exports.
3. `CreateInterface` and flat Steam API calls are wrapped with verified emulation slots.
   Core supplies configuration and local state; unhandled methods use the real client.
   Missing or newer interface versions use the dynamic table and tolerance mechanisms
   described in the Native guide.
4. Native starts the overlay host when enabled. The host loads Valve's renderer, waits
   for a usable Steam session and exposes the overlay lifecycle through its C ABI.

The loader, its INI conventions and its injection and security model are documented in
the [loader guide](src/SteamShim.Loader/README.md). Windows hook and interface behavior
belongs to the [Native guide](src/SteamShim.Native/README.md); local emulation state is
covered by [Core](src/SteamShim.Core/README.md).

## Configuration and local data

`SteamShim.ini` has separate ownership by consumer:

- `[Main]`, `[Misc]`, `[Interfaces]`, `[DLC]` and `[Storage]` configure the injected
  runtime. They set the real and emulated App IDs, language, DLC, interface groups,
  overlay/cloak behavior and the data directory.
- `[Loader]` configures launching and injection. Native ignores that section.

See [config/SteamShim.ini](config/SteamShim.ini) for the common keys, defaults and value
rules. Core also reads optional `[UGC]` workshop titles and `[Main] SteamWebApiKey`; the
Demo guide documents `[ShimTest] Enable` for tests that write game data. The desktop editor preserves the file's other sections when it changes a profile. A
launcher-managed start passes the complete runtime INI through a named memory mapping
instead of writing another file into the game folder.

Game data defaults to `%LOCALAPPDATA%\SteamShim\Games\<RealAppId>`; the
[Core guide](src/SteamShim.Core/README.md) documents that layout. Library records, their
recovery backups and settings moves also live under `%LOCALAPPDATA%\SteamShim` and are
described in the [Launcher guide](src/SteamShim.Launcher/README.md). Desktop window
settings and the diagnostic log are covered by the
[Shell guide](src/SteamShim.Shell/README.md).
Changing `[Storage] DataDirectory` does not move existing saves. Removing a library entry
does not delete the game folder. Keep local data and profiles in separate locations when
testing multiple configurations.

## Build

Prerequisites are Windows x64, PowerShell 7, the .NET SDK selected by
[global.json](global.json) (11.0.101), Visual Studio with the MSVC x64/x86 build tools and
Windows SDK (the scripts locate them through `vswhere` when needed), and Python 3 on
`PATH`. A system .NET SDK is sufficient; the optional local `.dotnet` directory is also
honored.

Run commands from the repository root. [steam.ps1](steam.ps1) is the command router;
`./steam.ps1 help` lists the main commands and common options. The
[build guide](build/README.md#usage) lists the build, publish and import commands, and
the [test guide](tests/README.md#test-modes) lists each test mode and its switches.

Build output is organized by purpose under `artifacts/`: `dist/` holds ready-to-use
runtime, loader, launcher and demo packages; `bin/` and `obj/` hold MSBuild compiler
output; `verify/` holds canonical verified images; `reports/`, `cache/` and `work/`
hold diagnostics, reusable caches and scratch files; and `matrix/` holds
`game-matrix.ps1` output. The [Outputs section](build/README.md#outputs) of the build
guide lists every path.

| Command | Result |
|---|---|
| `./build.ps1` | Publish the x64/x86 runtime, loader, overlay, desktop applications and development test fixtures under `artifacts/`. |
| `./release.ps1` | Build and replace `release/` with the finished package. Supports `-Zip`, `-SkipGui`, `-Clean` and `-Strict`. |
| `./steam.ps1 desktop` | Publish and verify Launcher, Configurator and Updater. Select one with `-Application`. |
| `./steam.ps1 demo` | Build, sign and verify the x64/x86 Solar Run packages. |
| `./steam.ps1 generate` | Regenerate Native interface sources from the checked-in metadata and format the tree. |
| `./steam.ps1 import -SdkDirectory <dir> -Label <label>` | Import a local Steamworks SDK snapshot through catalog, evidence and generation. |
| `./steam.ps1 partner [-Version <label>...] [-SkipTest]` | Import cached Steamworks partner SDK history into the catalog, ABI evidence and generated tables. |

A development build leaves `release/` alone. A release is assembled beside the current
one and replaces it only after distribution publishing and PE architecture checks
complete. The runtime and loaders are required; the desktop apps are included only when
their publish succeeds. A typical complete release contains:

```text
release/
├─ SteamShim.dll, SteamShim.Overlay.dll, SteamShim.ini
├─ SteamShim.Loader.exe
├─ SteamShim.Launcher.exe, SteamShim.Configurator.exe, SteamShim.Updater.exe
└─ x86/SteamShim.dll, SteamShim.Overlay.dll, SteamShim.Loader.exe
```

`x86/SteamShim.Loader.exe` is required. The x86 runtime DLLs there are built on a
best-effort basis and can be absent unless the release was built with `-Strict`.

All three desktop applications are omitted when `-SkipGui` is used or their publish fails
without `-Strict`. See [publishing updates](src/SteamShim.Updater/README.md#publishing-updates)
for the GitHub release assets the Updater expects.

For a self-contained game-folder setup, copy the runtime DLLs, loader and `x86/` siblings
into the game folder. Keep a `SteamShim.ini` beside each architecture's `SteamShim.dll`
(the development x86 distribution includes its own copy; when deploying from `release/`,
place one in `x86/` as well). Set `[Main] RealAppId` and `[Loader] Exe` (or pass the
executable on the command line), and run `SteamShim.Loader.exe`. The
[loader guide](src/SteamShim.Loader/README.md) covers the full configuration. Alternatively,
start `SteamShim.Launcher.exe` and add the game to the managed library; see the
[Launcher guide](src/SteamShim.Launcher/README.md).

The build and packaging scripts, output directories, metadata inputs and release rules are
described in the [build guide](build/README.md). NativeAOT is required for the native
runtime, overlay, loader and demo; a direct `dotnet build` is not a substitute for the
publish scripts when producing runnable packages.

MinHook 1.3.4 is statically linked into `SteamShim.dll`. UPX 5.3.1 is a build-time
compressor only. Version pins and hashes are under [dependencies](dependencies).

## Test

| Command | Scope |
|---|---|
| `./test.ps1 -Quick` | Launcher and Shell suites plus isolated desktop staging checks; no live services required. |
| `./test.ps1 -Offline` | Offline suites, demo, desktop graph and packaging checks. Add `-CheckX86` for the managed and native x86 suites. |
| `./test.ps1` | Full pipeline: generation, formatting, builds, contract checks, NativeAOT publish, native smoke, protocol and x86 runtime checks. It can update generated sources. |
| `./test.ps1 -Loader` | Deterministic loader option, INI and fixture-launch checks; skips the larger end-to-end harness. |
| `./test.ps1 -Live` / `-Stealth` | Live shim and detection checks through the published demo; need a signed-in Steam client and built `Build` and `Demo` artifacts. |

The [test guide](tests/README.md) maps every suite and its runner, the shared doubles and
contract snapshots, and the CI workflow. [tests/QUALITY.md](tests/QUALITY.md) holds the
more detailed coverage and native-test limitations.

## Development workflow

Generated Native sources are checked in and derived from [build/metadata](build/metadata)
and Steamworks headers. Edit the metadata or curated generators, then run
`./steam.ps1 generate`; do not edit files under `src/SteamShim.Native/Generated` by hand.
Interface catalog and ABI evidence changes use the import workflow, and PE finalization
hides contract export names while pinning ordinals. The [tools guide](tools/README.md)
explains those inputs and commands; the [build guide](build/README.md) puts them in the
pipeline order.

[partner-releases.json](build/metadata/partner-releases.json) is the archive lockfile for
the Steamworks SDK releases offered on Valve's partner download page. The
[partner-sdk tool](tools/README.md#partner-sdk-archives) inventories, verifies, extracts
and hashes those archives without storing credentials. `imported-methods.json` and the
historical snapshots in [sdk-sources.json](build/metadata/sdk-sources.json) are generated
from them. The catalog currently covers every public header version of the ten tracked
families except the obsolete by-value `ISteamRemoteStorage005` ABI; unknown or future
versions continue through the runtime's dynamic table path.

Live checks and third-party game compatibility runs use a real Steam installation. Keep
machine-specific paths, logs, packages and test game assets out of version control.
