# Development tools

Use [steam.ps1](../steam.ps1) for routine work. The [build guide](../README.md#build) lists the commands. No separate tools build is required.

All low-level tools are started through [steam-tools.ps1](steam-tools.ps1). The
Python implementations and shared modules live in `internal/`; the manual .NET
projects keep their own folders.

| Command | Purpose | Implementation | Used by |
| --- | --- | --- | --- |
| `contract-verifier` | Compare the public .NET APIs with the saved JSON snapshots | [ContractVerifier](ContractVerifier/) | Test |
| `generate` | Generate C# sources from project metadata | `internal/generate.py`, `internal/generate_legacy.py` | Generate, Test |
| `finalize-pe` | Post-process the Windows build output | `internal/finalize_pe.py` | Build, Release, Test |
| `finalize-overlay` | Make Overlay export names ordinal-only | `internal/finalize_overlay.py` | Build, Release, Test |
| `flat-registry` | Standalone metadata utility | `internal/generate_flat_registry.py` | Generate, manual only |
| `abi-history` | Derive ABI and struct-layout evidence from archived SDK headers | `internal/derive_abi_history.py` | Import, manual only |
| `import-catalog` | Import new interface versions from SDK headers into generated catalog data | `internal/import_catalog.py` | Import, manual only |
| `register-snapshot` | Persist a local SDK snapshot in `sdk-sources.json` and the header cache | `internal/register_snapshot.py` | Import, manual only |
| — | Shared PE-image, signature, header, manifest/cache and catalog evidence modules | `internal/pe_image.py`, `internal/steam_abi.py`, `internal/steam_sdk.py`, `internal/steam_catalog.py`, `internal/steam_sources.py` | Finalizers, generator, verifiers, manual tools |
| `benchmark` | Performance measurements | [HookBench](HookBench/) | Manual only |
| `api-host` | Diagnostic host | [SteamApiHost](SteamApiHost/) | Manual only |

Run `./tools/steam-tools.ps1 help` for the command list. The two manual .NET
projects stay outside the normal solution build. All three .NET tools inherit
the framework and compiler defaults from [Directory.Build.props](../Directory.Build.props).

## API snapshots

The reference files are [api-core.json](../tests/Shared/Contracts/api-core.json) and [api-native.json](../tests/Shared/Contracts/api-native.json). The protocol snapshot in the same directory has a separate check.

- `Test` passes `--verify` explicitly. A difference reports the first affected type or member and returns exit code 1. Object property order and whitespace do not affect comparisons. Array order matters.
- `--capture` updates the two API files after both assemblies have been read. It reports how many files changed. Review the diff before committing an intentional API change.
- With no flag, the original three-argument command still honors `STEAMSHIM_CAPTURE_CONTRACTS=1`. Explicit flags take precedence. Invalid command lines return exit code 2.

Run `./tools/steam-tools.ps1 contract-verifier --help` for the argument order. Run `pwsh -File tests/Check-ContractVerifier.ps1` to test the verifier in a temporary directory without building the rest of the solution.

## ABI history

[derive_abi_history.py](internal/derive_abi_history.py) parses the public interface
headers and the layout-bearing public headers of the SDK snapshots listed in
[sdk-sources.json](../build/metadata/sdk-sources.json) and writes
[abi-history.json](../build/metadata/abi-history.json). The manifest tracks the
ten interface headers plus `steam_api_common.h`, `steamclientpublic.h`,
`steamnetworkingtypes.h` and `steamtypes.h`, so the history includes
`CSteamID`, `CGameID` and `SteamNetworkingIdentity` as well as the callback
and result structs declared by interface headers. Each snapshot also records
its own header names, every `isteam*.h` found in the snapshot directory is
parsed in addition to the manifest headers, and each header's parsed UTF-8
text SHA-256 is stored in the manifest.

Schema `steamshim.abi-history/2` records the method signatures of every
interface version, a declaration-level layout fingerprint for the
structs/classes referenced by catalog adapters, and per-method signature and
layout lower bounds. A layout fingerprint contains the ordered data members,
resolved array bounds, the active `#pragma pack` value and the recursive
layout hashes of referenced declared types. Both preprocessor branches of a
declaration are retained ( conservative ), so this is declaration evidence,
not a compiled `sizeof`/`offsetof` measurement.
[struct-targets.json](../build/metadata/struct-targets.json) names the
methods whose handlers read or write a pointer-passed layout; by-value layout
references are detected from the method signature automatically.
The generator and `abi-history --download-only` bind the recorded
`structEvidence.manualTargets`/`tracked` lists and every method's
`structDependencies[*].manual`/`layoutSensitive` flags to the current targets
and catalog classification; a missing, extra or changed target stops with the
rerun command for `abi-history`.
The generator merges each archive-derived lower bound with the curated gate
data in [abi-overrides.json](../build/metadata/abi-overrides.json) using
`max()`: imported header evidence can tighten a gate, but it cannot weaken a
curated gate. Direct forwarders remain ungated because they use the generic
pass-through thunk.
Moving the curated gates into data keeps evidence out of the handler code in
`generate.py`. The evidence tools use `steam_abi.py`, `steam_sdk.py`,
`steam_catalog.py` and `steam_sources.py`; they never import the generator.
Layout fingerprints retain function-pointer members, brace-initialized members
and nested aggregates; only inline method bodies and method declarations are
excluded.

The `steam.ps1 import` command runs the whole chain ( see below ). For background use,
`./tools/steam-tools.ps1 abi-history --download` fetches the listed header
files into the local artifacts cache, writes each file through a temporary
sibling and verifies the manifest hash before replacing anything. Local
manifest entries (`"local": true`, without a commit) are skipped by
`--download` and read from the same cache; their history sources record
`"local": true` and no commit. A cache directory carries a
provenance record with its label, commit and header hashes; reuse is refused
when the manifest hash, commit or provenance record differs, and a missing
required header or download `404` is an error. Different copies of the same
header under one snapshot directory are rejected instead of choosing one.
`./tools/steam-tools.ps1 abi-history --download-only` verifies existing
evidence without writing history; `build/Verify.ps1` runs it before the tool
checks so the archive slot validation is always available. It first binds the
history output's `sources` to the manifest: every snapshot must have one
source with the same label, commit (archive) or `"local": true` without a
commit (local snapshot), the same per-header SHA-256 map and no missing or
additional headers, in manifest order. A mismatch fails with the command that
reruns the derive step. Explicitly marked one-off sources are accepted in
addition to the manifest snapshots; their recorded label and header hashes must
match their `fingerprint`, and they may not use a manifest label. The pass
also binds the layout evidence to `struct-targets.json` and the catalog
classification. It then fetches and verifies the manifest
snapshot headers. Archive snapshots must be present and are verified. A local
snapshot cache is verified when its cache directory exists and is skipped only
when that directory is absent, so a fresh checkout with local manifest entries
still verifies while a present cache is checked like archive evidence.
`--download` keeps requiring the local cache because it derives that
snapshot's evidence.
[register_snapshot.py](internal/register_snapshot.py) validates every tracked SDK header,
copies it to `artifacts/sdk-headers/<label>` and appends or replaces the local
entry in `sdk-sources.json`. Every discovered `isteam*.h` is copied and
recorded alongside the tracked headers. Discovered names are validated before
they can reach the manifest or the cache, so a stray backup file such as
`isteamuser copy.h` or `isteam..h` is rejected. The manifest-level `headers`
list is a fixed baseline and is never extended by a registration; every
snapshot records its own header and hash lists, so snapshots with different
header inventories can coexist. A full registration requires every baseline
header; pass `--partial` to record only the baseline headers present in the
SDK. The cache is written to a staging directory and swapped into place
atomically, and the manifest is replaced atomically; a failure preserves the
previous snapshot and manifest. No local path is recorded.
For an archive, pass
`--headers-root <directory>` with one subdirectory per SDK label containing
the public headers. Labels listed in `sdk-sources.json` keep the full manifest
binding; labels that are not listed are rejected unless
`--allow-unregistered-sources` is also passed. For a one-off local snapshot
that should not be persisted, pass `--snapshot <label>=<directory>` together
with `--allow-unregistered-sources` to the history tool; without that opt-in
the tool rejects the one-off snapshot and points at `register-snapshot`. Such
a snapshot uses the baseline headers present in the directory plus every
discovered `isteam*.h`, so a directory with only the headers relevant to one
interface works as a partial snapshot.

An opt-in one-off source is recorded in the history with `"oneOff": true`,
`"local": true` and a SHA-256 `fingerprint` over its label and per-header
hashes. The generator and `--download-only` accept one-off sources only when
that marker and the matching fingerprint are present; changing the recorded
headers or dropping the marker makes the history stale. A one-off source may
not use a label that exists in `sdk-sources.json`; manifest snapshots keep the
full label, commit, header-hash and order binding. Use `register-snapshot` to
persist a snapshot instead of keeping it one-off.

The generator validates the history file's schema, binds every manifest-backed
history source to a current `sdk-sources.json` snapshot (label, commit or
local entry without a commit, per-file header hashes and source order), accepts
explicitly marked one-off sources as described above, binds
`structEvidence.manualTargets`/`tracked` and every method's
`structDependencies[*].manual`/`layoutSensitive` flags to the current
`struct-targets.json` and catalog classification, and checks its ABI-stability
and tolerance flags against the catalog signatures on every generation. Stale
or incomplete header or layout evidence stops generation with the rerun
command for `abi-history`; changed struct targets and one-off sources require
a fresh derive run (`--download` for manifest snapshots, or the same
`--snapshot`/`--headers-root` arguments with `--allow-unregistered-sources` for
one-off evidence).

## PE finalization

`finalize-pe` hides the shim contract and NativeAOT marker export names and
pins their ordinals. `finalize-overlay` accepts
`--configuration Debug|Release`: Debug NativeAOT images also export
`DotNetRuntimeContractDescriptor`, which the finalizer removes before the
image becomes ordinal-only; Release images must not contain that marker.
`build/Verify.ps1` and `build/Publish-Distribution.ps1` pass the selected
configuration to the overlay finalizer and to the independent PE check
(`tests/SteamShim.Native.Tests/verify_pe.py --configuration`). The marker
absence rule applies to Release only. `tools/internal/pe_finalizer_checks.py`
exercises the overlay finalizer with synthetic Release and Debug images and
is run by `tests/Check-Build.ps1`.

## Automatic catalog import

New interface versions come from SDK headers, not hand-edited tables:

```powershell
./steam.ps1 import -SdkDirectory <new-sdk-directory> -Label <snapshot>
```

`Import` validates the SDK directory, runs `register_snapshot.py --dry-run`,
runs `import_catalog.py`, persists the local headers with
`register_snapshot.py`, derives the history with `--download` and then runs
`Verify.ps1`. Add `-SkipTest` to regenerate and format without the full test
pipeline, or `-DryRun` to inspect and validate the import without writing
anything. Before the first write it records the previous `imported-methods.json`,
`abi-history.json`, `sdk-sources.json` and snapshot cache; if any step fails,
those files and the cache are restored and the error is rethrown. The
generated `src/SteamShim.Native/Generated` sources and the generation
fingerprint cache are restored as well, so a failure after generation or
verification cannot leave the rejected import's generated tables behind. The same
steps can be run by hand:

```powershell
./tools/steam-tools.ps1 import-catalog --sdk <new-sdk-directory> --label <snapshot>
./tools/steam-tools.ps1 register-snapshot --sdk <new-sdk-directory> --label <snapshot>
./tools/steam-tools.ps1 abi-history --download
pwsh -File build/Generate.ps1
```

The local snapshot is recorded in `sdk-sources.json` and its headers are
copied to `artifacts/sdk-headers/<snapshot>`; later history runs include it
automatically, without `--snapshot`. The cache is not versioned, so on another
checkout provide the SDK and rerun `Import` ( or copy that cache directory
with its provenance record ) when regenerating the history. The checked-in
history contains the header hashes and evidence, so normal builds do not need
the SDK again; `build/Verify.ps1` downloads the archive headers into the cache
before running the evidence checks.

- Vtable slots are derived from the header declaration order, with MSVC's
  reverse ordering of same-name overloads, placing each overload group at the
  first declaration of that name even when other methods intervene. The test
  suite validates that rule against every method in the curated catalog
  (465/465); a missing archive header cache fails the check with the command
  that restores it.
- Methods whose normalized C++ signature exactly matches a curated handler
  reuse that handler. The key includes the family, method name, return type
  and parameter types, so overloads such as `GetStat(float*)` and
  `GetStat(int32*)` cannot inherit each other's semantics. Methods without an
  exact handler become direct forwarders. An unknown method never picks up a
  handler merely because its name or family looks familiar.
- New versions are written to the generated, untracked
  `build/metadata/imported-methods.json`, never into the audited base catalog.
  Re-importing a label replaces that label's old
  entries. Retracted imports and their generated tables are removed on the
  next generation.
- New interface families are recorded as observations but are not imported
  into the static catalog by default, because the runtime already forwards
  unknown families safely. Pass `--include-new-families` to opt in; their
  methods are direct forwarders until audited.
- The generator refuses to emit an imported interface before
  `derive_abi_history.py` has produced matching evidence for it. This keeps
  the import -> evidence -> generate order explicit.
- New methods of an interface version that is already curated (same version
  string) are not added to the static catalog; they are still discovered by
  the runtime and shown in the compatibility report.

Evidence flags in `abi-history.json` stay conservative for old ABI layouts.
Runtime tolerance for newer versions is a separate policy documented below.

## ABI tolerance

- On x64, adapted forwarders use the fixed-arity tolerant stubs
  (`TolerantInterfaces.g.cs`). `recovered_local` stubs are mounted for newer
  versions without an anchor proof when their return type and arguments are
  not floating point; pointer arguments (`nint`) are included. Float/double
  locals remain proof-gated.
- On x86 thiscall callees pop their own arguments, so a fixed catalog stub
  cannot safely be handed a newer method that added tail arguments. The live
  registry reads the stack-argument word count from the game's flat thunk
  (`RuntimeSlotRegistry.ReadThunkArgumentSlots32`). For audited pointer/scalar
  shapes, `X86TolerantInterfaces.g.cs` then supplies variants with 1-8 extra
  raw `nint` stack words, preserving the tail in the original call and in the
  wrapper epilogue. Float/double signatures, register saves *after* argument
  preparation has started, and non-flat methods without readable argument
  evidence stay on the anchor-proof path. Register saves before the first
  argument push, and a compiler-reserved tail block after pushes ( the
  `TrackAppUsageEvent` shape ), are decoded and covered by
  `tests/Check-NativeX86.ps1` in a real 32-bit process.
- This stack-shape evidence is about stack and register layout, not struct
  layouts. Struct-layout changes are covered separately by the
  declaration-level `structLayouts` evidence in `abi-history.json` ( schema
  `/2` ); curated RVA/layout gates remain the authority for handler-accessed
  pointer layouts listed in `struct-targets.json` and for declarations not
  present in the archive.
- **Strict mode is opt-in**: set `SHIM_STRICT_ABI=1` to refuse adapter
  mounting for any interface version above the family's generated
  `GetAbiEvidenceUpperBound` ( highest version in header/catalog evidence ).
  The pass-through table still serves the game, so this is a conservative
  policy rather than a compatibility failure. The default stays optimistic
  for unknown newer versions. The generated bounds are also written to
  `artifacts/reports/generation/abi-gates.json` and surfaced as
  `abiEvidenceUpperBound` in the compatibility report.
