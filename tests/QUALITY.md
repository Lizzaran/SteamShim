# Tests for Windows x64

The small solution in this directory contains the standalone overlay component, the two developer tools and their test projects. It needs neither the game nor a running Steam session for the offline tests. The normal verification run starts no background process.

## Offline verification

Run from the project root with the .NET SDK pinned in global.json. The tests use [MSTest's data-driven test run](https://learn.microsoft.com/en-us/dotnet/core/testing/unit-testing-mstest-writing-tests-data-driven).

~~~powershell
dotnet test tests/Quality.slnx -c Release
~~~

The test explorer shows 104 overlay scenarios and 16 tool tests individually. The connection, standby and offline cases use test doubles. The file tests create isolated temporary working directories.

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
