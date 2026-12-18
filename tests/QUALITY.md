# Tests for Windows x64

## Choosing a test run

Run these commands from the repository root in PowerShell 7.

| Command | Coverage |
| --- | --- |
| `./tests/Check-Offline.ps1 -NoRestore` | Check the storage example, Core, demo, both desktop suites, desktop staging and package assembly with temporary text files. Restore dependencies first or omit `-NoRestore`. |
| `./tests/Check-Offline.ps1 -NoRestore -CheckX86` | Also build and run self-contained x86 versions of Core and Shell plus the Native x86 runtime suite. All must report X86 and pass. |
| `./tests/Check-ManagedX86.ps1` | Restore locked dependencies and run the managed x86 Core, Shell and Native suites. The x64 SDK builds the test hosts with the x86 runtime included. |
| `dotnet test tests/SteamShim.Demo.Tests -c Release` | Test the standalone demo offline. See the [demo instructions](../src/SteamShim.Demo/README.md#automated-tests) for NativeAOT and live overlay checks. |
| `pwsh -File tests/Check-Shim.ps1` | Live x64/x86 checks of the published demo through `SteamShim.Loader.exe` plus the explicit Core/Native checks, including all nine Core interface groups, the AppTicket ownership-ticket path and the AppTicket-disabled pass-through scenario. Needs the `Build` and `Demo` artifacts and a running, signed-in Steam client; see the [demo instructions](../src/SteamShim.Demo/README.md). |
| `pwsh -File tests/Check-Stealth.ps1` | Live stealth checks of the published demo in normal mode with the demo's anti-injection, anti-tamper and anti-debug protection active: every injection method on x64/x86, cloaking on/off, overlay, bootstrap, verify, no-wait, parent spoofing, an INI-only start, and the functional `--shim-test`/`--attach`/watch paths. Same Steam and artifact requirements. |
| `./build-release.ps1 Test -Quick` | Launcher and Shell tests plus cleanup of temporary publish folders. No published EXEs or live services required. Add `-NoRestore` after restoring dependencies. |
| `dotnet test tests/Desktop.slnf -c Release` | Both MSTest projects in one build. Use `--filter Name=CheckParallelIniSaves` to select an individual case. |
| `./tests/Check-Desktop.ps1` | The quick checks, performance checks and isolated window tests. Each application must accept its own build ID and reject the other build configuration. Publish both desktop applications first. |
| `./build-release.ps1 Test` | Full verification, including code generation, formatting, build scripts and API checks. This can change source files. |

[Desktop.slnf](Desktop.slnf) selects the two desktop suites from [Quality.slnx](Quality.slnx). A single test invocation builds their shared dependencies once. The quick task leaves the source tree and release folder alone.

## Test projects

Run `dotnet build tests/Quality.slnx -c Release` from the repository root to build the test projects, both desktop applications, their dependencies, the loader fixtures and ContractVerifier. The solution uses the same component names as `src/`. Demo, Launcher, Shell and Overlay expose MSTest cases to `dotnet test`.

| Directory | Coverage | Runner |
| --- | --- | --- |
| `SteamShim.Core.Tests` | Managed behavior, storage and persistence | Console |
| `SteamShim.Demo.Tests` | Flight, licenses, command line, reports and package checks | MSTest, console and PowerShell |
| `SteamShim.Launcher.Tests` | Library, profile integration, artwork and launcher smoke tests | MSTest and console |
| `SteamShim.Loader.Tests` | Loader fixtures | PowerShell |
| `SteamShim.Native.Tests` | Native interfaces and protocol checks | Console and native fixtures |
| `SteamShim.Native.X86.Tests` | Generated Thiscall adapters and stack-arity variants in a 32-bit process | Console (win-x86) |
| `SteamShim.Overlay.Tests` | Overlay lifecycle and rendering | MSTest, console and native fixtures |
| `SteamShim.Shell.Tests` | Shared editor, profiles, store search and persistence | MSTest and console |

Core and Native import [ConsoleTests.props](Shared/ConsoleTests.props) and use the same ConsoleChecks library in separate processes. Reference snapshots live in `Shared/Contracts`.

Demo, Launcher, Shell and Overlay use [MSTest.props](Shared/MSTest.props) for the test SDK and adapter. [TestFramework.props](Shared/TestFramework.props) pins the framework version used by MSTest and the shared console runner. Demo, Launcher and Shell reference TestRunner. [DesktopTests.props](Shared/DesktopTests.props) also references DesktopDoubles for the dialog and store substitutes. Each shared source file is compiled by a single project.

After changing package versions, update the affected lock files, including the runner's. Run `dotnet restore tests/Offline.slnf --locked-mode` to verify the offline dependencies. Test results default to `artifacts/managed/TestResults/<project>`.

## Scope of the offline checks

The [Windows workflow](../.github/workflows/offline.yml) uses this script on pushes, pull requests and manual runs in GitHub Actions. It restores [Offline.slnf](Offline.slnf) in locked mode. The script builds the x64 test graph once, then runs the Core console checks and MSTest with `--no-build`. Separate steps run the overlay tests with test doubles, the ContractVerifier self-test and CSharpier. The workflow has read-only repository access. It does not publish any files.

The offline script runs on Windows x64 with the SDK selected by [global.json](../global.json). It stops at a failed check and needs no published desktop applications. It leaves out native integration, the loader, live games and release publishing. The package checks use substitute input files. CI requires `-CheckX86` for managed Core, Shell and Native x86 tests. The local offline command also accepts that switch. It reuses the already built shared libraries and builds three x86 test hosts, each with its own runtime. Launcher targets win-x64; Demo ships and verifies NativeAOT packages for win-x64 and win-x86.

Core covers both transfer completion orders, polling and cancellation across a full handle range, and failed inventory writes followed by retries. Two storage instances compete for the last free megabyte. A separate copy of the Core test host measures the remaining quota while a flushed stream is still open. An over-quota first chunk and an empty stream leave an existing save intact. Statistics with ambiguous entries remain readable and require repair and a reload before they can be stored again. The editor tests compare the same INI text through both data models. They also check that clearing a storage override restores the per-user default. Further cases cover a failed encoding transition and reopening edited Windows-1252 files.

Storage tests remove a save folder, block it or its parent with a regular file, and retry after repair. A concurrent reader checks that a staged file stays out of the directory listing. The statistics tests keep a save conflict visible across conditional saves and verify that the other file stays untouched. Simulated dialogs cover reloading the same profile, switching profiles, typing a path during selection, editing a draft during confirmation and failures while reporting errors.

The native API has separate limitations. The inventory result ID check does not verify the expected account. Property update handles created by the native API have no complete update lifecycle. A successful local property test does not establish native support for either operation. The x86 layout checks cover the structures named in the fixture only.

## Library and editor checks

Run `dotnet test tests/SteamShim.Shell.Tests -c Release` or `dotnet test tests/SteamShim.Launcher.Tests -c Release` for one suite. The console entry points run the same isolated tests when called without arguments. [IsolatedTests.cs](Shared/IsolatedTests.cs) discovers parameterless `[TestMethod]` methods and provides a new directory for each case. The console runner reports each failed test by name, finishes the other cases and exits with code 1 if any failed. Add tests to the matching `*Checks.cs` file.

The desktop suites use temporary directories, synthetic documents and a simulated dialog service. They cover concurrent edits, recovery of missing or damaged JSON, backup changes during confirmation, unknown fields, folder aliases, metadata, ownership checks, INI encoding, validation, change notifications and decisions before closing or switching documents. Store tests use local responses for product types, duplicate IDs and errors. The isolated tests do not open real windows, launch a game or access the normal user library.

The catalog regression test replaces and clears 2,500 entries, reopens the file and checks the order, unrelated sections, comments, line endings and encoding. The concurrent save tests wait for both writers to be ready and check that exactly one edit survives a competing save, file creation or rename.

[LibraryRecoveryChecks.cs](SteamShim.Launcher.Tests/LibraryRecoveryChecks.cs) exercises interrupted imports and exports, missing or changed backups, competing library writes and changes during confirmation. On Windows, the Core checks deny read access to a disposable welcome marker while allowing writes. The test restores the original file permissions in a finally block.

The game information cache tests cover truncated and oversized files, malformed tags, canceled refreshes, recovery after a successful refresh and memory reuse when the cache directory is unavailable.

Local persistence tests use temporary folders for parallel file operations, partial reads, failed writes and retries. They also compare normalized UTF-8 output byte for byte and verify that conditional saves leave unchanged documents intact.

The offline catalog tests cover UTF-8, UTF-16 and UTF-32 caches, size limits, incomplete loads and duplicate names. A simulated HTTP service checks search limits, malformed records, interrupted name lookups and cancellation. These tests run without a network connection.

The library round trip and `--seed` in SteamShim.Launcher.Tests use disposable libraries. Other SteamShim.Launcher.Tests operations can access real game folders. A game may remain open after a live test.

## API snapshots

The `Test` task runs [ContractVerifier](../tools/README.md#api-snapshots) in read-only mode against `tests/Shared/Contracts`. Run `pwsh -File tests/Check-ContractVerifier.ps1` to test its command line, comparisons and file updates independently. The checks use disposable snapshots and sample assemblies with distinct defaults for `null`, `""` and `"null"`.

## Local data and callback checks

The offline core tests exercise filtered workshop queries, metadata, callback order,
full handle pools, quota boundaries and unreadable save files. A separate Shell test
opens an INI, saves a profile edit and reloads the result through Core.
The launcher tests use placeholder files to check rollback and file fingerprints.

The C++ fixture `SteamShim.Native.Tests/callback_layout.cpp` uses the SDK headers
directly. Compile it with MSVC in both x64 and x86 developer environments using
`cl /nologo /std:c++17 /Zs /I"<SDK>\public\steam" tests\SteamShim.Native.Tests\callback_layout.cpp`.
The assertions target UGC021. No client, linker or game is required.
`CSteamID` has its own one-byte packing, also inside Windows callbacks.

## Build scripts

Run `pwsh -File tests/Check-Build.ps1` to check the entry point, argument handling, desktop publish count, ZIP output and replacement of a previous release. It also checks that `-Clean` restores the caller's environment on success and failure and that `-Strict` preserves the old release when a requested component is missing. The checks run in a temporary directory with text fixtures and leave the working release folder alone. The same script verifies that `Import` forwards the SDK directory, label, configuration and dry-run switches, and restores the metadata and snapshot cache when a later import stage fails.

## Desktop applications

The desktop check includes `pwsh -File tests/Check-DesktopStages.ps1`. Run this command alone to test publish cleanup without building either application. It creates isolated folders, keeps an active build open, simulates a terminated publisher and checks that cleanup preserves unmarked folders and invalid markers.

Publish both independent desktop executables with `pwsh -File build-release.ps1 Desktop`. Each staged file must pass the isolated window check and match its source fingerprint before it replaces an earlier release. The hidden tests try to shrink each window to 400 × 300 logical units. They check the icons and minimum sizes of Launcher (880 × 580) and Configurator (880 × 600), adjusted for small displays. Launcher opens a temporary INI through **Open profile** and checks the same six tabs as the standalone editor. The Configurator test also covers validation, the reset button, duplicate IDs and section markers.

The data suite uses a local HTTP test double for the artwork cache. It verifies offline reuse across restarts, explicit refresh, failed replacements, eviction limits and preservation of unrelated files. Local profile tests cover relinking, a replacement interrupted before the new file exists, damaged journals and concurrent rename attempts.

Run `pwsh -File tests/Check-Desktop.ps1` from the repository root on Windows x64. This runs the Launcher and Shell tests and checks both published [desktop applications](../src/SteamShim.Shell/README.md) in isolated directories. The GUI checks inspect the title bar and window limits. They use a temporary library and a blank editor. The launcher check searches an unselected standalone game, edits its temporary INI externally, changes and clears the query, and verifies that the library bytes stay unchanged. These checks do not exercise live store lookups.

The script compares the executable's embedded build ID against the current sources, package declarations, SDK version and selected application. A second launcher process uses an isolated instance name and signals the first. The check fails if a second window opens or the first process misses the activation request.

The data tests cover external edits to the library and a standalone INI that preserve both file length and last write time. The launcher window check exercises such an INI edit and a damaged section header. The editor window check covers per-interface resets and restoring one edited DLC row.

Additional cases cover rapid writes, unknown profile modes, resetting the last supported value in a game folder, relative Explorer targets and implicit save extensions. Cache trimming tests preserve unmarked and externally replaced images. The isolated window checks verify **Clear all** after switching documents, selection after an empty search, pinning and unpinning, sorting, and clearing a query with **In library** selected. They also combine **Favorites only** with a search and a location, remove the location independently and check that **Clear filters** keeps the chosen sort order. Shortcut tests use a temporary folder and leave the user's desktop untouched; they verify that shortcuts target the launcher with the game ID and icon, that artwork, executable and cover icons follow the library tile order, and that an open launcher receives the request.

The desktop tests also simulate ambiguous section headers, an invalid folder alongside healthy entries, a library replacement while loading, an image arriving during a download and an unavailable artwork metadata directory. The hidden launcher window re-adds externally removed folders via both entry points and verifies that monitoring resumes after a pending move is resolved.

Run `dotnet run -c Release --project tests/SteamShim.Launcher.Tests -- --benchmark` for the performance checks alone. Each case warms up before collecting eleven samples. Median allocation limits catch regressions in refresh, cached lookups, UTF-8 output and filtering. A lookup of the first folder must stay below a quarter of the full refresh time on the same machine. Use `-SkipBenchmarks` for a quick desktop check or `-CheckPackages` to query configured package sources for updates.

## Offline verification

Run from the project root with the .NET SDK pinned in global.json. The tests use [MSTest's data-driven test run](https://learn.microsoft.com/en-us/dotnet/core/testing/unit-testing-mstest-writing-tests-data-driven).

~~~powershell
dotnet test tests/Quality.slnx -c Release
~~~

The overlay console runner and MSTest wrapper share the same 126 scenarios (56 direct cases and 70 combinations). Build-Overlay derives this count from the runner instead of hard-coding it. Count the collection once. The connection, standby and offline cases use test doubles.

The path checks cover invalid Windows characters and overly long registry paths. Faulty entries must not trigger file accesses and must not mask a valid installation in the other registry view. Normal long paths, Unicode and normalized paths remain covered.


## Build and measurements

Use PowerShell 7.2 or newer. The native build requires MSVC x64 and the Windows SDK. The build adopts the environment of the Developer PowerShell or uses a local toolchain via the optional parameter -PortableToolchainRoot. On the first Vulkan build, three headers pinned by SHA-256 from [Vulkan-Headers 1.2.198](https://github.com/KhronosGroup/Vulkan-Headers/tree/v1.2.198/include/vulkan) are cached.

~~~powershell
./tests/SteamShim.Overlay.Tests/Build-Overlay.ps1 -OfflineOnly
./tests/SteamShim.Overlay.Tests/Build-Overlay.ps1 -CheckFormatting -WithVulkan
~~~

The regular release DLL contains no paths to debug symbols. For local debugging, -WithSymbols produces a separate build with symbols. The formatting check reads the sources. The standalone build skips the rewriting and generation of project sources.

The reports under artifacts/overlay/reports contain the test log, the file checksum and a short benchmark. The latter measures seven runs of 100,000 status queries each on a test double. The timings include the warm-up phase of 2,048 calls per run. The allocation measurement starts after it.

## Verifying new SDK files

The graphics test runs in the isolated Steamworks sample and requires a signed-in Steam client with the overlay enabled. The SDK folder holds the original files in separate subfolders. The unpacked directory SDK from the local verification archive is suitable as the source. The test checks the Valve signature and the product before every SDK run. The installation remains unchanged.

~~~powershell
./tests/SteamShim.Overlay.Tests/Test-SteamSdk.ps1 -SdkDirectory ./SDK -Graphics D3D9,D3D10,D3D11,D3D12,OpenGL,Vulkan
~~~

A separate test process starts for each combination. On a failure the series continues. After the last case the script reports a failure if a result is still pending or has failed. -AllowFailures returns the results without a concluding exception in that case. The time limit defaults to 20 seconds per process. -Adapter selects a device-dependent index. The numbering can differ between the graphics interfaces. OpenGL uses the system selection.

The HTML and JSON reports name the actually reported device and the status per combination. "Passed" means that at least three frames were presented and Steamworks [reported the overlay as active](https://partner.steamgames.com/doc/features/overlay). A visual inspection of the menu and an in-game test are separate checks.

Additional test environments include Windows 11 x64, Windows on ARM64 with x64 emulation, AMD graphics and the beta client. Reports from another machine can be stored separately via -ReportDirectory. A missing adapter counts as unavailable. This package changes no system settings and switches no Steam channel.
