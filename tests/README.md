# Tests

The test tree combines in-process .NET suites, PowerShell harnesses, native C/C++
fixtures and Python checks. It verifies the managed emulation layer, generated native
runtime, desktop applications, loader, overlay and the published demo without requiring
Steam for most runs. Only the live shim and overlay scenarios use a real signed-in Steam
client.

Run commands from the repository root in PowerShell 7. Build and test prerequisites are
listed in the [solution README](../README.md#build).

## Test architecture

The test projects mirror the components under `src/`. There are two reusable .NET test
styles:

- **Console checks** compile small executables. Core and Native use
  [ConsoleTests.props](Shared/ConsoleTests.props) with the shared
  [ConsoleChecks](Shared/Console/SteamShim.ConsoleChecks.csproj) library and
  [CoreTestSupport](Shared/CoreTestSupport.cs). Native.X86 is a separate plain console host
  built directly against Native. A non-zero exit code is a failure.
- **MSTest suites** import [MSTest.props](Shared/MSTest.props) or
  [DesktopTests.props](Shared/DesktopTests.props). They also expose a console entry point:
  Demo, Launcher and Shell run the same parameterless tests through
  [TestRunner](Shared/Runner/SteamShim.TestRunner.csproj) and
  [IsolatedTests.cs](Shared/IsolatedTests.cs), which gives each case a fresh temporary
  directory. Overlay uses its own scenario list and an MSTest wrapper over that list.
  `dotnet test` and the console entry point therefore exercise the same cases.

Shared projects supply the desktop dialog/store substitutes and console support. Shared
PowerShell helpers cover test configuration maps, x86 host launching and live-harness
setup. `Offline.slnf` selects the offline graph
(Core, Demo, Launcher and Shell); `Desktop.slnf` selects Launcher and Shell;
[Quality.slnx](Quality.slnx) builds the managed test projects and the main loader fixtures.
The Native.X86 host and the sleep fixture are outside that solution and are built by their
own harnesses.

## Suites

| Suite | What it covers | Runner and requirements |
|---|---|---|
| [SteamShim.Core.Tests](SteamShim.Core.Tests/SteamShim.Core.Tests.csproj) | Configuration, callbacks, storage, statistics, inventory, workshop and ticket logic. | Console; offline. |
| [SteamShim.Demo.Tests](SteamShim.Demo.Tests/SteamShim.Demo.Tests.csproj) | Flight, licensing, command line, reports, package integrity and exposure rules. | MSTest and console; offline. `Check-Publish.ps1` checks published packages and can run a live overlay check. |
| [SteamShim.Launcher.Tests](SteamShim.Launcher.Tests/SteamShim.Launcher.Tests.csproj) | Library operations, profiles, recovery, scanning, App ID suggestions, artwork, shortcuts, update approval, per-game file checks, package verification, repair and rollback. | MSTest and console, offline by default. Its manual smoke mode accepts local game folders. |
| [SteamShim.Loader.Tests](SteamShim.Loader.Tests/) | Loader options, INI precedence, injection paths, sibling delegation, debug/watch behavior and the elevated-run trust policy. | PowerShell harnesses; no Steam account. Needs MSVC to publish loader fixtures. |
| [SteamShim.Native.Tests](SteamShim.Native.Tests/SteamShim.Native.Tests.csproj) | Native interfaces, generated ABI, storage and inventory buffers, tickets, configuration, cloaking and protocol fixtures. | Console with C/Python fixtures; builds with the native project. |
| [SteamShim.Native.X86.Tests](SteamShim.Native.X86.Tests/SteamShim.Native.X86.Tests.csproj) | Generated x86 thiscall adapters and stack-arity variants in a real 32-bit process. | Console, `win-x86` host; build and run on an x64 Windows host. |
| [SteamShim.Overlay.Tests](SteamShim.Overlay.Tests/SteamShim.Overlay.Tests.csproj) | Installation discovery, client selection, session lifecycle, renderer startup and export ABI. | MSTest and console with test doubles; C checks and live SDK probes via `Build-Overlay.ps1` and `Test-SteamSdk.ps1`. |
| [SteamShim.Shell.Tests](SteamShim.Shell.Tests/SteamShim.Shell.Tests.csproj) | Shared editor, INI handling, profile persistence, store search and coordination. | MSTest and console; offline. |

The loader has two separate harnesses:

```powershell
# End-to-end injection scenarios; builds and publishes its own fixtures.
pwsh -File tests/SteamShim.Loader.Tests/run-loader-checks.ps1

# Deterministic CLI/INI/argument checks plus fixture launches; also reached by ./test.ps1 -Loader.
pwsh -File tests/SteamShim.Loader.Tests/run-loader-option-checks.ps1
```

Run individual managed suites with the normal tools when investigating a failure:

```powershell
dotnet test tests/SteamShim.Demo.Tests -c Release
dotnet test tests/Desktop.slnf -c Release
dotnet test tests/SteamShim.Overlay.Tests -c Release
dotnet run --project tests/SteamShim.Core.Tests -c Release
```

## Test modes

[test.ps1](../test.ps1) is the normal entry point. It accepts one mode switch at a time;
without one it runs the full [verification pipeline](../build/README.md#full-verification).
The script rejects options that are not valid for the selected mode. Each mode's
additional switches are listed after the coverage table.

| Run | Coverage |
|---|---|
| `./test.ps1` | Full pipeline: build-script checks, generation and formatting, evidence checks, solution build, managed suites, API snapshots, NativeAOT publish and finalization, native smoke/protocol/overlay checks, and the Native x86 runtime suite. Can modify generated sources. |
| `./test.ps1 -Quick` | Launcher and Shell suites plus desktop staging cleanup. No published applications or live services. |
| `./test.ps1 -Offline` | `Offline.slnf` suites, Core console checks and build/staging checks. Add `-CheckX86` to also run Core, Shell and Native x86. |
| `./test.ps1 -X86` | Managed x86 Core and Shell hosts plus the Native x86 suite. |
| `./test.ps1 -Loader` | `run-loader-option-checks.ps1`: deterministic CLI, INI and argument checks plus real fixture launches and injection checks; skips the larger `run-loader-checks.ps1` harness. |
| `./test.ps1 -Contract` | Standalone ContractVerifier command-line and snapshot tests. |
| `./test.ps1 -Live` | `Check-Shim.ps1`: published demo through the loader, explicit Core/Native checks and injection paths. Requires a signed-in Steam client. |
| `./test.ps1 -Stealth` | `Check-Stealth.ps1`: runtime protection, injection-method, cloak/overlay/startup and clean-versus-exposed audit scenarios. Requires the same artifacts and Steam. |

Mode-specific switches:

| Mode | Additional switches |
|---|---|
| Full | `-Configuration` (Debug or Release), `-SkipNativeSmoke` |
| Quick | `-Configuration` (Debug or Release), `-NoRestore` |
| Offline | `-Configuration` (Debug or Release), `-NoRestore`, `-CheckX86` |
| X86 | `-Configuration` (Debug or Release) |
| Loader | `-Configuration` (Debug or Release), `-Tfm <target-framework>`, `-SkipPublish`, `-KeepWork` |
| Live | `-SkipX86`, `-KeepWork` |
| Stealth | `-SkipX86`, `-SkipFunctional`, `-KeepWork` |
| Contract | none |

`-Offline` does not include the Overlay suite; CI runs that suite separately.
`Check-Desktop.ps1` without `-Quick` also runs launcher benchmarks and isolated checks of
the published desktop executables. `./steam.ps1 demo -Check` also runs the demo's offline
managed tests; every demo build signs and verifies its packages. See the
[demo guide](../src/SteamShim.Demo/README.md#build-and-test).

## Live prerequisites and safeguards

`-Live`, `-Stealth` and the demo's `-LiveOverlay` mode need a running, signed-in Steam
client with the test app licensed. Build the runtime and loader with `./build.ps1` and the
demo packages with `./steam.ps1 demo` first. Overlay rendering also needs OpenGL support
and Steam's overlay enabled for the account. `Check-Shim.ps1` and `Check-Stealth.ps1` work
on temporary copies and reports, leave the published packages unchanged, and accept
`-KeepWork` when the evidence is needed. `Check-Publish.ps1` verifies an existing package
in place, runs its own executable for `-LiveOverlay`, and removes its temporary report and
capture; it has no `-KeepWork` switch. The [demo guide](../src/SteamShim.Demo/README.md)
explains its reports and audit rules; the [loader guide](../src/SteamShim.Loader/README.md)
explains its test modes.

Functional live scenarios set the test-only `STEAMSHIM_TEST_NO_EXPOSURE_AUDIT=1` switch so
that the demo does not reject deliberate injection; the harness prints each suppression.
Dedicated clean and exposed audit scenarios run without it and require the expected audit
outcome. User-facing demo runs never set the switch. The loader suite similarly enables
its test-only hooks only for harness processes; they are inert in normal runs.

## Contracts and CI

`tests/Shared/Contracts` stores the committed .NET API snapshots (`api-core.json`,
`api-native.json`) and the native protocol snapshot (`native-protocol.json`). The full
pipeline compares them and also self-tests [ContractVerifier](../tools/ContractVerifier/);
the [tools guide](../tools/README.md#api-snapshots) covers capture and review.

The [Windows offline workflow](../.github/workflows/offline.yml) runs on pushes, pull
requests and manual dispatch. It restores `Offline.slnf`, runs
`./test.ps1 -Offline -NoRestore -CheckX86`, runs the Overlay tests separately, verifies
the Demo's locked x64/x86 package files, self-tests ContractVerifier and checks
formatting. Test projects carry no package lock files; only the shipped Demo project
locks its dependency graph, one file per RID. It has read-only repository access and
publishes nothing. Formatting and all prerequisites are the same as for a local run.

## Coverage notes

[QUALITY.md](QUALITY.md) records what the smaller fixtures and live harnesses actually
cover, along with native-test and environment limitations that are easy to overstate.
Use it when changing a test or judging what a passing run proves.
