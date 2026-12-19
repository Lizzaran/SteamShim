# SteamShim.Loader

Universal startup loader with DLL injection (C# / NativeAOT / .NET 11).
It launches a game executable and injects `SteamShim.dll` (or any other DLL)
via `LoadLibraryW` into the target process — as a replacement for proxy
solutions such as the modified `winmm.dll`.

Included in the repo as project `src\SteamShim.Loader` in `SteamShim.sln`
(solution folder `src`) and in `tests\Quality.slnx`.

## Configuration: SteamShim.ini (section [Loader])

> 💡 Comfortable alternative to hand editing: **`SteamShim.Configurator.exe`**
> (Avalonia GUI, shipped in the same bundle) edits this file with validation,
> file dialogs and a CLI preview — details in the project README at
> `src\SteamShim.Configurator\README.md`.

Like the `SteamShim.dll` itself, the loader is also configured via the
`SteamShim.ini` — in its own `[Loader]` section, which the DLL ignores.
File lookup (first hit wins): `--ini <path>`, `SteamShim.ini` next to the
loader, `SteamShim.ini` in the current directory, `<loadername>.ini` next to
the loader. CLI arguments take precedence over INI values.
For an **elevated** loader (administrator/UAC) the current directory is
removed from every search path (target exe, DLL, INI) and all used files must
pass the trust policy described under [Elevated runs](#elevated-runs-administrator-trust-policy).
Launcher-managed starts use `--ini-map <name>` instead: the complete runtime
INI travels in a named memory mapping and no INI file is written.
Normally that mapping is a named section visible in the session's
`BaseNamedObjects`, and its name is passed to the game as `STEAMSHIM_INI_MAP`;
it is therefore detectable by the game and by anti-cheat software. With the
opt-in `[Misc] HideModule=true` (off by default), the loader removes `STEAMSHIM_INI_MAP` from the game
environment and switches to an opaque per-process mapping derived from the
target PID. The shim opens that mapping under its own PID, and the loader
releases it only after the shim has confirmed reading it ( the x64
module-initializer fallback may take up to the 2 s grace period; if no
consumption can be confirmed the mapping is kept until loader exit rather than
pulled away prematurely ). For a normal non-watch direct launch the
loader (or its bitness-delegated sibling) releases the launcher handoff
mapping once the text has been read; watch/debug modes retain it for later
cross-architecture child injection. In `--debug` mode every target that is
injected directly — root and children — gets its own per-PID mapping before
the shim's module initializer runs; cross-bitness children are served by the
sibling loader, which creates its mapping in its own process. A mapping is
released when its process exits (or at the latest when the loader exits). The
Demo shim test audits
this transport with `detection.ini-map` (exposure while hidden is off, absence
of the environment entry, product-named sections and the PID-derived
mapping while it is on).
Standalone launches keep using the file and do not create a mapping.

An explicit `--ini-map` is authoritative for the loader's decisions: its
`[Misc] HideModule` decides the hidden-map transport, the early-cloak handshake
and the `--verify` exception, and it wins over a contradictory sidecar next to
the shim DLL (`HideModule=true` there while the map says `HideModule=false` never
enables cloaking or the hidden-module verification exception). For a game the
loader starts, the map reaches the shim (through the target's environment, or
the opaque per-PID map when `HideModule` is on), so the shim reads it instead
of the sidecar. An already-running `--attach` target (or a
watched process the loader did not start itself) can only be reached through
its existing environment: with `HideModule=true` the loader creates the opaque
per-process map the shim opens by PID, while a non-hidden map can still leave
the target's shim reading its sidecar — an elevated loader therefore validates
that sidecar as described under
[Elevated runs](#elevated-runs-administrator-trust-policy).

The `[Misc] HideModule` decision that drives the early-cloak handshake and the
automatic direct-launch detach always comes from that same effective
configuration: with `--ini-map` the map is authoritative, without a map the
shim's own `SteamShim.ini` next to `SteamShim.dll` decides. A `[Misc]
HideModule=true` in the loader's own configuration (`SteamShim.Loader.ini` or
a `SteamShim.ini` in the loader directory that is a different file from the
shim sidecar) therefore neither enables the early cloak nor detaches the
loader, and a sidecar-only `HideModule=true` detaches the loader even when the
loader configuration says `false`. The loader logs when it ignores a
loader-only `HideModule=true`.

The readiness handshake is cleaned up as well: the loader closes its ready-event handle
before resuming a direct self-bootstrap launch once the shim has signaled; deferred
APC/hijack launches close it as soon as the deferred bootstrap completes. The shim captures
the handshake names in its module initializer, removes
`STEAMSHIM_READY_EVENT`/`STEAMSHIM_EARLY_CLOAK` from its own process and closes its event
handle after signaling. In the standard x64 direct path this happens while the process is
still suspended.

```ini
[Main]
RealAppId=5472080
...

[Loader]
; What gets launched. Without 'Inject', EXACTLY THIS exe receives the DLL
; (before its first instruction, without tracking other processes).
Exe=MyGame.exe

; Launcher case: the DLL is injected into every NEW process with a matching
; name ('*' and '?' allowed, multiple entries separated by ';'). If a pattern
; ALSO matches the started exe ( name or path pattern such as
; Binaries\Win64\Game.exe ), the started exe is injected directly before its
; first instruction AND the watcher keeps running for child processes.
;Inject=MyGame.exe

Dll=SteamShim.dll
Method=auto            ; auto | loadlib | nt | apc | hijack
Bootstrap=SteamShim_Attach    ; export called in the target after loading
;SpoofParent=explorer.exe ; disguise the parent process (GUI targets only, 'off' disables)
;Verify=true           ; after injection, check that the DLL is really loaded
;Debug=false           ; intercept child processes before their first instruction
;Args=-novid
;Skip=crashpad*.exe
;Linger=5              ; seconds of follow-up after process exit
;NoWait=true           ; exit right after the start - rejected when nothing
                       ; would be injected (--debug, or an Inject pattern that
                       ; does not match the started exe)
;Log=loader.log
```

**Important for SteamShim.dll itself:** bootstrap is now built into the DLL
and is THE STANDARD. A module initializer (the managed equivalent of
`DllMain`) runs on the loading thread — under the loader lock it must never
block, so it only spawns a bootstrap worker thread and returns immediately.
The worker is a **deferred fallback**: after a 2 s grace period it performs
the full attach itself (configuration, hooks, overlay) — but whoever
initializes first wins. For an x64 direct launch the loader creates a
readiness event before `CreateProcess` ( passed as `STEAMSHIM_READY_EVENT` ),
lets the module initializer bootstrap immediately and waits for the event
before it resumes the game. That is what makes the module invisible to a
game that scans its loader lists before it initializes Steam. The loader's
explicit `SteamShim_Attach` call (`--bootstrap SteamShim_Attach` is the
default; `--bootstrap off` disables it) remains the path for x86 targets,
`--attach`, `--debug`, watch mode and custom bootstrap exports, and is an
idempotent synchronization barrier for any host that drives
`SteamShim_Initialize` with its own paths ( e.g. the test suite ). Any
injector that simply `LoadLibrary`s the DLL still gets a fully initialized
shim — just two seconds later, well before a game reaches its Steam init.
**The finalized x64 `SteamShim.dll` hides its control-export names.** The
contract names (`SteamShim`, `SteamShim_Attach`, `SteamShim_BootstrapWorker`,
`SteamShim_Initialize`, `SteamShim_LastError`, `SteamShim_ResolveExport`,
`SteamShim_WrapInterface`) are product markers, so `tools/internal/finalize_pe.py`
removes them from the export name table and keeps the functions reachable by
pinned ordinals instead ( 8 for the historical `SteamShim` factory, 50–55 for
Attach, BootstrapWorker, Initialize, LastError, ResolveExport and
WrapInterface; `tests/SteamShim.Native.Tests/verify_pe.py` enforces them ).
For a final x64 `SteamShim.dll` the loader therefore resolves the default
`SteamShim_Attach` bootstrap by ordinal 50 when the name lookup fails; the
logical default name, the CLI/INI `Bootstrap=SteamShim_Attach` value and all
log output stay unchanged. **Custom bootstrap exports** (`--bootstrap NAME`,
anything other than the default) are still resolved strictly by name, and
the x86 image keeps its export names ( no name pinning and unaffected lookup
). The NativeAOT debugger contract export (`DotNetRuntimeContractDescriptor`)
is no longer emitted in Release (`DebuggerSupport=false` in the Native and
Overlay projects). The overlay's `OverlayRuntime_*` exports are the public
host-driven C ABI; release images hide their names from the export name table
and keep pinned ordinals 1–7 (`tools/internal/finalize_overlay.py`). The C
header documents the ordinal constants and the matching function-pointer
types, and Native resolves the host calls by ordinal.
**Custom bootstrap exports** are called by the loader on a Windows thread
after the module is loaded, with the module base as their only argument.
They must use the C calling convention (`__cdecl`) on **both** architectures:
on x86 a `__stdcall` export would pop the wrong number of stack arguments and
corrupt the loader's call frame ( the loader always invokes the export through
a cdecl thunk ). `LoaderTestDll`'s `LoaderTestBootstrap` is explicitly
`__cdecl` and is exercised on x86 by the loader end-to-end matrix.
Setting `STEAMSHIM_DISABLE_SELF_BOOTSTRAP=1` turns the self-bootstrap off
for diagnostics. The explicit call remains as an idempotent synchronization
barrier: it waits until the attach has completed and is a no-op returning
success afterwards. To trace the emulation inside the game process:
set `SHIM_DEBUG_LOG=<file>` as an environment variable - the DLL writes its
bootstrap/registry/CreateInterface trace into it (the loader passes the
variable on to the game). To write a machine-readable compatibility report,
set `SHIM_COMPAT_REPORT_DIR=<directory>`; each game process writes
`steamshim-compat-<pid>.json` with the live-registry state and, for every
dynamically resolved interface version, which adapters were mounted and why
others were skipped. Without the variable no report is written. Multiple DLLs
are allowed: `--dll "a.dll;b.dll"`
or INI `Dll=` with semicolons.

**Steam overlay ([Misc] Overlay=true, enabled in the shipped SteamShim.ini):**
after the hooks are installed the emulation loads
`SteamShim.Overlay.dll` from its own directory and starts the overlay session as
soon as the game's steam_api is ready - the same effect the winmm proxy used
to provide, but without any files in the game folder.
With `HideModule=true` (off by default) the overlay library is also removed from the loader
lists ( its PE headers are kept because its NativeAOT runtime still uses
them ). The host probes the game's Steam pipe first and only calls the
Initialize export (ordinal 3) once the game owns a session, so the overlay
never opens a competing session during startup.

**Additional emulation robustness (SteamShim.Native):**
- `RegQueryValueExW/A` **and** `RegGetValueW/A` are redirected (newer SDKs)
- `LoadLibraryW/A/ExW/ExA`: games that load `steamclient.dll`/
  `steamclient64.dll` by bare name get the emulation module
- **Additive slot fallback**: if a game requests an interface version for
  which no dedicated table exists, the next HIGHER implemented version of
  the same family is served (the Steam ABI is append-only); the served
  table is logged, so an exotic version misbehaving under this fallback is
  attributable directly from the debug log
- **Legacy vtables fail-safe**: an incomplete RVA map never yields a null
  slot; the version is passed through and logged instead
- The Steam installation is found more broadly: HKCU/HKLM in both registry
  views, `SteamClientDll64`/`SteamPath`/`InstallPath`, plus standard paths
- **x86/WOW64 complete**: SteamShim.dll and SteamShim.Overlay.dll live in
  `artifacts\steamshim-dist\x86\`; the loader injects 32-bit targets
  automatically via the x86 sibling
- **Dynamic interface wrapping is the STANDARD ("thin filter")**: for every
  interface version without a static catalog table,
  `Bootstrap/DynamicTables.cs` builds the vtable slot by slot from the REAL
  vtable of the original client ( pass-through thunks in x64 AND x86 -
  thiscall with the original this in ECX ) and lays the verified intercept
  overlay on top. NO more per-version maintenance: new Steam versions work
  from day one ( the live slot registry reads the ABI from the GAME's
  steam_api ). Three verification sources, strongest available wins:
  (1) slot registry ( live, else checked-in ) - name-level truth for
  flat-exposed methods; (2) REMOUNT for layout-divergent versions -
  position-independent emulations ( constants and locals never call the
  original ) mount at the registry-verified slot of the REQUESTED version,
  which is what the legacy RVA tables used to provide
  ( SteamUtils010 GetAppID vs catalog 011 position ); (3) POINTER ANCHORING
  for registry gaps - auth/session methods the flat API never exports
  ( GetSteamID, GetAuthSessionTicket ) mount when the requested version's
  slot points to the exact same function as the real catalog version's slot
  ( anchor instance obtained live from the original client ). Measured on
  Half-Life/SteamUser021: six verified intercepts, four pointer-anchored -
  zero legacy tables in active duty
- **Flat slot registry ( automatic )**: `tools/internal/generate_flat_registry.py`
  extracts (interface, method) -> vtable slot fully automatically from the
  flat export thunks of real steam_api64.dll versions ( disp8/disp32 JMP
  patterns ). The overlay takes over an emulated slot N only when the
  registry confirms against the family pin that N means the same method
  there - layout shifts between versions can therefore no longer produce
  mis-wiring. The checked-in slot evidence lives in
  `build/metadata/flat-registry-pyramids.json`
- **Live slot registry ( `Bootstrap/RuntimeSlotRegistry.cs` )**: the same
  thunk analysis runs AT RUNTIME in the game process against the GAME's
  loaded steam_api64.dll ( export table + byte-pattern scan + family pins
  including client string scan ). BRAND-NEW interface versions are
  therefore served correctly at once - the authoritative source of the ABI
  ships along inside the game process. The checked-in registry remains
  only as a fallback ( e.g. 32-bit targets where the x64 patterns do not
  apply )
- **Newer-version ABI tolerance**: on x64, adapted forwarders use generated
  over-arity stubs and recovered locals without float arguments mount without
  an anchor proof, including pointer arguments. On x86 the live registry also
  reads the flat thunk's stack-argument word count and selects generated
  variants with up to eight extra raw words; float/double signatures,
  register saves after argument preparation and non-flat methods without
  readable argument evidence remain anchor-gated. The TrackAppUsageEvent
  register-save shape is decoded. A newly imported interface version has exact
  static adapters for both architectures.
  Strict mode is opt-in: `SHIM_STRICT_ABI=1` blocks adapter mounting above the
  family's generated evidence upper bound ( highest version in header/catalog
  evidence ) while still serving the pass-through table. Without it, unknown
  newer versions remain optimistically tolerant.
  Struct-layout changes are gated separately by the declaration-level
  `structLayouts` evidence in `abi-history.json` ( schema `/2` ); the
  stack-arity evidence above does not replace it.
- **New catalog methods are visible**: the compatibility report lists every
  live flat method that the catalog does not know (`unrecognizedLiveMethods`)
  and counts all live methods per family (`liveMethodCount`), including for
  unknown families. These methods stay pass-through until a curated handler
  exists; the automatic catalog import can then adopt them by exact signature.
- **`Steam_IsKnownInterface` is truthful**: for versions unknown to us, our
  flat API asks the REAL client ( its own export ), not the CreateInterface
  factory - the factory does not know sub-interfaces such as SteamInput006
- **Sub-interface factory fallback**: when the real client's factory returns
  NULL ( SteamFriends017 & co. live per pipe/user ), our CreateInterface
  resolves the request via the connected user and serves the wrapped result
- **PersonaName emulation**: the real client delivers the name only in a
  signed-in context - it is read at wrap time ( fallback: real Steam
  account name from loginusers.vdf/registry )
- **RequestAppProofOfPurchaseKey / MarkContentCorrupt are emulated**: the
  raw pass-through would have sent steam_api into endless wait loops in a
  fake session or into failed integrity checks
- **steam_appid.txt is a trap** - with a double bottom: for games not owned,
  the file triggers SteamAPI_RestartAppIfNecessary ( Steam relaunch without
  our DLL -> "Error" box ), and for OWNED games ( e.g. Half-Life ) Steam
  authentically restarts the game - the emulation is bypassed without any
  outward sign. The loader's defense:
  `[Loader] RemoveSteamAppId=true` ( `--remove-steam-appid` )
  moves an EXISTING file aside for the duration of the run and restores it
  afterwards - GoldSrc games are thereby guaranteed to start through the
  emulation. If the game creates a new file itself, that one wins. The
  deferred restore helper for `--no-wait`/`--attach` is bound to the target
  process instance ( PID + creation time ) and only accepts a fully qualified
  `steam_appid.txt` path / its `.steamshim-bak` sibling. A leftover backup from
  a crashed previous run is recovered automatically before the next launch.
- The overlay starts IMMEDIATELY after hook installation
  (GameOverlayRenderer64.dll is loaded before the game creates its
  D3D/Vulkan device - only then does the Present hook attach reliably)
- The steam_api locator also finds renamed API modules (steam_api*.dll)
- `SteamAPI_ISteamUtils_IsOverlayEnabled` etc. are served via the flat API
  export of SteamShim.dll in case the game does not load its own steam_api
- `SteamSetAppID` is applied to the environment; the legacy flat API core
  (pipe/user lifecycle, `BLoggedOn`) is emulated via the internal wrapped
  client, the rest is passed through to the original Steam client
- The INI is strict: invalid values abort with a precise error message

With an `Exe` entry, a double-click on `SteamShim.Loader.exe` in the game
folder is enough — entirely without arguments.

## Injection methods (`Method`, `--method`)

Modeled after the [GuidedHacking-Injector](https://github.com/guidedhacking/GuidedHacking-Injector),
reduced to the methods that work cleanly from an external loader without PDB
downloads and without on-disk shellcode files:

| Value     | Technique                                           | Notes |
|-----------|-----------------------------------------------------|-------|
| `auto`    | `loadlib`, on method failure `nt`, `apc` ( then `hijack` only for a suspended startup / debug-stopped thread; a running target's auto chain stops at `apc` ) | Default; a definitive `LoadLibraryW` NULL in the target ( corrupt / wrong-bitness / dependency-missing DLL ) stops the chain at once and counts as failed injection; the previous real error is kept |
| `loadlib` | `CreateRemoteThread` + `LoadLibraryW`               | The classic; returns the HMODULE |
| `nt`      | `NtCreateThreadEx` + `LoadLibraryW`                 | Also works when CreateRemoteThread is blocked |
| `apc`     | `QueueUserAPC2` (special user APC) / `QueueUserAPC` | Both the suspended startup-thread and the running-thread path queue an in-target completion stub: it calls LoadLibraryW and only then sets a completion flag. A deferred startup load is accepted only after that flag AND a NEW module instance at the EXACT injected path (a pre-existing same-named module/main EXE from another directory never counts; neither does a target self-load or a late auto-stage load that appeared before the queued APC completed), and its path block is never released before both. On a running thread success requires the completion flag AND the module listed under the EXACT injected full path (a pre-existing same-named module from another directory does not count; an already-correctly-loaded module from that path is accepted explicitly once the queued call confirmed completion); the UTF-16 path block is freed only after that completion, otherwise it is retained (the APC may still run at a later alertable wait). The target's hard-error mode stays suppressed for ALL queued APC loads of a pass: the loader waits (3 s) for every completion stub, and if any is still outstanding it keeps the suppression and relies on the shared target-side completion guard, which restores the captured mode after the LAST queued load returned. The loader keeps polling for a bounded deferred window to clean the stubs when they complete at a later alertable wait; if it exits first, the target-side guard still restores the mode and the stub pages stay mapped until the target exits - a pending or never-executing stub never lets a later load run under the restored 'Bad Image' dialog mode |
| `hijack`  | Thread-context hijack with a register-saving stub    | Only for a suspended startup thread or a stopped debug-event thread; a live running thread is refused. No new thread; the stub saves/restores GPRs, flags, XMM0-5 (x64) or XMM0-7 (x86) and the x87 control word, then jumps back. The stub sets its completion flag right after LoadLibraryW returned (before its optional startup-gate wait). A deferred startup-thread hijack load is accepted only after that completion marker AND a NEW module instance at the EXACT injected path; the path block is released by the completion cleanup once the stub ran; the stub page itself is freed only after the loader has verified the thread left it ( otherwise it is retained, never freed under a live thread ) |

Both `apc` paths refuse to queue an unverifiable APC: if the in-target
completion stub cannot be prepared, that stage fails (the `auto` chain then
tries the next method where one is available; a running target's chain ends at
`apc`). The debug loop's `apc` stage uses the same completion stub and only
accepts a new module instance after that flag was observed.

`--method` (INI `Method`) is honored by the `--debug` loop as well: `loadlib`
and `nt` run as a pending remote thread, `apc` and `hijack` use the stopped
debug-event thread; `auto` walks the same fallback chain ( a definitive
`LoadLibraryW` NULL also stops that chain immediately ). Before the first
injection attempt the target's `SetErrorMode` is set to
`SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX` so a modal "Bad Image"
system dialog cannot block the remote `LoadLibraryW` thread. For running-thread
APC loads the suppression is never lifted while a completion stub is
outstanding: after the 3 s completion wait the loader keeps the quiet mode, a
shared target-side guard restores the captured mode only after the last queued
`LoadLibraryW` returned (even if the loader already exited), and the loader
continues to poll for a bounded 20 s window to clean the stubs when they
complete at a later alertable wait. A stub that never executes keeps the
suppression active; it can therefore never cause a later load to run under the
restored dialog mode.

For `apc` and `hijack` on a suspended startup thread the loader inserts a
per-DLL startup gate: the APC path queues a small wait stub after the `LoadLibraryW`
APC, and the hijack stub waits after its `LoadLibraryW` call. Each DLL owns its
own gate event; the loader releases and closes that gate immediately after the
DLL's module has loaded and its deferred bootstrap (for SteamShim also the
readiness event / explicit `SteamShim_Attach`) has completed, so the target
thread continues directly to the next APC or the next ( LIFO-nested ) hijack
stub. Without this gate real games can reach Steam initialization before
the shim has installed its hooks and then give up permanently; the demo's
start delay in the live checks only masked that race. The wait is bounded
(20 s) so a vanished loader cannot keep the game suspended forever.
The loader-side deferred wait uses the same 20 s limit as an **idle** timeout
that restarts after every completed entry; several deferred DLLs therefore do
not share one global timer, and each entry can use its full gate budget.

The `--debug` loop uses `DEBUG_PROCESS` for the whole process tree, so it
remains attached to every descendant - including helper processes it does not
inject - and waits for all of them to exit before the loader returns. A
long-lived helper therefore keeps the loader alive. This is intentional for
catching late child injections; use the normal watch mode (without `--debug`)
when helpers should outlive the game or must not be debugged.

Not ported (deliberately): manual mapping, LdrLoadDll/LdrpLoadDll shellcode,
SetWindowsHookEx, KernelCallback, FakeVEH — those require PDB symbol
downloads or a larger shellcode infrastructure; for the SteamShim use case,
LoadLibrary-based injection is the right order of magnitude.

## Building

```powershell
# from the repo root (global.json pins the local .NET 11 SDK)
dotnet publish src\SteamShim.Loader -c Release -r win-x64
dotnet publish src\SteamShim.Loader -c Release -r win-x86
```

Output: `artifacts\managed\bin\SteamShim.Loader\Release\net11.0\win-<rid>\publish\SteamShim.Loader.exe`.
Place the x86 variant next to it as `SteamShim.Loader.x86.exe`
(`tests\SteamShim.Loader.Tests\run-loader-checks.ps1` does that automatically into
`artifacts\loader-dist`). Both are needed together: the x64 loader
automatically delegates x86 targets to the x86 loader.

Prerequisite: Visual Studio with the "Desktop development with C++" workload
(NativeAOT linker). If the classic `VC.Tools.x86.x64` component is not
registered via vswhere (e.g. MSVC from a VS Insiders instance), the checks
script assembles the link environment manually (PATH/LIB/INCLUDE from the
found MSVC instance + Windows SDK and
`-p:IlcUseEnvironmentalTools=true`).

## Command line (selection)

```
SteamShim.Loader.exe <game.exe> [--inject <pattern>] [options]

--exe <path>        Executable to launch (INI: Exe)
--dll <path(s)>     DLL(s) to inject: can be given multiple times and/or
                    separated by ';' (INI: Dll; default: SteamShim.dll in
                    the game folder)
--inject <pattern>  Target exe(s) for the launcher case (INI: Inject)
--method <name>     auto = loadlib, on failure nt, apc (hijack only for a
                    suspended startup / debug-stopped thread; running targets
                    stop at apc) - or a fixed loadlib|nt|apc|hijack (INI: Method)
--bootstrap <name>  Export called in the target after the DLL is loaded
                    Defaults to SteamShim_Attach. Use 'off' to skip the call.
--args <text>       Rest of the line goes 1:1 to the game (INI: Args)
--debug             Intercept child processes before their first
                    instruction (INI: Debug)
--verify            Verify the DLL load after injection (INI: Verify)
--skip <pattern>    Never inject (INI: Skip; default: UnityCrashHandler*, crashpad*, ...);
                    a pattern matching the STARTED exe keeps IT un-injected too
--attach <pid>      Inject into an ALREADY RUNNING process (needs --dll;
                    honors --verify and --remove-steam-appid)
--expect-creation <FILETIME>
                    Advanced/helper: bind --attach to one exact process instance
                    (set automatically by sibling delegation; mismatch = exit 4)
--workdir <dir>     Working directory for the game process (INI: WorkDir;
                    elevated: must pass the trust policy)
--pollms <ms>       Watch poll interval, 10..5000 (INI: PollMs)
--linger <sec>      Follow-up after process exit (INI: Linger; default 5)
--no-wait           Exit immediately after launch + injection (INI: NoWait).
                    A direct launch whose effective shim configuration enables
                    [Misc] HideModule=true (authoritative --ini-map, or the
                    sidecar SteamShim.ini next to SteamShim.dll without a map)
                    detaches at the same point unless watch/--inject, --debug
                    or --remove-steam-appid is active.
--show-console      Keep the loader console window visible (INI: ShowConsole;
                    default off: the console is hidden after the start)
--ini-map <name>    Read the configuration from a named in-memory mapping
                    (launcher-managed starts; no INI file is written)
--minimize          Start the game minimized without focus change (INI:
                    Minimize)
--log <file>        Additional logging (INI: Log)
--verbose/--quiet   Detailed output / errors only
```

Without `--inject` the started exe itself receives the DLL before its first
instruction. With `--inject` every new process matching the pattern receives
it; if the pattern also matches the started exe (path patterns included), the
root is injected directly and the watcher stays active for children - only
otherwise is the started exe a pure launcher.

After the start the loader brings the target's visible window to the foreground
(also when it runs directly from a game folder). `--minimize` and `--no-wait`
skip this.

Exit codes: 0 OK (or the exit code of the launched process; `--no-wait` and
the automatic HideModule direct-launch detach return 0 after injection) · 2
usage (also for invalid combinations such as `--no-wait` + `--debug`) · 3 launch failed ·
4 injection failed (or a failed `--verify`; in watch/debug mode also when
injection attempts happened and ALL of them failed) · 99 unexpected error.

`--expect-creation <FILETIME>` is an advanced helper option that binds
`--attach` to one exact process instance. Sibling delegation sets it
automatically; a creation-time mismatch refuses the injection (exit 4).
Watch, debug and sibling code capture the creation time from the process
handle at detection and verify it before every later PID-based reopen; image
path and architecture are read from the open handle ( `QueryFullProcessImageNameW`
), never from a fresh PID lookup. A reused PID therefore cannot redirect a
deferred injection or a cross-bitness sibling attach to another process.

`--verify` also works for cross-bitness sibling injections. The sibling
verifies the load while the module is still visible; when
`[Misc] HideModule=true` makes the shim cloak `SteamShim.dll` afterwards, the
parent treats the successful, creation-time-bound sibling result as
authoritative instead of re-enumerating the now hidden module. Non-hidden
modules are still verified by the exact injected path, and a sibling failure
or a missing module still reports exit code 4. The exception is derived only
from the effective configuration: the hidden configuration map, or a
`SteamShim.ini` next to the DLL that an elevated loader has validated and
locked. A sidecar that is not trusted (for example a user-writable file in an
administrator-owned directory) never enables the exception; an elevated loader
refuses it before injecting, and a map without `HideModule` always wins over the
sidecar.

## Elevated runs (administrator): trust policy

An elevated loader is a privilege boundary: code or configuration taken from a
location an unprivileged user can modify would execute with administrator
rights. The loader therefore applies a fail-closed trust policy whenever its
token is elevated (UAC):

- **No current-directory search.** The current directory is removed from the
  target-exe, DLL, INI and `--attach` search paths; elevated runs resolve
  relative names only from the remaining documented directories. Explicit
  paths (absolute, or `--ini` / `--dll`) are still checked below.
- **Trusted files and directories.** The target exe, every injected DLL, the
  sibling loader and an explicit/auto-discovered INI file must pass a
  per-component check: every component of the path (file, immediate parent and
  all ancestors) must be owned by `SYSTEM`, `Administrators`,
  `TrustedInstaller` (or a service SID) and its DACL must not grant write-like
  access (write, append/create, delete, delete-child, write-DAC, write-owner,
  generic write/all) to any untrusted principal. Reparse points
  (junctions/symlinks) are rejected, as are network paths and paths whose
  security descriptor cannot be read. A NULL DACL is rejected.
- **Shim sidecar configuration.** `SteamShim.dll` reads its own
  `SteamShim.ini` next to the DLL. In an elevated run that sidecar is validated
  with the same trust check and locked with a read handle before the loader
  derives `HideModule` from it for the early-cloak handshake or the
  cross-bitness `--verify` exception. An existing untrusted (for example
  user-writable) or unlockable sidecar is refused with exit code 2 before
  anything starts. With `--ini-map` the mapping is authoritative for the
  loader's decisions and wins over the sidecar; a game the loader starts
  receives the map. An elevated `--attach` target or watched process with a
  non-hidden map can still fall back to its sidecar, so the loader validates
  that file as well.
- **Working directory.** The started game inherits the elevated token and the
  working directory as its CWD, so `--workdir` / INI `WorkDir` is validated
  with the same directory trust check. The default (the target exe's
  directory) is already covered by the target-exe check; an explicit
  user-writable directory is refused with exit code 2 before anything is
  launched.
- **Child images in `--debug` / `--watch`.** Every child that would be
  injected is validated too. In elevated `--debug` mode an untrusted child
  image is terminated before its first instruction instead of being allowed
  to run with the inherited elevated token; the trust decision is made before
  the creation-time lookup and the DLL bitness filter, so it applies even when
  no configured DLL is bitness-compatible with the child. In elevated
  `--watch` mode the loader polls after creation and therefore refuses the
  injection into an untrusted child image (the child was already started by
  the target itself and polling cannot stop it before execution). The rejected
  injection is logged and counted as failed.
- **TOCTOU hardening.** After validation the loader opens each validated file
  with read access and `FileShare.Read` — **no write or delete sharing** — and
  keeps that handle for the whole loader lifetime, i.e. across
  `LoadLibraryW`/injection, `CreateProcessW`, the sibling launch and all
  watched/debugged child injections. The bytes cannot be replaced between
  verification and load. The sibling loader repeats the same preflight in its
  own process.
- **Clear refusal.** Untrusted inputs are refused with the path and the exact
  reason (owner, ACE principal, reparse point, ...) plus the remediation
  guidance; the loader exits with usage code 2 (exit 4 when a later
  sibling-DLL injection step is refused).

The policy preserves the normal, non-elevated search order and behavior.
Administrators should install games, the loader and configuration in
administrator-owned directories (for example `Program Files`) if the loader
must be elevated. For games or files in a user-writable folder (Steam library
in the user profile, a Downloads folder, a developer checkout) **run the
loader without administrator rights**; only use elevation for the protected
anti-cheat corner case where the OpenProcess rights are genuinely required.
`--dll` and `--ini` still have to satisfy the policy when elevated — an
explicit path is not an override.

## Tests

```powershell
pwsh -File tests\SteamShim.Loader.Tests\run-loader-checks.ps1
```

The loader suite is separate from the desktop and offline checks.
It does not verify the full lifecycle of `steam_appid.txt`.
A successful offline run provides no evidence of x86 runtime compatibility.
The suite covers, among others, these loader regressions: debug-APC/hijack
decoy rejection, debug children with their own per-PID `HideModule` mapping,
the handled hidden-map creation failure in the debug root, multiple deferred
DLLs whose cumulative/bootstrap time exceeds the old global 15 s budget, the
running-thread APC path-block cleanup (and retention on failure), a
creation-time mismatch test plus the cross-bitness sibling flow with
`--expect-creation`, and elevated-policy preflight negatives (untrusted DLL,
INI, CWD and sibling) using the test-only `STEAMSHIM_LOADER_TEST_ELEVATED=1`
simulation — no administrator account is required for these tests.
It also covers these loader regressions: a running-thread APC against a
pre-existing same-named decoy (rejected by full-path module identity, exit 4,
no `Injected:` and no bootstrap call) and the already-correctly-loaded
correct-path case (accepted), plus the elevated working-directory refusal,
the elevated positive launch with trusted system exe/DLL/config file/directory,
and the elevated `--debug` child-image refusal with termination before the
first instruction.
The suite also adds an elevated `--debug` run with a bitness-mismatched
untrusted child (x86 child, only an x64 DLL in the list) that must still be
terminated before its first instruction, the positive elevated trusted-child
injection, and the cross-bitness sibling + `HideModule` + `--verify` cases for
`--attach`, `--debug` and watch. The fixture's `LoaderTestHideModule`
bootstrap removes the injected module from the PEB loader lists (the same
effect as the shim's cloak); a non-hidden control must still fail the exact
path verification, and a sibling whose bootstrap fails must still report
exit code 4.
Newer regression scenarios cover a direct deferred `--method=apc`/`hijack`
launch whose DLL base name already exists as the target's main EXE (rejected
by the exact-path new-instance proof, exit 4, no `Injected:` and no bootstrap
call), the effective `HideModule` source for the automatic direct-launch
detach (sidecar-only detaches, loader-INI-only with a non-hiding sidecar does
not), and the multi-DLL running-thread APC error-mode lifecycle: the target
stays suppressed while the second (broken) DLL is still being loaded, the
loader restores the captured mode after every completion stub reported. A
classic `QueueUserAPC` that is still parked on a non-alertable thread when the
3 s completion wait expires keeps the target suppressed; the target's later
alertable wait runs the queued APC, the target-side completion guard restores
the previous mode, and the loader cleans the completion stub up.
Two further scenarios prove the queued-call completion rule: the target loads
the DLL at the exact injected path itself while the queued classic APC is still
parked, and an earlier `auto` loadlib/nt stage (held up by the target's loader
lock) completes late after the loader already fell back to the running-thread
APC. In both cases the new module instance must not be accepted and the path
block must not be released before the queued completion flag; once the target
becomes alertable the APC completes and the loader cleans up. Negative APC hook
scenarios cover a forced thread ID from another process (rejected by a Toolhelp
owner check; the foreign target stays alive) and the same hooks without the
explicit test mode (ignored; the special user APC is used).
The suite must be run **non-elevated**: with a real elevated token the trust
policy correctly refuses the user-writable `artifacts\loader-dist` fixtures.
Test-only hooks are **inert by default** in every build: a hook is honored only
while the loader inherits `STEAMSHIM_LOADER_TEST_MODE=1` and does not run with a
real elevated token. The E2E suite sets this mode for its loader processes;
production runs leave it unset. `STEAMSHIM_LOADER_TEST_ELEVATED=1` forces the
elevated policy on (never off), and `STEAMSHIM_LOADER_TEST_HIDDEN_MAP_NAME=<name>`
redirects the per-process mapping name so the E2E suite can deterministically
collide it with a pre-created mapping. `STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC=1`
makes the running-thread APC path use classic `QueueUserAPC` instead of
`QueueUserAPC2`, so the suite can exercise an APC that is never delivered to a
thread without alertable waits; `STEAMSHIM_LOADER_TEST_APC_THREAD_ID=<tid>`
pins that APC to one exact target thread (used together with the test target's
`-spinms` non-alertable CPU loop). The forced thread ID must be proven by a
Toolhelp thread snapshot to belong to the target PID; a foreign or unknown
thread ID is refused before `OpenThread`/`QueueUserAPC`.
`STEAMSHIM_LOADER_TEST_LOADLIB_TIMEOUT_MS=<ms>` lowers the loadlib/nt
remote-thread wait (100..20000 ms, default 20000) so the suite can make an
earlier auto stage time out and still load late after the loader switched to
the APC.
`STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES=<stages>` forces selected debug-loop
stages to fail before they are attempted; `<stages>` is a comma-separated list
of `loadlib`, `nt`, `apc-stub` (the completion stub cannot be prepared) and
`apc-queue` (queueing the APC fails). This lets the suite reach the APC stage in
the auto chain and exercise the fallback to hijack as well as the fixed
`--method=apc` failure path. The shared DLL path block is not affected by the
forced stage failure: it stays intact for the next stage and is released
exactly once by the stage that starts or at the chain end.
`STEAMSHIM_LOADER_TEST_TRUSTED_USER=1` is the companion for elevated fixture
tests: **only** while elevation is simulated on a token that is not actually
elevated, it accepts the invoking user's SID as a trusted owner and ACE
principal, so a private user-owned fixture directory can stand in for an
administrator-owned install location. A real elevated token (or an unknown
token state) never honors it. The suite uses this to run a trusted
`SteamShim.dll` with an actually user-writable `SteamShim.ini` (explicit write
ACE for `BUILTIN\Users`) under simulated elevation: the untrusted sidecar must
be refused; a trusted sidecar must keep the hidden-module sibling
verification working; and a contradictory `--ini-map` (`HideModule=false`)
against an untrusted sidecar (`HideModule=true`) must not enable the
hidden-module verification exception. A non-elevated `--ini-map` variant
verifies that an explicit map overrides a `HideModule=true` sidecar.

For a live integration run against the signed Solar Run demo, use
`tests\Check-Shim.ps1`. It starts the x64/x86 demo through this loader and covers the four
x64 methods, x64-to-x86 delegation, direct x86 loadlib and hijack runs, `--verify`,
`--no-wait`, `--attach`, `--bootstrap off`, managed-launch map runs for x64 and x86, plus a
hidden-map variants of those runs, plus a normal `--probe` run without `--shim-test` that must
still reject the injected DLL as DLL
injection. The script needs the `Build` and `Demo` artifacts and a running,
signed-in Steam client; the deferred apc/hijack scenarios additionally use a start delay
(the loader's startup gate already holds the startup thread until the bootstrap completes). See the
[demo README](../SteamShim.Demo/README.md) for the full description.

For the detection-side matrix use `tests\Check-Stealth.ps1`. It runs the demo in normal
`--probe` mode ( no `--shim-test`, so the demo's module audit is active ) through the loader
for every injection method on x64 and x86, with `HideModule` on and off ( negative control ),
overlay, bootstrap, verify, no-wait and parent-spoof variants, plus an INI-only zero-argument
start and the functional `--shim-test`, `--attach` and watch paths. Every stealth scenario
must report `status=ready`, `integrity.passed=true` and `dllInjection=clear`.

## Stealth / robustness

- **Parent spoofing** (`--spoof-parent <name|pid|off>`, default
  `explorer.exe`): the game sees `explorer.exe` as its parent process instead
  of the loader (PROC_THREAD_ATTRIBUTE_PARENT_PROCESS). GUI targets only;
  console targets start normally, and any disturbance in this chain
  automatically falls back to a normal launch - never to an error.
- **Module cloaking of SteamShim.dll** ([Misc] `HideModule=true`, off by
  default; set it in `artifacts\steamshim-dist\SteamShim.ini` to opt in): PEB unlink from all three loader
  lists and wiping of the name/path buffers -
  GetModuleHandle, EnumProcessModules and module scans no longer see the
  DLL afterwards. The entry is removed at attach; for x64 direct launches the
  loader also passes `STEAMSHIM_EARLY_CLOAK`, so the module initializer hides
  it before the game's first instruction ( loadlib/nt ) or as soon as the
  APC/hijack stub has loaded it. The PE headers stay intact: the game's
  steam_api resolves `CreateInterface` from the module handle via
  `GetProcAddress` for every interface creation ( and again after a Steam
  re-initialisation ), so erasing them would break real games. Later
  `LoadLibrary` calls for the steam client - bare name or the registry
  redirect's full path - get the already loaded, pinned handle, so no second
  copy is mapped. The same x86 layout is supported. The overlay library is
  hidden as well. Failure-tolerant: if cloaking fails, the emulation simply
  continues uncloaked.
  Cross-bitness `--verify` respects this: the parent accepts the sibling's
  successful pre-cloak verification for the hidden `SteamShim.dll` instead of
  looking for it in the loader lists afterwards (see `--verify` above).
- **Configuration map cloaking** (the same opt-in [Misc] `HideModule=true`): the loader keeps
  `STEAMSHIM_INI_MAP` out of the game environment and creates an opaque
  per-process mapping derived from the target PID; the shim opens it under its
  own PID and the loader releases it only after confirmed consumption ( or
  keeps it until loader exit if consumption cannot be confirmed within the
  self-bootstrap grace budget ). For direct launches
  the loader also closes the launcher handoff mapping before the game runs
  (watch/debug modes keep it for later cross-architecture child injection).
- **Debug trace**: `SHIM_DEBUG_LOG=<file>` is passed on to the game so that
  the injected DLL writes its complete trace (bootstrap, hooks, cloaking,
  overlay) into it - without the variable the environment stays untouched.
- **Compatibility report**: set
  `SHIM_COMPAT_REPORT_DIR=<directory>` to receive one
  `steamshim-compat-<pid>.json` per game process. The report records the
  live-registry status, discovery source and pinned interface versions, plus
  every dynamically resolved interface version with its adapter decisions,
  skip reasons, the evidence upper bound (`abiEvidenceUpperBound`), and the
  live methods unknown to the catalog (`unrecognizedLiveMethods`).
- The loader does not write files into the game folder and can vanish right
  after launch + injection via `--no-wait`; a direct `[Misc] HideModule=true`
  launch does so automatically unless watch/`--inject`, `--debug` or
  `--remove-steam-appid` is active (those keep the loader for later injections
  or deferred cleanup). The injected module stays active, cloaked.

## Troubleshooting

- **LoadLibraryW returned NULL** → bitness of the DLL (x86/x64) or missing
  dependencies (VC++ runtime) of the injected DLL.
- **OpenProcess failed** → run the loader as administrator **only if** the
  target exe, DLL(s), INI and sibling loader live in administrator-owned
  directories (see [Elevated runs](#elevated-runs-administrator-trust-policy));
  an elevated loader deliberately refuses user-writable paths. On
  anticheat-protected processes the protection blocks the injection (no
  miracle cure).
- **`--debug` and anti-debug** → debug mode is the earliest injection, but
  visible to anti-debug checks (the PEB flags are hidden, though). When in
  doubt, use the default mode.
- **Steam chain** (launcher starts the game via the Steam client):
  `Inject=<game.exe>` points the loader at the name, no matter who starts
  the game.
- **MinHook**: the loader does not need it — MinHook hooks APIs *inside*
  the target process and is loaded by the `SteamShim.dll` itself; the
  loader injects from outside (CreateRemoteThread/Toolhelp/DEBUG_PROCESS).
