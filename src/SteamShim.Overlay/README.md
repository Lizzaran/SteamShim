# SteamShim.Overlay

`SteamShim.Overlay` builds the host-driven Windows overlay bridge `SteamShim.Overlay.dll`
(pure managed C# NativeAOT). Loading it starts no thread and runs no Steam or overlay
code; the host calls its seven C exports. It validates a Steam installation, loads
Valve's game overlay renderer and attaches to the game-owned Steam session, creating one
only when explicitly initialized without one. It is not Valve's
`GameOverlayRenderer*.dll`; that library is the renderer it loads.

## Role

- Finds a usable Steam client/renderer installation, loads Valve's overlay renderer
  before the game creates a graphics device, and binds the game's loaded `steam_api`
  flat exports.
- Tracks whether the overlay owns Steam initialization or is a guest of the game's
  session. Renderer startup, session start, status and shutdown use a minimal C ABI with
  result codes and thread-local diagnostics.
- The in-repo host is [SteamShim.Native](../SteamShim.Native/README.md)'s overlay host,
  which loads it when `[Misc] Overlay=true`; the overlay has no INI section or file of
  its own. It is not referenced by [SteamShim.Loader](../SteamShim.Loader/README.md),
  and direct hosts supply their own call order and optional authenticated path.
- Does not inject code, hook Steam, emulate interfaces, own callbacks or persist
  configuration. The game's `steam_api` remains the session owner unless the overlay
  explicitly starts a session.

## C ABI

[SteamShim.Overlay.h](SteamShim.Overlay.h) is the public contract and
`OverlayExports.cs` implements it. Every export is cdecl on x64 and x86. Finalized images
have no overlay export names: `tools/internal/finalize_overlay.py` pins them at ordinals
1–7, and the header defines matching `OVERLAY_RUNTIME_ORDINAL_*` values and typedefs.
Resolve entries with `GetProcAddress(module, (LPCSTR)ordinal)`. Raw publish output keeps
`OverlayRuntime_*` names and is not the distribution ABI.

| Ordinal | Export | Purpose |
|---:|---|---|
| 1 | `CheckInstallation` | Returns `Ok` when a usable Steam client/renderer installation is found, or when an active game session already provides an enabled Steam overlay. Does not load the renderer or start Steam. |
| 2 | `GetLastError` | Copies the calling thread's UTF-8 diagnostic into a host buffer. |
| 3 | `Initialize` | Attaches to the game's active Steam session, or opens an overlay-owned session when none is active. |
| 4 | `IsEnabled` | Reports overlay availability and may join an already-active game session for the query; never initializes Steam. |
| 5 | `SetAuthenticatedClient` | Sets or clears the in-process path of the original `steamclient` that the host resolved. |
| 6 | `Shutdown` | Detaches from the game's session and shuts down only a session the overlay itself opened. |
| 7 | `StartRenderer` | Loads Valve's `GameOverlayRenderer64.dll` (x64) or `GameOverlayRenderer.dll` (x86) from the validated installation. |

Results are `int32_t`: `0` is `Ok`, `1` is `Enabled`; negative values are failures
(`SteamNotRunning`, `ClientPathMissing`, `ClientPathInvalid`, `RendererMissing`,
`RegistryAccessDenied`, `ApiNotLoaded`, `IncompatibleApi`, `InitializationFailed`,
`NotInitialized`, `UtilitiesUnavailable`, `UnexpectedError`). The header is
authoritative. Session, installation, renderer and diagnostic exports catch managed
exceptions and return a negative result instead of allowing them across the ABI.

`GetLastError(buffer, capacity)` returns the required capacity including the NUL
terminator (`1` when empty); zero queries size and a short buffer receives a complete,
NUL-terminated UTF-8 prefix. Messages are thread-local. `SetAuthenticatedClient` takes
UTF-8 bytes (up to 98,304), clears on length 0 and keeps the previous path on invalid
input; this explicit in-process channel uses no environment variable or named object.

## Architecture

| Area | Source | Responsibility |
|---|---|---|
| Host API | `OverlayExports.cs`, `SteamShim.Overlay.h` | Cdecl entry points, ordinal contract and exception containment. |
| Session | `OverlaySession.cs`, `SteamClient.cs`, `ISteamClient.cs` | Process-wide connection state, ownership, binding to `steam_api` flat exports and deterministic module release. |
| Discovery | `OverlayInstallation.cs`, `SteamApiLocator.cs`, `AlternativeModuleEnumerator.cs` | Steam installation evidence, client witness checks, renderer loading and `steam_api` module discovery. |
| Diagnostics | `OverlayDiagnostics.cs`, `OverlayResult.cs` | Result codes and thread-local error text. |

### Session lifecycle

- `CheckInstallation` validates the candidate installation and renderer file without
  loading the renderer. If that fails, it accepts an already-active Steamworks overlay on
  the active game session as sufficient evidence. It never starts Steam.
- `StartRenderer` loads the renderer once under a process-wide lock; it requires an
  existing valid installation, is idempotent after success and never initializes Steam.
- `Initialize` binds the loaded `steam_api`. An already active
  `SteamAPI_GetHSteamPipe` records a game-owned connection; otherwise it calls
  `SteamAPI_InitFlat` (or `SteamAPI_Init`/`InitSafe`) and records an overlay-owned
  connection. `Shutdown` calls `SteamAPI_Shutdown` only for the owned case. A repeated
  start for the same pipe keeps the connection; a replacement retires a previously
  owned session.
- `IsEnabled` returns `Enabled` when Steam reports its overlay enabled, `Ok` when
  unavailable or still starting, or a negative result. With no active connection it may
  bind an already-active game session for the query, but never initializes Steam. After
  `Shutdown`, automatic attachment stays off until explicit `Initialize` succeeds.
- `Shutdown` clears the connection first and then performs any owned
  `SteamAPI_Shutdown`; a game-owned session is only detached. It is safe when not
  initialized. The session gate and reentrancy checks prevent a call from inside a Steam
  callback from tearing down a newer connection.

The session is process-wide. Ownership is the central safety rule: a game's session is
never shut down, while an overlay-owned session is balanced. `SteamClient` holds its own
module reference, so host unloads cannot invalidate function pointers.

### Steam client discovery and authentication

The overlay resolves installations from HKCU
`Software\Valve\Steam\ActiveProcess` client path values and HKLM `InstallPath` in both
registry views. The real client module loaded in the process is a witness, including a
path supplied through Native's `SetAuthenticatedClient` channel. A loaded module is
accepted only when its full canonical path matches that path or its directory matches a
validated installation; an unauthenticated module never displaces the registry, and an
authenticated one wins over a complete older installation. Shim paths are recognized and
excluded. Paths must be drive-qualified local paths, the client file must be
`steamclient.dll`/`steamclient64.dll`, and the matching-architecture renderer must exist
beside it. Both registry views are tried independently, so a denied or stale view does
not hide a valid one.

`SteamApiLocator` finds `steam_api64.dll`/`steam_api.dll` by standard name or a renamed
module via a cached Toolhelp snapshot. It takes a `+1` module reference before binding,
resolves the required flat exports (`GetHSteamPipe`, versioned Utils getter,
`IsOverlayEnabled`, optional lifecycle exports) and holds that reference until the
connection is retired. With several loaded `steam_api` modules, candidates are tried
without changing Steam state; an already-active candidate is preferred for status
queries. No C++ vtable or runtime link to Steamworks is required.

## Dependencies

- Windows default build: `net11.0-windows`, `RuntimeIdentifier=win-x64`, NativeAOT shared
  library, and no project or third-party package references.
- Runtime inputs are the game's loaded `steam_api` (the flat exports listed above) and
  Steam's own `GameOverlayRenderer*.dll` from the validated installation. The renderer is
  not included in this repository.
- Registry access and Win32 module loading use Windows facilities. There is no reference
  to Core or Native, and the Loader does not consume the overlay; its in-repo suite is
  `tests/SteamShim.Overlay.Tests`.

## Usage

For a host that starts the game's Steam session itself, the usual order is:

1. Load `SteamShim.Overlay.dll` outside the Windows loader lock and resolve the seven
   exports by ordinal.
2. Call `StartRenderer` before the game creates its D3D/Vulkan device; Valve's renderer
   must already be in the process.
3. After the game owns a Steam pipe, call `Initialize`. Then call `IsEnabled` to query
   status; `Enabled` means the Steam overlay is available.
4. On teardown, call `Shutdown` and unload the DLL only after no export pointer or
   session remains in use.

A direct host that wants a game-owned session must call `Initialize` only after the
game's pipe exists; otherwise the overlay creates its own. Native polls `IsEnabled` past
`NotInitialized`/`ApiNotLoaded` before `Initialize` and calls `SetAuthenticatedClient`
before renderer startup. Use the header typedefs and ordinal constants; no import library
is needed at runtime. The shipped template sets Native's `[Misc] Overlay` to true.

## Build and test

The publish output is `SteamShim.Overlay.dll`, a C#-only NativeAOT shared library with no
C++ layer. Release uses `OptimizationPreference=Speed`, disables the NativeAOT debugger
contract and omits PDBs unless `OverlaySymbols=true`, with deterministic linker options.
The raw image must be finalized by `tools/internal/finalize_overlay.py` (strip export
names and pin ordinals 1–7 in Debug and Release); do not ship a bare `dotnet publish`.

```powershell
./steam.ps1 build       # build distributions, including the finalized overlay
./test.ps1               # full pipeline, including Overlay tests and C checks
./tests/SteamShim.Overlay.Tests/Build-Overlay.ps1 -OfflineOnly
```

`Build-Overlay.ps1 -OfflineOnly` runs the offline suite against test doubles without
publishing; omit the switch to publish and run native x64 checks. `./test.ps1` also runs
the lifetime probe and C header/export checks after finalization. See
[tests/README.md](../../tests/README.md) and [build/README.md](../../build/README.md).

The project defaults to `win-x64`. `build/Publish-Distribution.ps1` also attempts a
best-effort `win-x86` publish via `-r win-x86` and applies the same finalization before
copying it under `x86\`; a failure is reported and skipped. The header and exports are
cdecl on both architectures. Native is the in-repo host that loads the finalized overlay
by ordinal; the Loader only injects Native.

## Related documentation

- [Repository overview](../../README.md)
- [SteamShim.Native](../SteamShim.Native/README.md) — bootstrap, overlay host and ABI image finalization
- [SteamShim.Core](../SteamShim.Core/README.md) — emulation, configuration and per-game data
- [SteamShim.Loader](../SteamShim.Loader/README.md) — injection and startup
- [SteamShim.Demo](../SteamShim.Demo/README.md) — diagnostic and live test host
- [tools/README.md](../../tools/README.md) — overlay export finalization
- [build/README.md](../../build/README.md) and [tests/README.md](../../tests/README.md) — build and verification workflow
