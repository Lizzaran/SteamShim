# Test coverage notes

The [test guide](README.md) covers commands, runners and shared infrastructure. This file
records the less obvious coverage and the limits of what the fixtures prove.

## Managed state, persistence and desktop

Core checks use temporary directories and synthetic data; they do not contact Steam.
They cover both callback completion orders, polling and cancellation, handle-pool reuse,
failed inventory and statistics writes followed by retries, statistics conflicts, and
concurrent storage writers competing for the last free megabyte. An over-quota first
chunk, an empty stream or a rejected block must leave the existing save intact. Separate
cases cover reclaiming a missing or blocked save location, invalid file paths and links,
inventory serialization, workshop metadata and the shared INI reader used by Core and the
editor.

Shell and Launcher tests use the same input through the editor and Core models, then check
encoding transitions, duplicate keys, conditional saves, external edits that preserve file
length and timestamp, and library recovery. Profile-mode moves are tested at every
durable step: prepared journal, backup verification, committed and interrupted moves,
competing writers and a changed backup during confirmation. Artwork and metadata checks
exercise offline reuse, failed replacement, explicit refresh and cache limits. Store
tests use local responses and a test double.

Launcher tests model interrupted game-folder updates before and after the library commit,
including manual copies made during a repair, a second interruption during rollback or
cleanup, edited backups and a later release. Monitor tests use real temporary directories
for atomic replacement, renames, deletions, folders blocking an INI, coalescing and
cancellation. The hidden Launcher window also checks that external library and INI
changes reach the UI without a manual refresh.

`Check-Desktop.ps1` adds what unit tests cannot see. It copies each published executable
into an empty directory, starts a hidden test window, checks minimum sizes and controls,
verifies that each app accepts its own source build ID and rejects the other
configuration, and exercises Launcher's single-instance handoff. Its benchmark mode warms
each case before timing repeated refresh, lookup, serialization and filtering work. These
checks need published applications but not a live store. `-CheckPackages` is the only
desktop mode that queries configured package sources.

The default MSTest runs are isolated. The manual Launcher smoke command
(`SteamShim.Launcher.Tests <gameFolder> ...`) reads the folders passed to it and is the
place where real game files can be involved; use disposable copies for such runs.

## Native runtime and ABI evidence

The Native console suite runs the managed Native assembly against local mocks and fixture
images. It covers interface routing, option/environment parsing, configuration, callbacks,
UTF-8 buffers, storage and inventory results, workshop queries, tickets, cloaking,
redirect retirement and module lifetime. The full pipeline additionally builds real native
fixtures:

- `native_smoke.py` loads the published `SteamShim.dll` with a mock `steamclient.dll`,
  once normally and once with module hiding, and checks exported entry points, runtime
  behavior and UTF-8-to-UTF-16 conversion. This is a mock-client test, not a Steam or game
  launch.
- `native_protocol_snapshot.py` executes the inventory/workshop protocol operations and
  compares the result with `Shared/Contracts/native-protocol.json`. `verify_pe.py` checks
  finalized exports and unwind data independently.
- `steam_api_lifetime.c` supplies incomplete and complete API modules for the SDK lifetime
  probe. `native_mock.c` is the controllable client used by the smoke and protocol runs.

The C++ `callback_layout.cpp` fixture is a manual, compile-time layout assertion for the
named Steam structures. It is not wired into `Verify.ps1` or `Check-Build.ps1`. Compile it
against the SDK headers in both x64 and x86 developer environments; it needs no Steam
client:

```powershell
cl /nologo /std:c++17 /Zs /I"<SDK>\public\steam" tests\SteamShim.Native.Tests\callback_layout.cpp
```

`generator_evidence_checks.py`, `flat_registry_checks.py`, `partner_sdk_checks.py`, and
the import, snapshot, struct-layout and ABI-history checks run in the full pipeline. They validate generated
catalog evidence against the current SDK manifest and catalog data, and the partner cache
tooling against offline archive fixtures; see the [tools guide](../tools/README.md#abi-evidence-and-sdk-import).
The partner-derived flat-registry and architecture checks need the extracted partner cache
and print an explicit skip when it is unavailable; the synthetic decoder checks always run.
When the cache is present, the fallback check also compares the decoded, pinned table with
the checked-in `FlatSlotRegistry.g.cs` (ignoring formatting) so stale generated evidence fails.
A clean checkout without the cache therefore does not re-prove the checked-in fallback's
provenance; run the partner sync/extract workflow before treating that table as verified.
The catalog import checks cover append-only base-version extensions, cumulative and
repeated imports, older snapshots, and rejected same-slot changes with synthetic headers;
they do not prove behavior against a future Valve SDK.
The snapshot registration checks cover verified cache rehydration and rejection of an
extracted header set that no longer matches the reviewed manifest.
The build-script checks cover missing-cache reconstruction for both partner and
single-import flows, the single-import dry run, rollback of a reconstructed cache,
`update.ps1` option/cookie forwarding, and the partner-cache completeness gate that
keeps the checked-in fallback when an expected DLL is missing or a downloaded DLL
does not match the report, while unrelated extra extraction folders are ignored.
They do not replace runtime tests with a live client.

Native tests have deliberate limits. The inventory result-ID check verifies the known
account and the pre-identity compatibility fallback, but does not discover SteamID from
the real client. Property-update handles do not have a complete update lifecycle, so a
successful local property test does not establish native support for that operation. The
x86 layout assertions cover only the structures named in the fixture. The Native.X86
suite checks generated thiscall and stack-arity variants in a real 32-bit host, but offline
results do not establish compatibility with an arbitrary x86 game. The co-op regressions
cover `GetAPICallFailureReason` for `SteamUtils002` and `004` through `011` on x64 and
x86, including local and opaque handles.

## Loader

`run-loader-checks.ps1` publishes the x64/x86 loader and real test targets, DLLs, a GUI
target and a launcher, then runs the injection matrix. It covers fixed and automatic
methods, cross-bitness delegation, verification, hidden configuration maps, watch/debug
children, creation-time binding, APC completion and cleanup, bootstrap failures and
`steam_appid.txt` restore behavior. The deterministic option harness separately covers
CLI aliases and parse failures, INI discovery and precedence, ranges, `--ini-map` and the
restore helper. It also launches the real loader against fixtures and checks injection and
watch behavior. `./test.ps1 -Loader` runs that option harness, not the larger functional
harness.

Run the loader harness without elevation. The elevated-trust cases simulate an elevated
token and set the loader's test-only switches themselves, because a real elevated loader
correctly refuses the user-writable test fixtures. Production runs leave those switches
unset and the test hooks inert. The suite does not cover the complete lifecycle of a
user-created `steam_appid.txt`, and a passing offline run does not guarantee x86 runtime
compatibility for a real game.

## Overlay

The Overlay console runner and its MSTest wrapper enumerate the same scenario list. The
list includes direct installation/binding cases and generated combinations plus
compatibility cases, all using test doubles rather than a live Steam start. `Build-Overlay.ps1`
derives the expected count from `--count`, runs the MSTest cases and the polling benchmark,
and checks that all enumerated scenarios ran. `-OfflineOnly` stops before the NativeAOT
publish and C/C++ checks. A full run also publishes the overlay, compiles `NativeCheck.c`
and `NativeSdkCheck.cpp` against its import library, and runs the host-ABI check.
`-WithVulkan` downloads and digest-checks the pinned Vulkan headers for that build;
`-WithSymbols` selects a separate diagnostic output.

`Test-SteamSdk.ps1` drives the compiled C++ sample against original SDK modules. It needs
an isolated, unmodified Steamworks sample, a separate 64-bit PowerShell process, a
signed-in Steam client and Steam's overlay enabled. It starts one process per graphics
backend and fails a combination unless enough frames were presented and Steam reported
the overlay active. Backend availability depends on the machine; a missing adapter is a
reported unavailable case, not a successful overlay. It does not test a particular game
and does not inspect the menu visually.

## Live shim, demo audits and build checks

`Check-Shim.ps1` runs the published demo through the loader and explicit Core/Native
checks, including injection methods, managed-map starts, attach, verification, ticket
behavior and loader/process modes. It stages the overlay DLL but fixes `Overlay=false`.
`Check-Stealth.ps1` adds live overlay on/off scenarios, the demo's detection and exposure
audits, negative controls, clean and hidden-shim runs, and functional watch/attach cases.
Both need the `Build` and `Demo` artifacts and a signed-in Steam client, and work on
temporary reports and game copies.

Most functional scenarios set the test-only `STEAMSHIM_TEST_NO_EXPOSURE_AUDIT=1` switch
because a deliberate shim injection would otherwise fail the demo's integrity gate. Each
suppression is printed. The clean and hidden-shim exposure scenarios run without the
switch and require the documented pass or `integrity.failure="exposure"` outcome.
`Check-Publish.ps1` verifies the packaged executable, its detached signature, checksums
and initial protection state on temporary copies; `-LiveOverlay` needs Steam's overlay
enabled for the signed-in account. These are local checks of the described behaviors, not
proof against anti-cheat software, kernel-level tampering or a rebuilt verifier.

Build-script coverage lives in isolated temporary checkouts. `Check-Build.ps1` exercises
entry-point dispatch, argument validation, release staging and replacement, `-Clean` and
`-Strict` behavior, PE architecture rejection (with synthetic PE fixtures), ZIP output and
Import rollback. `Check-DesktopStages.ps1` tests stale publish-folder cleanup and junction
handling without building the desktop apps. `Check-ContractVerifier.ps1` tests the API
comparer independently of the product build. None of these checks replaces the actual
release folder, and live compatibility with third-party games remains outside the
repository's automated suites.
