# SteamShim.Loader

SteamShim.Loader is a NativeAOT Windows launcher that starts a game and injects `SteamShim.dll` (or another DLL) with `LoadLibraryW`. It is the startup path for SteamShim and a general injector for running processes and child processes. One executable is built per architecture: `SteamShim.Loader.exe` for x64 and `SteamShim.Loader.x86.exe` for x86.

## Role

The loader resolves a target executable and a DLL list, starts the target in the state required by the selected mode, loads the DLLs and optionally calls a bootstrap export. The injected shim then performs the Steam emulation; the loader does not hook Steam APIs or interpret the shim's `[Main]`, `[Interfaces]` and `[Misc]` settings beyond the few cases documented below.

| Mode | Selected by | Behavior |
| --- | --- | --- |
| Direct launch | No `Inject` pattern | The started exe receives the DLL(s) before its first instruction; the loader does not watch for children. |
| Direct launch with watcher | An `Inject` pattern matches the started exe | The root is injected directly and the watcher stays active for every later matching process. |
| Launcher/watch | `Inject` patterns that do not match the started exe | The started exe runs as a launcher; every new process matching a pattern receives the DLL. Only processes created after the start are considered. |
| Attach | `--attach <pid> --dll <dll>` | Inject into an already running process. |

- `--skip` removes matching processes from launch, watch and debug injection, including the started exe. A skipped root still runs; if an `Inject` pattern is set, watch mode stays active for children.
- Patterns are case-insensitive wildcards (`*`, `?`) separated by `;` or `,`. A pattern containing `\` or `/` matches the full image path or a path tail (for example `Binaries\Win64\Game.exe`).
- `--attach` requires `--dll` and honors `--verify` and `--remove-steam-appid`.
- `--debug` uses `DEBUG_PROCESS`, injects children before their first instruction and stays attached to the whole process tree. It is the earliest injection but visible to anti-debug checks; the default direct launch is the normal choice.

## Architecture

The loader is a small console executable that P/Invokes Win32 directly. Its only project reference is `SteamShim.Common` (INI grammar and the `IniMap` transport). It injects from outside the target with `CreateRemoteThread` or `NtCreateThreadEx` plus `LoadLibraryW`, a user APC, or a thread-context hijack; hooking inside the target is the shim's job.

The launch sequence is:

1. Parse the command line and load the configuration (INI file or `--ini-map`). Command-line values win over the corresponding INI keys.
2. Resolve and check the target, working directory and DLLs. The target's PE machine decides whether the launch is delegated to the sibling loader.
3. Create the target suspended for a direct injection, normally for a launcher, or under `DEBUG_PROCESS` for `--debug`.
4. Inject the DLLs matching the target's bitness. A mixed list is allowed: entries of the wrong bitness are filtered out per target, and only an empty remainder is an error.
5. Run the bootstrap handshake, optionally verify the loaded modules, then resume the target and wait for it, watch children, run the debug loop, or return.

The x64 and x86 loaders implement the same flow. When the target's bitness differs from the loader's, the entire launch is delegated to the sibling, which repeats it with the same arguments and the INI file the first loader actually read. The x64 loader expects the x86 sibling at `x86\SteamShim.Loader.exe` or as `SteamShim.Loader.x86.exe` beside it. The x86 loader expects the x64 sibling as `SteamShim.Loader.exe` beside it, or one directory above when it is itself in `x86\`. Cross-bitness injections into children during watch and debug use the sibling's `--attach` with `--expect-creation <FILETIME>`; the creation time is captured from the process handle, so a reused PID cannot redirect the injection.

### Injection methods

| `Method` | Mechanism | Notes |
| --- | --- | --- |
| `auto` | `loadlib`, then `nt`, then `apc` | The default. `hijack` follows `apc` only when a suspended startup or debug-stopped thread is available; a running target's chain ends at `apc`. A definitive `LoadLibraryW` NULL in the target stops the chain immediately. |
| `loadlib` | `CreateRemoteThread` + `LoadLibraryW` | The classic remote-thread load. |
| `nt` | `NtCreateThreadEx` + `LoadLibraryW` | Also works when `CreateRemoteThread` is blocked. |
| `apc` | `QueueUserAPC2` / `QueueUserAPC` with an in-target completion stub | Success requires the queued call to confirm completion and the module to exist at the exact injected path. A pre-existing same-named module from another directory does not count. |
| `hijack` | Thread-context hijack with a register-saving stub | Suspended startup or debug-stopped thread only; a live running thread is refused. |

`--method` is also honored by the `--debug` loop. For `apc` and `hijack` on a suspended startup thread, a per-DLL gate holds the target thread until that DLL's bootstrap has finished, or until a bounded timeout expires. A deferred startup load is accepted only after its completion marker and a new module instance at the exact injected path are observed. A target's hard-error dialog mode stays suppressed until every queued APC load has completed, so a failed load cannot surface a modal dialog that blocks the loader.

### Bootstrap and readiness

On paths without the module-initializer handshake described below, the loader calls the configured export after loading unless `--bootstrap off` is set. The default is `SteamShim_Attach`. For `SteamShim.dll` an enabled bootstrap export is required; for other DLLs a missing export is tolerated. The call runs on a thread in the target with the module base as its only argument and uses the C calling convention (`__cdecl`) on both architectures, so custom exports must be declared `__cdecl`. The finalized x64 `SteamShim.dll` hides its contract export names and pins `SteamShim_Attach` at ordinal 50; the loader falls back to that ordinal for the default export only. Custom exports are resolved by name.

An x64 direct launch of `SteamShim.dll` with the default bootstrap, or with `off`, uses the shim's load-time bootstrap instead of an explicit call. The loader creates a readiness event and announces it as `STEAMSHIM_READY_EVENT`. With synchronous `loadlib`/`nt` injection it waits up to 15 seconds for the shim to signal before resuming the game; a timeout is an injection failure. With `apc`/`hijack` on a suspended startup thread the module loads only after resume: the loader then waits for readiness with a 20-second idle budget while the per-DLL startup gate holds the startup thread, and a timeout there also fails the injection. With effective `HideModule` the loader also sets `STEAMSHIM_EARLY_CLOAK=1`. The shim captures and removes both variables before the game runs, and the loader closes the event handle once the shim is ready.

The managed module initializer starts a worker thread (it must not block under the loader lock) and is also a fallback for a plain `LoadLibrary` in x64 images. The finalized x64 image additionally wraps its PE entry point so process attach starts `SteamShim_BootstrapWorker`; that worker shares the same idempotent attach gate without the managed worker's grace delay. x86 has no automatic load-time worker and always uses the explicit path below.

The explicit export call is the initialization path the loader selects where that handshake is not available: x86 targets (NativeAOT x86 does not run the module initializer on load), `--attach`, `--debug`, watch mode, custom bootstrap exports and `STEAMSHIM_DISABLE_SELF_BOOTSTRAP=1` or `true`. `SteamShim_Attach` is also an idempotent synchronization barrier for hosts that drive the shim themselves: it returns nonzero once attach has completed and succeeds on later calls. In a finalized x64 image, `STEAMSHIM_DISABLE_SELF_BOOTSTRAP` suppresses only the managed initializer and the loader readiness handshake; the PE-entry worker still starts on load. A raw x64 publish has no PE-entry worker.

`--verify` requires every injected module to be loaded after injection. Ordinary `loadlib`/`nt` launches use a name-based check, or the self-bootstrap readiness event. The non-debug APC/deferred path and non-hidden cross-bitness sibling injections also enforce the exact injected path. The `--debug` loop accepts a newly loaded same-named instance together with its completion marker, and a hidden sibling shim is accepted from the sibling's successful verification instead of the parent's module-list check. A failed direct verification reports exit code 4; in watch or debug mode it counts as a failed injection and exits 4 only when every attempt failed.

### SteamShim module settings

The loader reads `[Misc] HideModule` from the effective shim configuration and otherwise leaves the shim's settings alone. `[Misc] Overlay` is true when omitted; the shim then loads `SteamShim.Overlay.dll` from its own directory and starts the overlay session once the game owns a Steam session. The loader has no overlay switch. A game needs the shim's configuration next to `SteamShim.dll` (or in the `--ini-map` mapping); the loader's own INI is not automatically the shim's configuration unless it is the same file.

`[Misc] HideModule=true` (default false) makes the shim unlink itself and the overlay DLL from the PEB loader lists and wipe their name and path buffers at attach. PE headers stay mapped so a game can still resolve `CreateInterface` through `GetProcAddress`. For an x64 direct launch that uses the module-initializer handshake (no watch or debug, default/off bootstrap, self-bootstrap enabled, readiness event created), the loader sends `STEAMSHIM_EARLY_CLOAK=1`; the managed initializer then hides the module before the game executes its first instruction (while still suspended for `loadlib`/`nt`, or while the startup gate holds the thread for `apc`/`hijack`). Other paths do not get that flag, so their cloak happens at attach, after the module has become visible. Cloaking is failure-tolerant: if it fails, the shim continues uncloaked.

The *effective* `HideModule` comes from the `--ini-map` mapping when one is used; otherwise it comes from the `SteamShim.ini` beside `SteamShim.dll`. A different loader-only INI (for example `SteamShim.Loader.ini`) does not decide it. With effective `HideModule=true`, a direct launch detaches after injection unless watch, `--debug` or `--remove-steam-appid` is active; `--no-wait` also detaches. Hiding removes loader-list evidence only: the mapped image, code origins and threads remain visible to a memory scan. The demo's exposure audit reports those.

### Configuration map transport

`--ini-map <name>` reads the complete runtime INI from a named mapping created by the launcher; no INI file is written. It cannot be combined with `--ini`. The map is authoritative for the loader's decisions, including `[Misc] HideModule`, and wins over a sidecar beside the DLL. For a started game the loader passes the map name in `STEAMSHIM_INI_MAP`; the shim reads the mapping instead of its sidecar.

With `HideModule=true` the loader removes `STEAMSHIM_INI_MAP` from the game's environment and creates an opaque per-target-PID mapping that the shim opens by its own PID. It releases that mapping after the shim confirms it was read, or keeps it until loader exit if consumption cannot be confirmed. A direct launch can release the launcher's handoff mapping early; watch and debug keep it for later cross-architecture child injections.

### steam_appid.txt guard

`[Loader] RemoveSteamAppId=true` (`--remove-steam-appid`) handles games whose shipped `steam_appid.txt` makes Steam restart them outside the shim. The loader moves an existing `steam_appid.txt` next to the target exe to `steam_appid.txt.steamshim-bak` for the run and restores it on exit; a new file the game creates itself wins. A leftover backup from a crashed run is recovered before the next launch. For `--no-wait` and `--attach`, restore is performed by a helper bound to the target PID and creation time.

The demo is the opposite case: Solar Run requires its local `steam_appid.txt` for App 480 and must not be launched with `RemoveSteamAppId`.

## Dependencies

- Windows x64 or x86. The loader is published as a self-contained NativeAOT executable; the target machine does not need a .NET runtime.
- [SteamShim.Common](../SteamShim.Common/README.md) for the shared INI grammar and the configuration map format. Nothing in `SteamShim.Core`, `SteamShim.Native` or `SteamShim.Overlay` is referenced by the loader.
- Optional: the matching sibling loader for the other architecture. Without it, targets of that bitness cannot be launched or injected.
- Building needs the .NET SDK selected by [global.json](../../global.json) and the Visual Studio C++ build tools with the NativeAOT linker.

## Configuration

The loader reads command-line arguments and an optional INI file; command-line values win. With no arguments and no discoverable INI it prints help and exits with code 2.

For a file-based launch the first existing candidate wins:

1. `--ini <file>` (the file must exist; an explicitly requested file never falls back to auto-discovery)
2. `SteamShim.ini` next to the loader executable
3. `SteamShim.ini` in the current directory (non-elevated only)
4. `<loader-name>.ini` next to the loader, for example `SteamShim.Loader.ini`

An elevated loader drops the current directory from auto-discovery and validates the chosen file; see [Elevated runs](#elevated-runs). `--ini-map <name>` replaces file lookup and cannot be combined with `--ini`.

`[Loader]` is the only section whose keys configure the loader. The shared INI grammar accepts `true`/`false`, `1`/`0`, `yes`/`no` and `on`/`off` for booleans and strips surrounding quotes. An invalid boolean produces a warning and is treated as false; an invalid number produces a warning and keeps the default. An unknown `Method` aborts with exit code 2. Keys in other sections are ignored except `[Misc] HideModule`, which the loader reads from the same effective file as described above. See [config/SteamShim.ini](../../config/SteamShim.ini) for the commented runtime and loader reference.

A minimal loader configuration, runnable by double-clicking `SteamShim.Loader.exe`:

```ini
[Loader]
Exe=MyGame.exe
Dll=SteamShim.dll
Method=auto
Bootstrap=SteamShim_Attach
```

## Usage

```text
SteamShim.Loader.exe <game.exe> [options]
SteamShim.Loader.exe --exe <game.exe> [--inject <pattern>] [options]
SteamShim.Loader.exe --attach <pid> --dll <dll> [options]
```

The first positional argument is the target exe, the second is a DLL list. `--dll` may be given repeatedly; `--exe` uses the last value. Relative target names are resolved from the current directory and then the loader directory (elevated runs use the loader directory only). Relative DLL names are resolved from the working directory, the target directory, the current directory (non-elevated only) and the loader directory; the default `SteamShim.dll` uses the same order. `--attach` looks in the target exe's directory first, then the current directory (non-elevated only) and the loader directory. An absolute path is used as given, but still has to exist and, when elevated, pass the trust policy.

| Option | INI key | Meaning |
| --- | --- | --- |
| `--exe <path>` | `Exe` | Target executable. |
| `--dll <dlls>` | `Dll` | DLLs to inject, repeated or separated by `;` only. Default: `SteamShim.dll`. |
| `--inject <patterns>` | `Inject` | Process names or path patterns to inject in the launcher/watch case. |
| `--skip <patterns>` | `Skip` | Never inject matching processes in launch, watch or debug. Defaults: `UnityCrashHandler*.exe`, `crashpad*.exe`, `steamerrorreporter*.exe`, `conhost.exe`. Explicit `--attach` ignores skip. |
| `--method <name>` | `Method` | `auto` (default), `loadlib`, `nt`, `apc` or `hijack`. |
| `--bootstrap <export>` | `Bootstrap` | Export called after load. Default `SteamShim_Attach`; `off` skips the call. |
| `--spoof-parent <name\|pid\|off>` | `SpoofParent` | Default `explorer.exe`. GUI targets only; a failure falls back to a normal launch, never an error. |
| `--args <text>` | `Args` | Passed to the game unchanged. Everything after `--args` is the game command line; `--args=<text>` passes the inline value verbatim. |
| `--workdir <dir>` | `WorkDir` | Working directory for the game. Default: the target exe's directory. |
| `--attach <pid>` | — | Inject into an already running process. Requires `--dll`. |
| `--expect-creation <FILETIME>` | — | Binds `--attach` to one process instance. Set automatically by sibling delegation; a mismatch exits 4. |
| `--debug` | `Debug` | Follow the process tree with `DEBUG_PROCESS` and inject children before their first instruction. |
| `--verify` | `Verify` | Require each injected DLL to be loaded after injection; non-debug APC/deferred and non-hidden sibling injections also enforce exact-path identity. |
| `--remove-steam-appid` | `RemoveSteamAppId` | Move an existing `steam_appid.txt` aside for the run and restore it afterwards. |
| `--no-wait` | `NoWait` | Exit after injection. Rejected with `--debug`, and when an `Inject` pattern would inject nothing before exit (the started exe is not matched or is skipped). |
| `--minimize` | `Minimize` | Start minimized without focus change. |
| `--pollms <ms>` | `PollMs` | Watch poll interval, clamped to 10–5000 ms. Default 25. |
| `--linger <sec>` | `Linger` | Seconds to keep watching after the last process exits, clamped to 0–3600. Default 5. |
| `--show-console` / `--hidden` | `ShowConsole` | Keep the loader console visible / select the default hidden console. |
| `--ini <file>` | — | Configuration file. |
| `--ini-map <name>` | — | Read configuration from a named mapping (launcher-managed starts). |
| `--log <file>` | `Log` | Additional log file. |
| `--verbose`, `-v` / `--quiet`, `-q` | `Verbose` / `Quiet` | Detailed output / errors only. |
| `--help`, `-h`, `-?` | — | Print help and exit 0. |

After the start the loader normally brings the target's window to the foreground; `--minimize` and `--no-wait` skip that. The loader console is hidden after the start unless `--show-console` is given.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Success. A normal launch returns the target's exit code once it exits; `--no-wait` and the automatic `HideModule` detach return 0 after injection. |
| 2 | Usage or configuration error: bad options, unreadable or invalid INI, missing target/DLL/sibling, invalid `--no-wait` combination, or a refused trust-policy input. |
| 3 | Launch failed. |
| 4 | Injection or verification failed. In watch and debug mode the loader returns the root process's exit code unless injection attempts were made and all of them failed. |
| 99 | Unexpected error. |

## Elevated runs

When the loader token is elevated (UAC) it applies a fail-closed trust policy, because code or configuration from a user-writable location would run with administrator rights.

- **No current-directory lookup.** The current directory is not a search location for an elevated loader's target, DLLs, auto-discovered INI or sibling loader. Explicit paths are validated by the same policy.
- **Trusted paths only.** Every component of the target exe, injected DLL, sibling loader, INI and explicit `--workdir` path must be owned by `SYSTEM`, `Administrators`, `TrustedInstaller` or a service SID. For a file in that list and its immediate parent (and for the `--workdir` directory itself), the DACL must grant no write-like access to an untrusted principal: write, append/create, write extended attributes, write attributes, delete, delete-child, write-DAC, write-owner, generic write/all or maximum allowed. Higher ancestors may not let an untrusted principal delete or rename the path, change its DACL/owner or take it over; create-child rights for other names in an ancestor are allowed. Reparse points, network paths, unreadable security descriptors and NULL DACLs are refused.
- **Locked for the run.** Each validated file is opened for read without write or delete sharing and held for the loader lifetime, so it cannot be replaced before `LoadLibraryW` or `CreateProcessW`. The sibling repeats the preflight in its own process.
- **Shim sidecar.** An existing `SteamShim.ini` next to `SteamShim.dll` must pass the same trust check and is held open before the loader derives `HideModule` or accepts the cross-bitness `--verify` exception. An untrusted or unlockable sidecar is refused with exit code 2. With `--ini-map` the map is authoritative and wins over the sidecar; an elevated `--attach` target or watched process with a non-hidden map can still fall back to its sidecar, so it is validated too.
- **Children.** In elevated `--debug` and watch runs an untrusted child image is never injected. `--debug` terminates it before its first instruction; watch refuses the injection and counts it as failed. The trust decision is made before the creation-time and bitness checks.
- **Refusals.** The message names the path and the reason. The loader exits 2, or 4 when a later sibling-DLL injection step is refused.

Do not elevate a game, loader or configuration that lives in a user-writable directory (a Steam library under the user profile, Downloads, a developer checkout). Install them in an administrator-owned location if elevation is required, and use elevation only when the target's access rights genuinely need it. An explicit `--dll` or `--ini` is not an override of the policy.

## Diagnostics

- `--log <file>`, `--verbose`, `--quiet` and `--show-console` control the loader's own output.
- `SHIM_DEBUG_LOG=<file>` is inherited by the target. The shim writes its bootstrap, hook, cloaking and overlay trace there.
- `SHIM_COMPAT_REPORT_DIR=<directory>` makes each game process write `steamshim-compat-<pid>.json` with the live-registry state, discovery source and per-interface adapter decisions.
- `STEAMSHIM_DISABLE_SELF_BOOTSTRAP=1` or `true` makes the loader choose the explicit bootstrap path by suppressing the managed module-initializer worker and readiness handshake. A finalized x64 image's PE-entry worker still starts on load.
- The loader passes its environment to the target apart from the loader-managed handshake, map and delegation variables described above.
- `STEAMSHIM_LOADER_TEST_*` hooks are test-only and inert unless `STEAMSHIM_LOADER_TEST_MODE=1` is inherited and the token is not really elevated. The loader harnesses own their test-only settings; production invocations leave them unset. See the [loader coverage notes](../../tests/QUALITY.md#loader).

## Build and test

```powershell
dotnet publish src\SteamShim.Loader -c Release -r win-x64
dotnet publish src\SteamShim.Loader -c Release -r win-x86
```

Output: `artifacts\managed\bin\SteamShim.Loader\Release\net11.0\win-<rid>\publish\SteamShim.Loader.exe`. `./build.ps1` publishes both architectures into `artifacts\loader-dist`, the x64 image as `SteamShim.Loader.exe` and the x86 image as `SteamShim.Loader.x86.exe`. Ship both, because the x64 loader delegates x86 targets to its sibling. The .NET SDK pinned by [global.json](../../global.json) and the Visual Studio C++ build tools are required.

Tests:

- `./steam.ps1 test -Loader` runs the deterministic loader option and INI checks without Steam.
- `pwsh -File tests\SteamShim.Loader.Tests\run-loader-checks.ps1` publishes the loader and its fixture targets, assembles `artifacts\loader-dist` and runs the end-to-end injection scenarios. Run it non-elevated; the trust policy correctly refuses the user-writable test fixtures when it is elevated. The suite covers option/INI handling, injection fallbacks, watch and debug paths, cross-bitness delegation and simulated-elevation cases with fixture DLLs. `--debug` and `RemoveSteamAppId` are tested here rather than against the demo.
- `pwsh -File tests\Check-Shim.ps1` and `pwsh -File tests\Check-Stealth.ps1` are the live harnesses that drive the signed Solar Run demo through the loader. Both need a running, signed-in Steam client and the `Build` and `Demo` artifacts. [tests/README.md](../../tests/README.md) describes the harnesses and their switches. The demo requires its own `steam_appid.txt` for App 480, so it is not used for `--debug` or `RemoveSteamAppId`.

## Related documentation

- [SteamShim](../../README.md) — project map, quick start and build commands.
- [SteamShim.Native](../SteamShim.Native/README.md) — the shim DLL, bootstrap, hooks and interface wrapping.
- [SteamShim.Overlay](../SteamShim.Overlay/README.md) — the overlay host loaded by the shim.
- [SteamShim.Configurator](../SteamShim.Configurator/README.md) — desktop editor for `SteamShim.ini`.
- [SteamShim.Launcher](../SteamShim.Launcher/README.md) — launcher-managed starts and the `--ini-map` transport.
- [SteamShim.Shell](../SteamShim.Shell/README.md) — shared desktop controls, dialogs and profile handling.
- [tests/README.md](../../tests/README.md) — test suites, harnesses and test-only switches.
- [build/README.md](../../build/README.md) — build pipeline and artifact layout, including `build.ps1`.
- [tools/README.md](../../tools/README.md) — code generation, PE finalization and ABI tooling.
