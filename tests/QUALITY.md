# Tests for Windows x64

The quality solution includes DataChecks, the overlay tests, loader fixtures and ContractVerifier.

## Library and editor checks

Run `dotnet test tests/DataChecks/DataChecks.csproj -c Release` from the repository root for individual test cases. The console entry point `dotnet run --project tests/DataChecks/DataChecks.csproj -c Release` counts assertions in the same cases. Count the suite once. The project is included in both solutions and the managed checks in `build/Build.ps1`.

The suite uses temporary directories, synthetic documents and a simulated dialog service. It covers concurrent edits, recovery of missing or damaged JSON, backup changes during confirmation, unknown fields, folder aliases, metadata, ownership checks, INI encoding, validation, change notifications and decisions before closing or switching documents. Store tests use local responses for product types, duplicate IDs and errors. The suite does not open real windows, launch a game or access the normal user library.

The catalog regression test replaces and clears 2,500 entries, reopens the file and checks the order, unrelated sections, comments, line endings and encoding. The concurrent save tests open the same INI or `.gui.json` twice, start both saves together and verify that exactly one edit reaches disk.

Local persistence tests use temporary folders for parallel file operations, partial reads, failed writes and retries. They also compare normalized UTF-8 output byte for byte and verify that conditional saves leave unchanged documents intact.

The offline catalog tests cover UTF-8, UTF-16 and UTF-32 caches, size limits, incomplete loads and duplicate names. A simulated HTTP service checks search limits, malformed records, interrupted name lookups and cancellation. These tests run without a network connection.

The library round trip and `--seed` in LauncherSmoke now use disposable libraries. Other LauncherSmoke operations can still access real game folders. A game may remain open after a live test. The console checks in CoreChecks and SteamShim.Tests share source files and their totals overlap.

## Desktop applications

The desktop check includes `pwsh -File tests/Check-DesktopStages.ps1`. Run this command alone to test publish cleanup without building either application. It creates isolated folders, keeps an active build open, simulates a terminated publisher and checks that cleanup preserves unmarked folders and invalid markers.

Publish both independent desktop executables with `pwsh -File tools/DesktopUI/Publish.ps1`. Each staged file must pass the isolated window check and match its source fingerprint before it replaces an earlier release. The launcher check exercises mode filters and window placement on a simulated secondary display. The configurator checks validation, restoring defaults, duplicate IDs and section markers.

The data suite uses a local HTTP test double for the artwork cache. It verifies offline reuse across restarts, explicit refresh, failed replacements, eviction limits and preservation of unrelated files. Local profile tests cover relinking, a replacement interrupted before the new file exists, damaged journals and concurrent rename attempts.

Run `pwsh -File tests/Check-Desktop.ps1` from the repository root on Windows x64. This runs the data tests and checks both published [desktop applications](../tools/DesktopUI/README.md) in isolated directories. The GUI checks inspect the title bar and window limits. They use a temporary library and a blank editor. The launcher check searches an unselected standalone game, edits its temporary INI externally, changes and clears the query, and verifies that the library bytes stay unchanged. These checks do not exercise live store lookups.

The script compares the executable's embedded build ID against the current sources, package declarations, SDK version and selected application. A second launcher process uses an isolated instance name and signals the first. The check fails if a second window opens or the first process misses the activation request.

The data tests cover external edits to the library, a standalone INI and a legacy profile that preserve both file length and last write time. The launcher window check exercises such an INI edit and a damaged section header. The editor window check covers per-interface resets and restoring one edited DLC row.

Additional cases cover rapid writes, conflicting first saves of legacy profiles, occupied legacy IDs after a restore, unknown profile modes, resetting the last supported Standalone value, relative Explorer targets and implicit save extensions. Cache trimming tests preserve unmarked and externally replaced images. The isolated window checks verify **Clear all** after switching documents, selection after an empty search and clearing a query with **Managed** selected.

The desktop tests also simulate a busy legacy profile during relocation and export, ambiguous section headers, an invalid folder alongside healthy entries, a library replacement while loading, an image arriving during a download and an unavailable artwork metadata directory. The hidden launcher window re-adds externally removed folders via both entry points and verifies that monitoring resumes after a pending move is resolved.

Run `dotnet run -c Release --project tests/DataChecks -- --benchmark` for the performance checks alone. Each case warms up before collecting eleven samples. Median allocation limits catch regressions in refresh, cached lookups, UTF-8 output and filtering. A lookup of the first folder must stay below a quarter of the full refresh time on the same machine. Use `-SkipBenchmarks` for a quick desktop check or `-CheckPackages` to query configured package sources for updates.

## Offline verification

Run from the project root with the .NET SDK pinned in global.json. The tests use [MSTest's data-driven test run](https://learn.microsoft.com/en-us/dotnet/core/testing/unit-testing-mstest-writing-tests-data-driven).

~~~powershell
dotnet test tests/Quality.slnx -c Release
~~~

The overlay console runner and MSTest wrapper share the same 105 scenarios (35 direct cases and 70 combinations). Count the collection once. The connection, standby and offline cases use test doubles. The separate tool test project mentioned in earlier documentation is absent from Quality.slnx.

The path checks cover invalid Windows characters and overly long registry paths. Faulty entries must not trigger file accesses and must not mask a valid installation in the other registry view. Normal long paths, Unicode and normalized paths remain covered.


## Build and measurements

Use PowerShell 7.2 or newer. The native build requires MSVC x64 and the Windows SDK. The build adopts the environment of the Developer PowerShell or uses a local toolchain via the optional parameter -PortableToolchainRoot. On the first Vulkan build, three headers pinned by SHA-256 from [Vulkan-Headers 1.2.198](https://github.com/KhronosGroup/Vulkan-Headers/tree/v1.2.198/include/vulkan) are cached.

~~~powershell
./tests/SteamOverlayChecks/Build-Overlay.ps1 -OfflineOnly
./tests/SteamOverlayChecks/Build-Overlay.ps1 -CheckFormatting -WithVulkan
~~~

The regular release DLL contains no paths to debug symbols. For local debugging, -WithSymbols produces a separate build with symbols. The formatting check reads the sources. The standalone build skips the rewriting and generation of project sources.

The reports under artifacts/overlay/reports contain the test log, the file checksum and a short benchmark. The latter measures seven runs of 100,000 status queries each on a test double. The timings include the warm-up phase of 2,048 calls per run. The allocation measurement starts after it.

## Verifying new SDK files

The graphics test runs in the isolated Steamworks sample and requires a signed-in Steam client with the overlay enabled. The SDK folder holds the original files in separate subfolders. The unpacked directory SDK from the local verification archive is suitable as the source. The test checks the Valve signature and the product before every SDK run. The installation remains unchanged.

~~~powershell
./tests/SteamOverlayChecks/Test-SteamSdk.ps1 -SdkDirectory ./SDK -Graphics D3D9,D3D10,D3D11,D3D12,OpenGL,Vulkan
~~~

A separate test process starts for each combination. On a failure the series continues. After the last case the script reports a failure if a result is still pending or has failed. -AllowFailures returns the results without a concluding exception in that case. The time limit defaults to 20 seconds per process. -Adapter selects a device-dependent index. The numbering can differ between the graphics interfaces. OpenGL uses the system selection.

The HTML and JSON reports name the actually reported device and the status per combination. "Passed" means that at least three frames were presented and Steamworks [reported the overlay as active](https://partner.steamgames.com/doc/features/overlay). A visual inspection of the menu and an in-game test are separate checks.

Additional test environments include Windows 11 x64, Windows on ARM64 with x64 emulation, AMD graphics and the beta client. Reports from another machine can be stored separately via -ReportDirectory. A missing adapter counts as unavailable. This package changes no system settings and switches no Steam channel.
