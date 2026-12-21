# SteamShim.Native

`SteamShim.Native` builds `SteamShim.dll`, the native Windows shim for x64 and x86
(C# NativeAOT). It sits between a game's real `steam_api` and Valve's `steamclient`:
it redirects the client hand-off, returns wrapped interfaces, and adds selected
emulated slots on top of slot-for-slot pass-through tables.
[SteamShim.Core](../SteamShim.Core/README.md) owns configuration, catalog models,
storage and emulation state; this project owns the ABI, bootstrap, hooks, visibility
and native exports.

## Role

- Exports the client-side entry points expected by the game: `CreateInterface`,
  legacy `Steam_*` flat exports and callback helpers. It is not a drop-in replacement
  for `steam_api64.dll`.
- Loads the real Steam client, wraps returned interfaces, and forwards every slot it
  has not verified as an emulation target.
- Applies runtime configuration, installs registry and `LoadLibrary` redirects,
  provides `HideModule`, and starts the optional overlay host.
- Is injected by [SteamShim.Loader](../SteamShim.Loader/README.md) or another injector.
  Finalized x64 images can attach automatically through their load-time workers; the raw
  x86 NativeAOT image has no automatic bootstrap and needs an explicit attach or
  initialization call. The Loader does not reference Native's emulation code.
  [SteamShim.Overlay](../SteamShim.Overlay/README.md) is loaded by this project, not by
  the Loader.

## Architecture

### Startup and synchronization

On DLL load, unless `STEAMSHIM_DISABLE_SELF_BOOTSTRAP=1` or `true`, a
`[ModuleInitializer]` acts as the managed `DllMain` equivalent. It captures the
loader handshake variables (`STEAMSHIM_READY_EVENT`,
`STEAMSHIM_EARLY_CLOAK`) and removes them from the environment, performs an early
cloak when requested, schedules one bootstrap worker, and returns without blocking the
loading thread. Without a loader readiness event the worker waits a two-second grace
period first; an explicit `SteamShim_Attach` or host `SteamShim_Initialize` may
complete the attach sooner. The scheduled worker becomes a no-op after a successful
attach.

The finalized x64 image adds a second load-time path. `finalize_pe.py` wraps the PE
entry point so `DLL_PROCESS_ATTACH` starts the exported `SteamShim_BootstrapWorker` on
its own thread. That stdcall worker enters the same attach gate and does not wait for
the managed worker's grace period. Both workers and an explicit `SteamShim_Attach` are
idempotent. The first completed initialization publishes `Runtime`; a completed attach
also signals readiness, while `SteamShim_Initialize` does not. A raw x64 publish has
only the managed initializer; x86 NativeAOT does not run that initializer and its image
stays raw, so it needs an explicit `SteamShim_Attach` or `SteamShim_Initialize`.
`STEAMSHIM_DISABLE_SELF_BOOTSTRAP` suppresses only the managed initializer.

`SteamShim_Attach` resolves the module, serializes through the attach gate, reads
`SteamShim.ini` next to the DLL through Core (a loader-provided INI map is also
accepted), initializes `FixRuntime` with the resolved data directory, pins the module,
installs hooks and starts the overlay worker. Fallible work and loader-lock calls run
outside `SynchronizationRoot`. A failure records `SteamShim_LastError`; initialization
publishes `Runtime` only after its own fallible work succeeds, and an explicit attach
returns 1 only for a completed attach.

The public surface never hands out an interface while attach or initialization is
pending. Callers without the Windows loader lock wait for publication; a loader-lock
caller cannot wait and, while publication is pending, receives `0` rather than the raw
object the game could cache unwrapped. Wrapper allocations are process-lifetime.
`Steam_Shutdown` retains them, resets the flat session and closes storage streams; later
wrapping can register new wrappers, while post-shutdown flat calls fail cleanly.

### Interface wrapping

`CreateInterface` asks the original `steamclient` for the instance, then passes it to
the wrapper registry. A wrapper is a replacement vtable, the original instance, a
context handle and an optional slot map. The game
calls the replacement table; generated or hand-written adapters perform emulated work
and call the original instance through a pass-through thunk when needed. `[Interfaces]`
can disable a family, in which case the original instance is returned untouched.

For an enabled catalog version, the generated static table is tried first. Otherwise
`Bootstrap/DynamicTables.cs` builds a dynamic table from the real vtable: every slot
starts as a forwarding thunk at the same position, and only verified catalog slots
replace that thunk. Unknown families get the same dynamic wrapping when the original
instance is available. The hand-reconstructed legacy RVA tables and the append-only
"next higher version" fallback are last resorts; if no table can be built, the
original object is passed through.

Families without a local category, including matchmaking, parties and networking,
are never emulated: their dynamic wrapper forwards every original slot. Offline x64
and x86 regressions pin that behavior and verify that co-op-critical direct-forward
methods of `ISteamFriends` and `ISteamUser` do not acquire a local handler.

Dynamic mounting requires evidence that a slot has the same meaning in the requested
version:

- The live or checked-in flat slot registry supplies family/method-to-slot mappings.
  The live registry is read from the game's own `steam_api` and takes precedence;
  `Generated/FlatSlotRegistry.g.cs` is the fallback, generated from the
  hash-pinned partner SDK x64 `steam_api64.dll` releases; the x86 partner
  `steam_api.dll` releases are cross-checked against it.
- For methods the flat API does not export, pointer anchoring compares the requested
  slot with the real catalog version's slot. Only an exact function match is accepted.
- When a verified slot differs from the catalog position, position-independent
  interceptors and newer-version adapted forwarders can be remounted at the live slot,
  with a slot map used for original-method lookup. Other layouts remain pass-through.

`Bootstrap/RuntimeSlotRegistry.cs` parses the game's `steam_api` export table and flat
thunks at runtime. It discovers the standard or renamed module, records pins and
method slots, and on x86 decodes the number of 4-byte stack argument words each thunk
pushes. Thunk scans are bounded by both the containing section and the next export RVA,
so an unrecognized wrapper cannot consume a neighbour's code. Dynamic-table decisions are cached by version, vtable, client, pipe, user,
live-registry epoch and strict-ABI setting, so a later scan or new session invalidates
them.

By default, adapters are only mounted within the family's generated ABI evidence upper
bound. A newer requested version above that bound stays on the pass-through table.
`SHIM_STRICT_ABI=0` (also `false` or `no`) lifts only that upper-bound refusal: slot and
compatibility gates still apply, and handlers that read catalog-positional arguments
still need a runtime slot proof, except where decoded x86 stack-width evidence selects
a matching variant. Unreadable thunks and float/double shapes remain proof-gated.
Argument-independent constant/local handlers and x64 tolerant forwarders do not need an
anchor proof after the opt-out. On x86 the generated `thiscall` stubs put the original
`this` in ECX. For a newer version the live stack width can select a variant with up to
eight extra caller words. x64 uses fixed-arity tolerant forwarders for the same purpose.
The gate logic lives in
`Bootstrap/DynamicTables.cs`; see
[tools/README.md](../../tools/README.md#source-generation) for source generation.

### Hooks, visibility and the overlay host

- **Registry observation.** MinHook detours `RegQueryValueExW/A` and `RegGetValueW/A`;
  answers are returned unchanged. A matching-bitness read of
  `SteamClientDll`/`SteamClientDll64` resolves and loads the real client as a side
  effect. Internal lookups use a thread-static bypass.
- **Loader redirects.** `LoadLibraryW/A/ExW/ExA` detours route bare
  `steamclient.dll`/`steamclient64.dll` names and the resolved original path to the
  loaded shim, adding a loader reference. With `HideModule`, after the first
  `CreateInterface` hand-off these redirects are retired once a targeted hook on the
  real client's `CreateInterface` is installed; if that fails, they stay active.
- **`HideModule`.** The module is pinned permanently at attach regardless of the
  setting. With hiding enabled, its PEB loader entries are unlinked and name/path
  buffers wiped, while PE headers stay intact because the game resolves
  `CreateInterface` by handle. Pin, PEB unlink and the overlay library's cloak are
  isolated aspects: a failure is recorded but does not abort attach; a failed pin skips
  the PEB unlink.
- **Welcome guard.** Core's `WelcomeGuard` shows one non-blocking welcome per game
  build and writes its marker. `HideModule` suppresses both; `STEAMSHIM_QUIET`
  suppresses only the dialog.
- **Steam connection failure.** Core's `SteamConnectionGuard` treats a zero pipe or
  user handle from the connection handshake as a failure. The Native host shows a
  blocking English error dialog, regardless of `STEAMSHIM_QUIET`, hides the game's
  own windows, and exits the game with code 1 after the dialog is acknowledged; the
  error stays open until then.
- **Overlay host.** When `[Misc] Overlay=true`, a worker loads
  `SteamShim.Overlay.dll` from the shim directory, hides it when `HideModule` is set
  and resolves its pinned ordinals. It passes the resolved client path via ordinal 5,
  calls `StartRenderer` before device creation, then polls `IsEnabled` (waiting while
  not loaded or not initialized) before `Initialize`. Failures disable only the
  overlay; see [SteamShim.Overlay](../SteamShim.Overlay/README.md).
- **Compatibility report.** When `SHIM_COMPAT_REPORT_DIR` is set, each process writes
  `steamshim-compat-<pid>.json` with live-registry status, the ABI evidence bound and
  per-version mounted or skipped slots with reasons.
- **Diagnostics.** `SteamShim_LastError` returns the process-wide last error as a UTF-8
  pointer valid until that API's next call on the same thread. `SHIM_DEBUG_LOG` writes
  lifecycle, hook and decision messages; `SHIM_TRACE` adds wrapped-call traces.

### Exports and ABI

The image exports `CreateInterface`, legacy `Steam_*` entry points, the callback bridge
(`Steam_BGetCallback`, `Steam_FreeLastCallback`, `Steam_GetAPICallResult`) and the cdecl
control API below; the worker entry is stdcall. On x64, `tools/internal/finalize_pe.py`
hides product-named control exports and pins them at these ordinals. It also adds
ABI-preserving forwarders for entries in the original `steam_api` export set that
NativeAOT did not emit (currently the six optional `Breakpad_Steam*` helpers), resolved
by `SteamShim_ResolveExport`; an absent optional export receives a no-op stub. x86 stays
a raw NativeAOT image and keeps export names. Use the build scripts; a raw `dotnet
publish` is not the deployable x64 ABI.

| Export | x64 ordinal | Contract |
|---|---:|---|
| `SteamShim` | 8 | Returns the in-repo diagnostics helper table after ensuring attach. |
| `SteamShim_Attach(module)` | 50 | Idempotent attach barrier; returns 1 on completion. |
| `SteamShim_BootstrapWorker(module)` | 51 | Stdcall worker-thread entry started by the x64 PE entry-point stub added by `finalize_pe.py`; the managed initializer uses an internal equivalent. |
| `SteamShim_Initialize(ini, data, client)` | 52 | Explicit initialization with UTF-8 paths; returns 1 on success. |
| `SteamShim_LastError()` | 53 | Process last error as a UTF-8 pointer. |
| `SteamShim_ResolveExport(name)` | 54 | Resolves an optional original-client export for generated forwarders. |
| `SteamShim_WrapInterface(original, version)` | 55 | Returns a wrapped interface when wrapping applies, the original instance unchanged when it does not, or 0 on deferral/error. |

## Dependencies

| Dependency | Use |
|---|---|
| [SteamShim.Core](../SteamShim.Core/README.md) | Project reference. `FixRuntime`, `FixConfiguration`, catalog and emulated interface state, callbacks, storage, inventory and workshop. |
| MinHook 1.3.4 | Statically linked from pinned x64/x86 libraries; hashes are verified before build. No MinHook DLL ships. |
| Windows APIs | Kernel32, Advapi32, Ntdll, User32, Shell32 and Ucrtbase for loader/registry hooks, memory, module visibility, shell helpers and diagnostics. |
| Original Steam client | Resolved from the registry or a supplied path and loaded at runtime. Not shipped with the shim. |
| SteamShim.Overlay.dll | Optional runtime companion loaded when `[Misc] Overlay` is enabled. No compile-time reference. |
| `steam_api` in the game | Runtime input for the live slot registry and x86 stack-width evidence. Not shim code. |

Native targets `net11.0` on Windows, publishes with `PublishAot` as a shared library,
and selects x86 code with the RID-dependent `STEAMSHIM_X86` define. Build inputs also
include `build/metadata` and the Python generator; see [tools/README.md](../../tools/README.md)
and [build/README.md](../../build/README.md).

## Usage

Deploy `SteamShim.dll` and `SteamShim.ini` together, then start the game through the
Loader or inject the DLL; see [SteamShim.Loader](../SteamShim.Loader/README.md) for
injection options and the INI-map transport. Native reads `[Main]`, `[Misc]`, `[DLC]`,
`[Interfaces]`, `[Storage]` and `[UGC]`; [SteamShim.Core](../SteamShim.Core/README.md)
documents the keys and data layout. `Overlay` defaults to true in the shipped template
and `HideModule` to false.

Runtime controls read from the environment:

| Variable | Effect |
|---|---|
| `SHIM_STRICT_ABI` | Default strict; `0`, `false` or `no` opts out of the ABI evidence upper-bound check. |
| `SHIM_COMPAT_REPORT_DIR` | Directory for per-process JSON compatibility reports. |
| `STEAMSHIM_DISABLE_SELF_BOOTSTRAP` | `1`/`true` suppresses the managed module-initializer worker for diagnostics. The finalized x64 PE-entry worker still runs. |

`STEAMSHIM_READY_EVENT` and `STEAMSHIM_EARLY_CLOAK` are Loader-to-shim handshake
values. They are consumed at load and should not be set manually. Configuration can
also come from the Loader's in-memory map; direct launches use the sidecar file.

## Build and test

The generated sources under `Generated/` are checked in and come from the generator and
`build/metadata`; do not hand-edit them. From the repository root:

```powershell
./steam.ps1 generate    # regenerate C# from metadata, then format
./steam.ps1 build       # publish development distributions in artifacts\dist\
./test.ps1              # full verification pipeline
```

`./test.ps1` builds the managed suites, publishes and finalizes the x64 images, runs
the Native runtime smoke/protocol checks and the real 32-bit Native x86 suite, and runs
the Overlay suite. `./steam.ps1 test -X86` runs only the x86 managed and native suites;
`./tests/Check-NativeX86.ps1` is the focused Native x86 entry point. See
[tests/README.md](../../tests/README.md) and [build/README.md](../../build/README.md).

Builds use the .NET SDK selected by `global.json`, the MSVC C++ toolchain and Windows
SDK for NativeAOT linking, and Python for generation, finalization and PE verification.

## Related documentation

- [Repository overview](../../README.md)
- [SteamShim.Core](../SteamShim.Core/README.md) — emulation state, configuration and storage
- [SteamShim.Loader](../SteamShim.Loader/README.md) — launching and injection
- [SteamShim.Overlay](../SteamShim.Overlay/README.md) — optional host-driven overlay
- [SteamShim.Demo](../SteamShim.Demo/README.md) — live and diagnostic test host
- [tools/README.md](../../tools/README.md) — generation, ABI evidence and ABI tolerance
- [build/README.md](../../build/README.md) — build, publish and finalization
- [tests/README.md](../../tests/README.md) — test suites and commands
