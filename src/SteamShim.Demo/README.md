# SteamShim.Demo

Solar Run is a small standalone game for Windows x64 and x86 and the reference test application for SteamShim. Fly a ship through every crystal on a course as fast as possible. Published builds are NativeAOT, call Valve's Steamworks API directly through its native library, and include package integrity checks, runtime protection and an exposure audit. The demo runs without SteamShim; its optional shim test checks a loaded `SteamShim.dll`.

![Sunset Ridge before takeoff with all eight crystals, the diagnostics panel and Steam status visible](../../assets/screenshots/demo-sunset-ridge.png)

*Sunset Ridge in a live Steam session, with player details hidden and the [exposure audit](#exposure-audit) skipped for this test.*

## Role

- **Playable game.** A Raylib flight game with two courses, a crystal-collecting goal, a timer that starts on the first move, and pause while the Steam Overlay is open or the window loses focus. Controls are listed under [Controls](#controls).
- **Independent Steamworks application.** It uses the flat Steam API to check App and DLC licenses, track overlay state and open the friends overlay; the game draws its own diagnostics. It does not need SteamShim, its loader or its overlay to run.
- **Integrity and audit fixture.** The same executable verifies its package, checks its own runtime state and audits observable shim exposure. The live harnesses use it because it exercises a real game and Steam session, and its checks distinguish a clean package, deliberate injection and tampering. Published NativeAOT normal runs reject injected modules; `--shim-test` is the opt-in mode that expects one.

## Architecture

`Program` parses the options, applies Windows mitigations, verifies the package and starts runtime protection before Steam or graphics load. It then starts a Steam session, runs either the normal-run exposure audit or the `--shim-test` suite, and opens the game window unless Steam requested a restart, provided rendering is still possible and either integrity checks passed or the only package failure is the Steam API. License or Steam failures are drawn in the locked window when that window opens. Every report and probe is a `Snapshot` serialized as JSON.

### Integrity and runtime protection

The executable is checked against its `.exe.sha256` and the detached ECDSA P-256 `.exe.sig` made at publish with the public key embedded in the executable. `steam_api64.dll`/`steam_api.dll` and `raylib.dll` must match pinned SHA-256 hashes. Verified files are held open without write or delete sharing. Executable PE sections of the main module, the Steam API library and raylib are also compared with the files on disk, with relocations applied, so changes confined to memory are detected.

The process restricts DLL search to the application directory and System32, blocks remote and low-integrity images, prefers System32 and disables legacy extension points. Published builds require Control Flow Guard. The demo reads the effective policies back and blocks play when a required restriction is missing. These settings affect only the demo process.

Protection is refreshed before Steam starts, after initialization and about once a second during play. Fields report `clear` or `valid` on success and `detected`, `invalid` or `unavailable` otherwise; an unavailable check blocks play as well. `protectionFinding` summarizes findings.

| Report field | What is checked |
| --- | --- |
| `nativeDebugger`, `managedDebuggerAttached` | The managed debugger plus `IsDebuggerPresent`, `CheckRemoteDebuggerPresent`, PEB `BeingDebugged`/`NtGlobalFlag`, `NtQueryInformationProcess` debug port/object/flags, and hardware breakpoint registers. |
| `hooking` | Import address table entries against export addresses resolved independently from the original files, including API sets and forwarded exports. For security-sensitive `kernel32.dll`, `ntdll.dll` and `bcrypt.dll` exports, the first 32 bytes are compared with a clean on-disk copy. |
| `codeIntegrity` | Executable PE sections of the main module and the Steam API/raylib images as they load, against disk. |
| `dllInjection` | Loaded-module audit: unexpected modules in the application folder, unsigned third-party modules, unsigned modules in non-system Windows subdirectories, copies of the Steam API or raylib outside the package, and modules loaded from `%TEMP%`. |
| `steamApiSignature`, `emulator` | WinVerifyTrust on the Steam API library, its pinned hash, and whether the loaded library is the expected one. |

These protections run in user mode. They cannot prevent kernel, hypervisor or hardware attacks, replacement of the whole build or targeted changes to the verifier, and the demo provides no server-side validation of game state and no anti-cheat service. It never uploads executables, reports or game data. Security software that installs inline hooks in `ntdll.dll` or `KernelBase.dll` can legitimately trip `hooking` and block play. The Steam DRM wrapper is not applied; `steamDrmWrapper` remains `notApplied`.

### Exposure audit

Normal runs, meaning runs without `--shim-test`, perform a mandatory audit after the Steam session starts if the earlier checks passed. Its results are stored in `integrity.checks`: `exposure.client-signature`, `exposure.interface-origin`, `exposure.client-exports`, `exposure.client-handle`, `exposure.client-path-env`, `exposure.registry-redirect`, `exposure.hidden-image`, `exposure.hooks`, `exposure.overlay-thread`, `exposure.local-artifacts`, `exposure.steam-app-id`, `exposure.loader`, `detection.environment` and `detection.ini-map`. If the earlier checks already failed, the audit records one failed `audit.not-run` check instead.

These are structural and observable exposure checks, not only PEB membership checks. They ask whether the Steam client modules are Valve-signed, whether live interface vtables and methods resolve to Valve code, whether a shim image or shim-owned threads can be found by memory scans, whether the loader has exited, and which local artifacts or environment markers are present. `HideModule` hides the module from the loader lists but not the mapped image, interface provenance or shim-owned threads; a normal run with the hidden shim therefore fails the audit (`integrity.failure="exposure"`, exit code 3) and blocks play. `exposure.hooks` attributes hooks installed by Valve's own overlay or client, but fails the shim's hooks, other detours and unbacked targets.

### Shim test

`--shim-test` runs a live suite against a loaded `SteamShim.dll` after Steam starts instead of the normal-run audit. Results are stored under `shim`: `module`, `dataDirectory`, `checks` (each with `category`, `name`, `status`, `detail`), `passed`, `passedCount`, `failedCount`. The suite checks the module's exports and vtable, calls Core and native functions through the loaded APIs, and checks the data directory, hooks and interface wrapping. It adds the detection and exposure checks as required entries. Without the module `setup.module` fails; `--wait-shim` waits for it and `--start-delay` delays startup. Some checks write achievements, statistics or inventory, so the live harness enables `[ShimTest] Enable=true` and uses an isolated data directory.

The functional harnesses set the test-only environment variable `STEAMSHIM_TEST_NO_EXPOSURE_AUDIT=1` for scenarios that exercise injection or startup; this skips the exposure checks and prints that the audit was skipped. The clean and hidden-shim audit scenarios run without it. `SHIM_TEST_LOG=<file>` records startup and check traces. These are test-only variables, not user-facing options.

## Dependencies

- Windows x64 or x86, and a GPU/driver that exposes OpenGL 3.3 for the game window.
- To build and publish: the .NET SDK selected by [global.json](../../global.json), the Visual Studio C++ build tools (NativeAOT linker), and PowerShell 7 for the scripts. Published builds are self-contained and need no .NET runtime.
- `Raylib-cs` 7.0.2 supplies `raylib.dll`; `Facepunch.Steamworks.Native` 1.65.1 supplies `steam_api64.dll` on x64 and `steam_api.dll` on x86. Package versions are locked in `packages.lock.json` for x64 and `packages.win-x86.lock.json` for x86; [Integrity.cs](Integrity.cs) pins the binary hashes.
- A running, signed-in Steam client that licenses the configured app. The default is Valve's sample app Spacewar (480) with test DLC 110902.

## Usage

### Controls

The timer starts when the ship first moves and stops on the last crystal. A run is paused while the Steam Overlay is open or the window is not focused.

| Control | Action |
| --- | --- |
| WASD or arrow keys | Fly |
| R | Restart the current course |
| Tab | Switch between Sunset Ridge (8 crystals) and Aurora Pass (12 crystals, requires the DLC) |
| F2 or the on-screen friends button | Open the friends list in the Steam Overlay |
| F3 or the on-screen diagnostics button | Cycle diagnostics, Windows security details and, after `--shim-test`, the shim test results |
| Shift+Tab | Toggle the Steam Overlay with Steam's default shortcut |
| Esc | Quit |

### Running

Run from the repository root in PowerShell 7:

```powershell
./steam.ps1 demo
./artifacts/dist/demo/x64/SteamShim.Demo.exe        # x64
./artifacts/dist/demo/x86/SteamShim.Demo.exe        # x86
```

The command builds, signs and verifies both packages and does not need Steam. Each package contains six files that must stay together: `SteamShim.Demo.exe`, `SteamShim.Demo.exe.sha256`, `SteamShim.Demo.exe.sig`, `raylib.dll`, the architecture's Steam API library and `steam_appid.txt` for App 480. See [Build and test](#build-and-test) for the options.

### Licensing and the DLC course

By default the demo uses Valve's sample app Spacewar (480) and the public test DLC 110902. Steam may display Spacewar in your activity. The test IDs provide no proof of ownership of a commercial game.

- For App 480 the local `steam_appid.txt` must contain exactly the bytes `480`, optionally followed by LF or CRLF. Spaces, a byte order mark, UTF-16 and extra bytes are rejected. The file makes `SteamAPI_RestartAppIfNecessary` skip the Steam relaunch, so the demo can run from its package. For a custom App ID the file must be absent; `--probe` skips the restart request for a custom app.
- After `SteamAPI_InitFlat`, the running App ID must match the game, and both `BIsSubscribed()` and `BIsSubscribedApp(appId)` must be true. The player and license owner must be individual accounts in the same Steam universe; the owner must match unless Steam confirms Family Sharing. A timed trial expires at its reported limit; an offline license confirmed by Steam is accepted. An account change or an IPC failure ends the session (`accountChanged`, `steamIpcFailure`) and requires a restart.
- **Aurora Pass** is the built-in second course. It requires `BIsSubscribedApp(dlcId)` and `BIsDlcInstalled(dlcId)`. The demo checks about once per second and on license/DLC events, maps the result to `dlcUnlocked`, and resets the run when access is lost. It never purchases, installs or activates DLC.

The demo initializes Steam before OpenGL and uses Manual Dispatch to process overlay callbacks every frame. `F2` or the friends button calls `ActivateGameOverlay("Friends")` when Steam reports the overlay enabled. `--open-overlay` makes the same request once after the window opens.

### Command line

| Option | Behavior |
| --- | --- |
| `--probe` | Prints the JSON snapshot to stdout without opening a window. It still initializes Steam and runs the package, protection and audit checks (or the shim test suite with `--shim-test`). |
| `--report FILE.json` | Writes the snapshot about twice a second during play and a final snapshot on exit. |
| `--seconds 1..3600` | Closes the game window after this many seconds. |
| `--capture FILE.png` | Saves one screenshot of the game window. |
| `--open-overlay` | Requests the friends list once when the overlay is ready. |
| `--shim-test` | Runs the live shim checks after Steam starts and records them under `shim`; adds the exposure and detection checks as required entries. Also works with `--probe`. |
| `--wait-shim 1..60000` | Maximum wait for the SteamShim module in milliseconds. Requires `--shim-test`. |
| `--start-delay 0..60000` | Delays startup by this many milliseconds. Requires `--shim-test`. |

`--seconds`, `--capture` and `--open-overlay` require a window and are rejected with `--probe`. `--wait-shim` and `--start-delay` require `--shim-test`. A report path must end in `.json` and a capture path in `.png`; relative paths resolve from the caller's working directory. Steam's native library may write messages to stderr while the probe prints JSON to stdout.

```powershell
# Query Steam and the protection state without a window
$state = & ./artifacts/dist/demo/x64/SteamShim.Demo.exe --probe --report artifacts/reports/demo-state.json | ConvertFrom-Json
$state.status; $state.integrity.failure

# Open the window, request the overlay and run for eight seconds
./artifacts/dist/demo/x64/SteamShim.Demo.exe --seconds 8 --open-overlay --report artifacts/reports/demo-window.json
```

### Report

`--report` and `--probe` emit the same object. It uses `schemaVersion: 1`, camelCase property names, a UTC `capturedUtc`, an `architecture` of `x64` or `x86`, and `exitCode` matching the process exit code. SteamIDs are strings. Top-level fields include `status`, `launch`, `error`, `steam`, `integrity`, `shim`, `overlayRequested`, `overlayActive`, `overlayEvents`, `playable`, `dlcUnlocked`, `course`, `collected`, `total`, `seconds`, `finished`, `paused`, `licenseChecks`, `licenseEvents`, `expectedAppId` and `dlcAppId`.

- `status` is `ready` when the base game is playable. Other values include `restartRequested`, the license failures `wrongApp`, `noLicense`, `invalidAccount`, `accountChanged`, `ownerMismatch` and `trialExpired`, plus `steamUnavailable`, `invalidAppFile`, `steamIpcFailure`, `steamShutdown` and `integrityFailed`. `steam` is null before the first license read and after the session stops; use `dlcUnlocked` for Aurora Pass access (it is false when `steam` is null). `steam.dlcStatus` is present only with a license snapshot and is `baseGameLocked`, `notLicensed`, `notInstalled` or `ready`.
- `integrity` holds `passed`, `failure`, the protection fields above, the effective `windows` policies and, in normal runs, the audit `checks`. `integrity.failure` names the blocking category, one of `buildType`, `executable`, `signature`, `dllRestrictions`, `controlFlowGuard`, `raylib`, `steamApi`, `debugger`, `hooking`, `dllInjection`, `codeIntegrity`, `steamApiSignature`, `emulator` and `exposure`.
- `shim` is null unless `--shim-test` ran; otherwise it holds `module`, `dataDirectory`, `checks`, `passed`, `passedCount` and `failedCount`.
- `overlayRequested` records a request, `overlayEvents` counts `GameOverlayActivated_t` callbacks, and `overlayActive` is the current state. `licenseChecks` counts license queries; `licenseEvents` counts incoming license and DLC notifications; several notifications in one frame trigger a single query.

Reports and screenshots may contain the player's name and SteamID. The demo keeps these files local.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Base game available; with `--shim-test`, all checks passed. |
| 1 | Runtime or file error. |
| 2 | Steam, a required interface or the App ID file is unavailable or invalid, including `steamIpcFailure`. |
| 3 | Package, runtime protection, Windows policy or the default exposure audit failed. |
| 4 | `wrongApp`, `noLicense`, `invalidAccount`, `accountChanged`, `ownerMismatch` or `trialExpired`. |
| 5 | Restart through Steam requested. |
| 6 | The game reached `ready` but at least one `--shim-test` check failed. |
| 64 | Invalid arguments. |

## Build and test

### Build and package

```powershell
./steam.ps1 demo
```

The command publishes, signs and verifies both packages into `artifacts\dist\demo\x64` (x64) and `artifacts\dist\demo\x86` (x86). Steam may stay closed; `release/` is not changed. Release publishing optimizes for size and omits the PDB and import library.

| Option | Effect |
| --- | --- |
| `-Check` | Also run the demo's offline tests. |
| `-Clean` | Rebuild both architectures with fresh intermediate files and new signing keys. |
| `-Zip` | Also write `artifacts/dist/demo/SteamShim.Demo-win-x64.zip` and `artifacts/dist/demo/SteamShim.Demo-win-x86.zip`. |

Options can be combined. The script fingerprints the project inputs, settings, SDK version, Git revision, public keys and package contents, and reuses packages only when everything matches. Changed packages are published and verified in temporary directories before replacing the existing copies. Use `-Clean` after changing the local C++ toolchain.

For a different Steamworks app, set both IDs and publish to a fresh output directory:

```powershell
dotnet publish src\SteamShim.Demo -c Release -r win-x64 -o artifacts\dist\demo-partner\x64 `
    -p:SteamAppId=$myAppId -p:SteamDlcId=$myDlcId
dotnet publish src\SteamShim.Demo -c Release -r win-x86 -o artifacts\dist\demo-partner\x86 `
    -p:SteamAppId=$myAppId -p:SteamDlcId=$myDlcId
```

The IDs must be distinct positive integers. A custom-App package omits `steam_appid.txt`, and the demo refuses to start if one is present.

### Signing and package checks

Each direct `dotnet publish` creates a fresh ECDSA P-256 key pair in memory, embeds the public key in the executable, signs the executable with SHA-256 and discards the private key. The detached `.exe.sig` verifies the local package; Windows Authenticode is a separate certificate system. The public key is written to the intermediate `DemoSigningKey.pub`:

`artifacts\obj\SteamShim.Demo\native-build\Release\net11.0-windows\win-x64\DemoSigningKey.pub` (or `win-x86`)

Publishing again replaces it. Keep the public key with an archived build: replacing the executable can replace its self-check. `Check-Publish.ps1` verifies the signature against the separately stored key before it runs the package; pass `-PublicKeyFile` for an archived key. A repeated `./steam.ps1 demo` reuses the signed package without storing a private key.

### Development builds

`dotnet build src\SteamShim.Demo -c Release` and `dotnet run --project src\SteamShim.Demo -c Release` use a separate managed, self-contained build under `artifacts\bin\SteamShim.Demo\`. They default to x64; pass `-r win-x86` for x86. Executable hash and signature report `development`, and NativeAOT/Control Flow Guard are not required. `native-build` directories hold publish intermediates only.

### Tests

Offline tests need neither Steam nor a window; each case uses its own temporary directory.

```powershell
dotnet test tests\SteamShim.Demo.Tests -c Release
dotnet run --project tests\SteamShim.Demo.Tests -c Release
./steam.ps1 demo -Check
```

They cover license and DLC transitions, trial expiry, both courses and pause state, command-line validation, report serialization, package and signature handling, runtime protection and the exposure checks. `pwsh -File tests\SteamShim.Demo.Tests\Check-Publish.ps1` verifies an existing package against its trusted public key before launching it, then runs temporary copies with missing or modified files and compares exit codes with reports. With `-LiveOverlay` it also runs the published game for eight seconds and checks the license, DLC, overlay and capture results. Its options are `-PublishDir`, `-Architecture x64|x86`, `-PublicKeyFile` and `-LiveOverlay`; `-LiveOverlay` needs Steam.

The live harnesses need a running, signed-in Steam client and artifacts from `./build.ps1` and `./steam.ps1 demo`:

- `tests\Check-Shim.ps1` injects the signed demo through `SteamShim.Loader.exe` and checks functional startup and injection paths.
- `tests\Check-Stealth.ps1` checks detection and the mandatory exposure audit, including clean and hidden-shim audit scenarios.

Both accept `-SkipX86` and `-KeepWork`; `Check-Stealth.ps1` also accepts `-SkipFunctional`. [tests/README.md](../../tests/README.md) describes the harness matrix, requirements and switches. The demo is not used for the loader's `--debug` or `RemoveSteamAppId` tests: its debugger check detects the debug loop and it needs its local `steam_appid.txt`.

## Related documentation

- [SteamShim](../../README.md) — project map, quick start and build commands.
- [SteamShim.Loader](../SteamShim.Loader/README.md) — injection, bootstrap, configuration and live-check entry points.
- [SteamShim.Native](../SteamShim.Native/README.md) — the shim runtime and the interfaces the shim test exercises.
- [SteamShim.Overlay](../SteamShim.Overlay/README.md) — the overlay host behind the friends overlay.
- [SteamShim.Configurator](../SteamShim.Configurator/README.md) — desktop editor for `SteamShim.ini`.
- [SteamShim.Launcher](../SteamShim.Launcher/README.md) — desktop library manager and launcher-managed starts.
- [SteamShim.Shell](../SteamShim.Shell/README.md) — shared desktop controls, dialogs and profile handling.
- [tests/README.md](../../tests/README.md) — test suites and live harnesses.
- [build/README.md](../../build/README.md) — build pipeline and `Publish-Demo.ps1` details.
- [tools/README.md](../../tools/README.md) — generators, PE finalization and ABI tooling.
- [config/SteamShim.ini](../../config/SteamShim.ini) — shim configuration reference.
