# Development tools

`tools/` contains the low-level code generators, ABI evidence and SDK import tools, PE finalizers, API snapshot verifier and two manual diagnostics. The build and test scripts call them directly; [steam-tools.ps1](steam-tools.ps1) exposes the same commands for inspection and manual workflows. Routine work uses the root entry points; [build/README.md](../build/README.md) puts these tools in pipeline order.

## Role

Every low-level command starts at [steam-tools.ps1](steam-tools.ps1), which validates the command and forwards all remaining arguments. Python implementations and shared modules live in `internal/`. Of the three .NET projects, ContractVerifier is part of [SteamShim.sln](../SteamShim.sln) and is built and run by full verification; HookBench and SteamApiHost are manual-only projects outside the solution. There is no separate tools build.

| Command | Purpose | Implementation | Used by |
| --- | --- | --- | --- |
| `generate` | Regenerate modern, legacy and flat-slot C# sources | `internal/generate.py`, `generate_legacy.py`, `generate_flat_registry.py` | Generate, test |
| `finalize-pe` | Restore exports and add the x64 ABI glue | `internal/finalize_pe.py` | Build, release, test |
| `finalize-overlay` | Hide Overlay export names and pin ordinals | `internal/finalize_overlay.py` | Build, release, test |
| `flat-registry` | Extract a slot map from a `steam_api64.dll`, or regenerate the partner-SDK fallback | `internal/generate_flat_registry.py` | Manual; Generate uses the partner SDK x64 DLLs |
| `abi-history` | Derive or verify header and layout evidence | `internal/derive_abi_history.py` | Import, test, manual |
| `import-catalog` | Derive catalog versions from SDK headers | `internal/import_catalog.py` | Import, manual |
| `register-snapshot` | Register local SDK headers in the manifest and cache | `internal/register_snapshot.py` | Import, manual |
| `partner-sdk` | Inventory, sync, verify, extract and hash Steamworks partner SDK archives | `internal/partner_sdk.py` | Manual; `steam.ps1 partner` consumes the cache |
| `contract-verifier` | Compare or update the public API snapshots | ContractVerifier | Test, CI, manual |
| `benchmark` | Measure the process-global hooks | HookBench | Manual only |
| `api-host` | Diagnose the Steam init chain | SteamApiHost | Manual only |

## Architecture

For Python commands the dispatcher runs `python tools/internal/<name>.py` with the remaining arguments; for .NET commands it runs `dotnet run --project tools/<Project> --` with the same arguments and propagates the exit code. The `generate` command is special: it calls `Invoke-SourceGeneration` in [BuildSupport.ps1](../build/BuildSupport.ps1), the same routine Generate.ps1 uses on a cache miss. It does not format or update the generation cache.

The shared Python modules keep parsing out of the entry points. `pe_image.py` reads PE32 and PE32+ export tables for both finalizers and the flat-registry extractor. `steam_abi.py` models C++ signatures, `steam_sdk.py` discovers headers and extracts vtable and struct layouts, `steam_catalog.py` loads the audited and imported catalogs, and `steam_sources.py` owns the snapshot manifest, header hashes, cache provenance and evidence binding. Evidence tools never import the generator, so handler decisions cannot leak into ABI derivation. The .NET projects inherit [Directory.Build.props](../Directory.Build.props) and build under `artifacts/bin/<Project>/<Configuration>/net11.0/`.

## Usage

Run commands from the repository root. `./tools/steam-tools.ps1 help` lists the command set. Options after a command are passed unchanged to that tool.

`./steam.ps1 tools <command>` reaches the same dispatcher through the root command set.

### Source generation

```powershell
./steam.ps1 generate
./tools/steam-tools.ps1 generate
```

`steam.ps1 generate` runs Generate.ps1: it reuses verified outputs when the input and output fingerprints match, always formats and caches its fingerprint in `artifacts/cache/generation-cache.json`. When the generators run they write the four reports under `artifacts/reports/generation/`. The low-level `generate` command runs the same generators directly under the fallback-completeness gate, does not format and does not update the cache.

The generators used by `generate` write C# under `src/SteamShim.Native/Generated/`, which is checked in. `generate.py` emits the per-interface adapters, routing, interface index and tolerant stubs. `generate_legacy.py` emits `LegacyInterfaces.g.cs` from `interface-tables.json` and `legacy-forward-slots.json`. `generate_flat_registry.py --emit-cs-partner-sdk` generates the fallback `FlatSlotRegistry.g.cs` from the extracted partner SDK x64 `steam_api64.dll` files for the labels in `build/metadata/partner-releases.json`, and cross-checks the x86 partner DLLs against that table; the generator consumes only the exact `win64`/`win32` layout and requires the x86 cross-check. The build invokes it only when the versioned archive-derived metadata report (`artifacts/reports/partner-sdk/releases.json`, schema `steamshim.partner-sdk-metadata/2`) matches the pinned inventory and every extracted DLL matches the report's size and SHA-256; otherwise the checked-in table stays in place. Extra extraction folders are ignored once the inventory labels validate; an unreadable, invalid or label-less lockfile fails closed. Do not edit generated files by hand.

Imported handlers with a `handlerSource` are gated by both the target interface and the source interface's ABI evidence. This prevents a curated handler audited for a newer struct layout from being mounted through an older static table. Exact catalog versions that fail a gate (or have no adapted handler) use the pass-through thunk for that slot. The x86 extra-argument variants are emitted only for the newest catalog version per family and for catalog versions followed by a version-number gap, because only those versions can be selected as the closest lower version for an unlisted newer request.

Generation validates its inputs before writing. It binds ABI history sources and struct evidence to `sdk-sources.json`, `struct-targets.json` and the catalog, checks ABI and tolerance flags, and refuses to emit an imported interface without matching history evidence. Stale or incomplete evidence stops with the command that reruns `abi-history`. Curated gates in `abi-overrides.json` are merged with header-derived lower bounds using `max()`, so imports can tighten a gate but never weaken it. Layout fingerprints are conservative declaration-level evidence, not compiled `sizeof` or `offsetof` measurements; curated RVA and layout gates remain the authority where headers do not prove an older ABI.

After editing metadata or a generator, run `./steam.ps1 generate`, review the checked-in C# diff and run `./test.ps1`. If the new data comes from an SDK, use the import workflow below so the catalog, headers, history and verification stay in step instead of copying headers into the manifest by hand.

### Flat registry extraction

```powershell
./tools/steam-tools.ps1 flat-registry <steam_api64.dll> [output.json]
./tools/steam-tools.ps1 flat-registry --emit-cs-partner-sdk <extracted-partner-sdk-root> <FlatSlotRegistry.g.cs>
./tools/steam-tools.ps1 flat-registry --check-partner-sdk-arches <extracted-partner-sdk-root>
```

The extractor follows the vtable register from `mov reg,[rcx]`/`[rdx]` through stack prologues, argument setup, direct or register-tail dispatches and call wrappers. It handles disp0/disp8/disp32, `rax`/`r10`/`r8` bases, `jmp` and `call`, and wrappers that load a method pointer before tail-jumping. This decodes all 921 interface exports in SDK 1.65 and all interface exports in the seven x64 game DLLs used for validation, but game binaries are not repository inputs. It writes a JSON map of interface, method and slot plus the pinned interface versions it observed. For `ISteamClient`, the newest embedded `SteamClientNNN` string wins because binaries commonly retain `SteamClient017` alongside the version they target.

The checked-in fallback is generated from all x64 `steam_api64.dll` files in the extracted, hash-pinned partner SDK cache: 40 pin families, 73 pin tables and 2,649 slots. Registries are grouped by exact pin version, so methods from different versions are never merged into one table. The merger accepts duplicate slots only for verified inline-helper and deprecation aliases (`ISteamNetworkingUtils`, `ISteamUser021`, `ISteamUtils010`); every other duplicate fails generation. Per-game extractions belong under the ignored `artifacts/cache/` tree and must not be added under `build/metadata/`.

The 66 x86 partner SDK `steam_api.dll` releases are checked against the shared table: they produce the same 73 pin groups and agree on 2,484 common method slots with 0 conflicts and 0 x86-only method slots. The x64 thunk decoder still resolves 165 additional method slots that the x86 scanner does not, so x64 remains the generation source while x86 is the consistency check. `generate` and the flat-registry test fail if the two architectures disagree.

### PE finalization

```powershell
./tools/steam-tools.ps1 finalize-pe <raw-SteamShim.dll> <final-SteamShim.dll>
./tools/steam-tools.ps1 finalize-overlay <raw-Overlay.dll> <final-Overlay.dll> --configuration Release
```

`finalize-pe` is x64 only. It restores the original exports and ordinals listed in `original-exports.json`, adds ABI-transparent forwarders, hides the shim contract export names and pins their ordinals. It also wraps the PE entry point so `DLL_PROCESS_ATTACH` starts `SteamShim_BootstrapWorker` on its own thread; `--no-attach` leaves the original entry point unwrapped. The forwarders preserve `RCX`, `RDX`, `R8`, `R9`, `XMM0` to `XMM3` and all caller stack arguments; ordinary C# resolves legacy exports, so no legacy signature is guessed. The tool writes `<output-name>.abi.json` beside the image, including whether the bootstrap was added. The x86 Native image is deliberately not finalized because the generated ABI glue is x64-only.

`finalize-overlay` handles x64 and x86. It hides the seven `OverlayRuntime_*` host export names and pins ordinals 1 to 7. Pass the configuration the raw image was published with: Debug NativeAOT images also export `DotNetRuntimeContractDescriptor`, which must be removed, and Release images must not contain it. Missing or unexpected exports are rejected. After finalization, BuildSupport runs the independent [verify_overlay_exports.py](../tests/SteamShim.Overlay.Tests/verify_overlay_exports.py) check.

**Never finalize in place.** Always read a raw NativeAOT image (the `native\` output where available, or a raw `-o` publish output) and write to a separate destination. Feeding a finalized image back in can fail or keep stale bytes. The build stages its finalized images under `artifacts/work/dist-final`; Verify writes them to `artifacts/verify/win-x64`.

### API snapshots

ContractVerifier compares the public .NET API of two built assemblies with `tests/Shared/Contracts/api-core.json` and `api-native.json`. For the native managed assembly it also checks the sizes and field offsets of four x64 layouts. Its command line is:

```text
ContractVerifier [--verify|--capture] <core.dll> <native-managed.dll> <contracts-directory>
```

```powershell
./tools/steam-tools.ps1 contract-verifier --verify <SteamShim.Core.dll> <managed SteamShim.dll> tests/Shared/Contracts
```

The full pipeline passes `artifacts/bin/SteamShim.Core/<Configuration>/net11.0/SteamShim.Core.dll` and `artifacts/bin/SteamShim.Native/<Configuration>/net11.0/SteamShim.dll`. The second is the managed assembly, not the NativeAOT `artifacts/dist/runtime/SteamShim.dll`.

- `--verify` is read-only. A difference reports the first affected type or member and exit code 1. Object property order and whitespace do not affect the comparison; array order does. Invalid command lines return exit code 2.
- `--capture` reads both assemblies before updating both snapshot files and reports how many files changed. Review the diff before committing an intentional API change. With no flag, the legacy `STEAMSHIM_CAPTURE_CONTRACTS=1` environment variable selects capture; an explicit flag takes precedence.
- `pwsh -File tests/Check-ContractVerifier.ps1` self-tests the verifier against sample assemblies in a temporary directory. `./test.ps1 -Contract` runs the same check. Full verification passes the built verifier to the same script. The separate `native-protocol.json` snapshot is checked by the native protocol test, not by ContractVerifier.

### ABI evidence and SDK import

```powershell
./tools/steam-tools.ps1 abi-history --download
./tools/steam-tools.ps1 abi-history --download-only
./tools/steam-tools.ps1 import-catalog --sdk <dir> --label <label>
./tools/steam-tools.ps1 register-snapshot --sdk <dir> --label <label>
```

`abi-history` parses the public headers of every snapshot in [sdk-sources.json](../build/metadata/sdk-sources.json) and writes [abi-history.json](../build/metadata/abi-history.json) (schema `steamshim.abi-history/2`). It records method signatures for every interface version, declaration-level struct-layout fingerprints for types used by catalog adapters, and per-method ABI lower bounds. The manifest baseline covers the ten interface headers plus `steam_api_common.h`, `steamclientpublic.h`, `steamnetworkingtypes.h` and `steamtypes.h`; every `isteam*.h` discovered in a snapshot is also parsed, and each header's parsed UTF-8 SHA-256 is recorded.

Method evolution is compared by normalized C++ ABI identity. Documentation macros, `const` qualifiers, parameter names and default arguments are ABI-neutral: the history refreshes those declarations without a warning. A genuinely new non-append layout is reported once rather than for every later snapshot that repeats it. Multi-line preprocessor macros are removed before method and layout parsing, platform conditionals are evaluated for the Windows x64 MSVC target with C operator precedence, token-level macro expansion (without adding implicit parentheses), short-circuit `&&`/`||`/`?:`, the SDK's SDR build macro is predefined, and legacy `OUT_*`, `BUFFER_COUNT` and `DESC` annotations are stripped, so macro bodies, inactive PS3/POSIX branches and parameter documentation do not become layout evidence or warnings. A condition the evaluator cannot parse keeps both possible branches and records a warning. A virtual destructor occupies its vtable slot as an uncataloged marker; its slot stays a pass-through thunk while every following method keeps its true slot.

`--download` fetches archive snapshots from their recorded commits into `artifacts/cache/sdk-headers/<label>`, verifies each header hash before writing history, and fails on a missing required header or a download failure. If cached provenance does not match the manifest, it treats the cache as stale and re-fetches its headers. Locally registered snapshots are read from the same cache and recorded as `local: true` without a commit; `--download` still requires that cache because it derives the snapshot's history. `--download-only` never writes history: it verifies existing evidence against the manifest, struct targets and catalog, and fails if a present cache's provenance or header hashes do not match. It skips a local cache only when its directory is absent. Verify runs it before the evidence tests; a changed commit or header set is not silently reused.

`register-snapshot` validates the label and header names, requires every manifest baseline header unless `--partial` is passed, copies those headers plus every discovered `isteam*.h` into a staging cache, swaps the cache atomically, and records hashes and a `local: true` entry in `sdk-sources.json`. Only header contents are cached; no local filesystem path is stored. `--require-existing-match` turns registration into a verified cache rehydration: the label must already be a local snapshot, and the supplied headers and hashes must match the manifest exactly; otherwise no cache or manifest change is written. For a one-off source, pass `--snapshot LABEL=DIR` (or `--headers-root`) with `--allow-unregistered-sources` to `abi-history`; the source is marked `oneOff` with a fingerprint, may not reuse a manifest label, and is not persisted. Use `register-snapshot` to keep it.

ABI history is bound to the manifest's labels, order, commits or local entries and per-header hashes, and to the pointer-passing method list in [struct-targets.json](../build/metadata/struct-targets.json) and the catalog classification. A mismatch is stale evidence and stops generation with the rerun command. Layout evidence is declaration-level and target-specific, not a compiled measurement; curated RVA and layout gates remain the authority for declarations the archive lacks.

The complete import workflow is `./steam.ps1 import -SdkDirectory <dir> -Label <label>`. It validates the SDK directory and label, dry-runs registration, backs up `imported-methods.json`, `abi-history.json`, `sdk-sources.json`, the target header cache, the generated sources and the generation cache, then runs `import-catalog`, `register-snapshot`, `abi-history --download` and Verify.ps1. Add `-SkipTest` to run Generate.ps1 instead of full verification, or `-DryRun` to validate without writing. Any failure restores all backed-up files and cache entries and removes outputs that did not exist before, including failures after generation has started. Missing caches of other local snapshots are reconstructed from the extracted partner SDKs before history is derived, using the same manifest-matching requirement as the partner workflow.

Use `import-catalog --include-history` to admit missing interface versions older than a family's newest known version. Without it, older versions are reported as `not_newer_than_known_catalog` and remain on the dynamic-table path. With the flag, declarations that cannot be classified (for example Valve's obsolete by-value `RemoteStorageUpdatePublishedFileRequest_t`) are reported as `unclassified_methods_not_imported`; the rest of that SDK still imports. `--baseline-only` on `import-catalog` and `register-snapshot --partial --baseline-only` restrict a historical release to the tracked header families instead of every optional `isteam*.h` it happens to contain. `./steam.ps1 partner` combines these options for the complete cached partner history and also imports the already registered archive snapshots, then refreshes ABI history and generation. Both import workflows reconstruct missing caches for non-selected local snapshots from `artifacts/cache/partner-sdk/extracted/<label>` with `--require-existing-match` before deriving history, so a filtered `-Version` refresh or a single import works after the non-versioned cache has been cleaned, while a changed extracted header still stops the run instead of replacing reviewed evidence.

### Partner SDK archives

The [partner download list](https://partner.steamgames.com/downloads/list) requires a signed-in Steamworks account. `./update.ps1` runs the complete refresh (sync, extract, metadata, partner import and full verification) from the repository root. To run the SDK cache stage yourself, use the same login for discovery, download and hash pinning:

```powershell
# Once per Python environment for interactive login
python -m pip install playwright

./tools/steam-tools.ps1 partner-sdk sync --all --login --write-inventory
./tools/steam-tools.ps1 partner-sdk extract --all
./tools/steam-tools.ps1 partner-sdk metadata --all

# Import the cache into the checked-in metadata and generate
./steam.ps1 partner -Refresh -SkipTest
./test.ps1
```

[partner_sdk.py](internal/partner_sdk.py) verifies the cache first. `sync --all --write-inventory` discovers the live list, downloads missing or invalid ZIPs and records verified `bytes` and `sha256` values for every archive; new releases are added to the inventory in the same step. Previously pinned releases that are temporarily absent from the live page are retained unless `--prune` is passed explicitly, so a short list never silently drops hashes; `--prune` only changes the written lockfile together with `--write-inventory`. An unreadable or invalid lockfile is preserved and stops sync/refresh instead of being replaced. If a ZIP is missing or invalid, `--login` opens a temporary Chrome, Edge or Playwright Chromium window. If none is installed, run `python -m playwright install chromium`. Sign in to Steamworks and complete Steam Guard in that window. Close it to cancel. The script waits up to ten minutes for the SDK list, closes the window automatically, then uses the same temporary session for the inventory and downloads. It does not read your browser profile or export cookies. Rerun the command after an interruption to reuse verified ZIPs.

Use `refresh --login` to inspect the live list without writing. Use `sync --all --login --write-inventory` when updating the checked-in inventory: it also downloads and pins new archives. A bare `refresh --write-inventory` refuses to write if newly discovered archives lack pins; rely on `sync` for a complete lockfile update. For unattended downloads, omit `--login` and supply `STEAM_PARTNER_COOKIE` or `--cookie-file` (a raw `Cookie:` header or Netscape cookie jar). You can still stage archives saved from a signed-in browser for releases already in the inventory.

```powershell
./tools/steam-tools.ps1 partner-sdk refresh --login
./tools/steam-tools.ps1 partner-sdk download --all --from-dir "$HOME\Downloads"

# Optional import after extraction and metadata generation
./steam.ps1 partner -SkipTest
```

`build/metadata/partner-releases.json` pins the 66 archives on the partner page (`1.00` through `1.65`, including lettered variants such as `1.58a`). `refresh` accepts only same-origin HTTPS archive links. Interactive and authenticated sync downloads require pending release links to appear on the authenticated list and reject archive redirects; retained releases that disappeared from the list must come from a verified cache. The interactive list page follows same-origin redirects (including URL normalization) up to three hops; archive requests and cookie-based redirects stay within `https://partner.steamgames.com`.

`download` and `sync` check ZIP integrity and the pinned size and SHA-256 before saving each archive to `artifacts/cache/partner-sdk/zips`. `extract` writes only top-level `public/steam/*.h` headers and the Win32/Win64 `steam_api` DLLs into `artifacts/cache/partner-sdk/extracted/<label>`. `metadata` regenerates the schema-v2 `artifacts/reports/partner-sdk/releases.json` with archive hashes, archive-derived header digests and DLL hashes, parsed interface versions and parser warnings, and rejects a cache whose extracted headers or DLLs differ from their archive members. The generation fallback uses that report, the pinned inventory and the extracted DLL hashes to verify cache completeness. The checked-in SDK manifest and ABI history remain the evidence used by the import chain.

All raw archives, extracted SDKs, cookie files and reports under `artifacts/` are local cache data. Never commit session cookies. The partner page currently offers 66 archives; the manifest has 68 historical snapshots because the existing reviewed archive evidence also includes `1.58` and `1.65a`, which are not separate partner page downloads.

The same steps by hand are below; the manual sequence does not provide Import.ps1's rollback:

```powershell
./tools/steam-tools.ps1 import-catalog --sdk <dir> --label <label>
./tools/steam-tools.ps1 register-snapshot --sdk <dir> --label <label>
./tools/steam-tools.ps1 abi-history --download
pwsh -File build/Generate.ps1
./test.ps1
```

- Vtable slots come from header declaration order, with MSVC's reverse ordering of same-name overload groups. The slot tests validate that rule against the catalog.
- A method reuses a curated handler only when its normalized C++ signature exactly matches on family, name, return type and parameter types. Every other method becomes a direct forwarder. A similar name never transfers semantics.
- Imported versions are written to `build/metadata/imported-methods.json`, separate from the audited `steam-methods.json`; re-importing a label replaces its imported interface entries. Base-version appends are accumulated across snapshots, so importing an older label never removes methods already discovered by a newer one. Generation refuses an imported interface until matching ABI history exists.
- New interface families are reported but not imported unless `--include-new-families` is passed; the runtime already forwards unknown families safely. Methods appended to a version already in the base catalog are detected from the headers, recorded in the imported document's `appends` section, and generated as direct forwarders in that version's static table. Existing slots must keep their signatures and new slots must be contiguous after the highest known slot; older snapshots that omit known methods remain valid, while non-append changes are reported as `existing_version_changed` and never folded into the table.

### Benchmark and diagnostic host

`./tools/steam-tools.ps1 benchmark ref` measures `RegQueryValueExW` and `LoadLibraryW`/`FreeLibrary` without loading the shim. `benchmark hook` loads the finalized `SteamShim.dll` from beside the built HookBench executable, calls `SteamShim_Attach` (falling back to pinned ordinal 50) and measures the same calls through the installed hooks. Each run prints three `ROUND` lines with nanoseconds per call; interleave separate `ref` and `hook` runs on the same machine. Copy the finalized shim beside `artifacts/bin/HookBench/<Configuration>/net11.0/HookBench.exe` for hook mode. Neither mode is part of Verify.

`./tools/steam-tools.ps1 api-host <SteamShim.dll> <steam_api64.dll> [cwd] [facepunch] [appid]` loads the chosen shim, attaches it, loads the game's `steam_api` module and calls `SteamAPI_InitFlat`, printing the failure reason (or falling back to `SteamAPI_Init` when the export is absent). With no arguments it reads `SH_DLL`, `SH_API`, `SH_CWD` and `SH_APPID`; `SH_LOG` appends console output to a file, and `SH_NO_ATTACH` skips the explicit attach to test the module-initializer bootstrap.

## Dependencies

PowerShell 7 and Python 3.10 or later on `PATH` are required for the Python tools. Only the optional [partner SDK login](#partner-sdk-archives) requires Playwright. The .NET projects use the SDK selected by [global.json](../global.json). ContractVerifier is built by the full pipeline. HookBench and SteamApiHost build on demand through `dotnet run`. The MSVC and Windows SDK toolchain and NativeAOT prerequisites are listed under [build dependencies](../build/README.md#dependencies).

## Build and test

`tests/SteamShim.Native.Tests/partner_sdk_checks.py` covers partner inventory parsing, interactive login (download, refresh and sync), cookie selection, sync/hash pinning, retired-pin retention and explicit `--prune`, ZIP verification and safe extraction. Full verification, [test.ps1](../test.ps1), runs `tests/Check-Build.ps1` (which includes `tools/internal/pe_finalizer_checks.py`), the ContractVerifier self-test and comparison, the evidence checks `catalog_import_checks.py`, `struct_layout_checks.py`, `snapshot_register_checks.py`, `generator_evidence_checks.py`, `flat_registry_checks.py` and `partner_sdk_checks.py`, and the independent `verify_pe.py` and `verify_overlay_exports.py` checks. `pwsh -File tests/Check-Build.ps1` and `pwsh -File tests/Check-ContractVerifier.ps1` run the build-script and verifier checks on their own; `./test.ps1 -Contract` selects only the ContractVerifier check. The [tests guide](../tests/README.md) owns the suite map and CI details.

## Related documentation

- [Build pipeline](../build/README.md) - stages, outputs, import, release and verification order.
- [Tests guide](../tests/README.md) - runners, suite coverage, contracts and CI.
- [Native guide](../src/SteamShim.Native/README.md) - runtime behavior and the generated ABI adapters.
- [Overlay guide](../src/SteamShim.Overlay/README.md) - the overlay host and its ordinal ABI.
- [Demo guide](../src/SteamShim.Demo/README.md) - Solar Run packages and package tests.
- [Solution README](../README.md) - quick start and runtime overview.
