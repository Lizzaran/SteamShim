# Solar Run

Solar Run is a small C# game for Windows x86 and x64. Fly your ship through all the crystals
as fast as you can. The timer starts when you first move. The game pauses when you open the
Steam Overlay or switch to another window.

| Control | Action |
| --- | --- |
| WASD or arrow keys | Fly |
| R | Restart the course |
| Tab | Switch between Sunset Ridge (8 crystals) and Aurora Pass (12 crystals, requires DLC) |
| F2 or **Open friends** | Open the Steam friends list in the overlay |
| F3 or **Windows details** | Cycle through diagnostics, Windows security settings and, after a shim test, the test results |
| Shift + Tab | Toggle the Steam Overlay using the default shortcut |
| Esc | Quit |

## Run locally

To build the demo, install the .NET SDK specified in `global.json` and the Visual Studio C++
build tools. To play, sign in to Steam and use a graphics card with OpenGL 3.3 support.
Run the commands below from the repository root in PowerShell 7 on Windows.

```powershell
./steam.ps1 demo
./artifacts/demo/SteamShim.Demo.exe          # x64
./artifacts/demo-x86/SteamShim.Demo.exe      # x86
```

The build creates x64 and x86 packages for App ID 480. It verifies the files and signatures
in both packages, even when it reuses existing executables. Steam can stay closed during the
build. The `release/` directory remains unchanged.

| Option | Effect |
| --- | --- |
| `Demo -Check` | Also runs the game's offline tests. |
| `Demo -Clean` | Rebuilds both architectures with fresh intermediate files and new key pairs. |
| `Demo -Zip` | Archives the six game files for each architecture in `artifacts/SteamShim.Demo-win-x64.zip` and `artifacts/SteamShim.Demo-win-x86.zip`. |

You can combine these options. To decide whether to reuse the packages, the build compares
SHA-256 hashes of the project files, build settings, public keys for both architectures and
package contents. It also checks the SDK version and Git revision. If anything changes, the
build publishes and verifies both packages in temporary directories before replacing the
existing copies. Use `Demo -Clean` after changing the local C++ toolchain.

Release builds optimize for size and omit the PDB and import library. Keep the executable,
`.exe.sha256`, `.exe.sig`, `raylib.dll` and the matching Steam library together. App 480 also
needs `steam_appid.txt`. The package includes everything needed to run without a separate
.NET installation.

For development, `dotnet build` and `dotnet run` use a separate managed build with its own
runtime. They default to x64. Use `-r win-x86` for x86. The EXE checksum and signature checks
both report `development` in these builds. The `native-build` directory holds intermediate
files only.

The demo runs independently of SteamShim, its loader and its overlay. The optional shim test
uses an externally loaded DLL. The demo calls Valve's flat Steamworks API directly through
the native library from `Facepunch.Steamworks.Native`. The library is `steam_api64.dll` on
x64 and `steam_api.dll` on x86. Use PowerShell to check the signatures.

```powershell
Get-AuthenticodeSignature ./artifacts/demo/steam_api64.dll |
    Format-List Status, SignerCertificate
Get-AuthenticodeSignature ./artifacts/demo-x86/steam_api.dll |
    Format-List Status, SignerCertificate
```

## Licenses and DLC

By default, the demo uses Valve's sample app Spacewar (480) and test DLC ID 110902.
Steam may display Spacewar in your activity. The public test ID provides no proof of
ownership of a commercial game. Aurora Pass is a built-in second course with its own
color palette and crystal layout. Steam must confirm that you own the DLC and have
installed it. The demo never purchases, installs or activates DLC.

- On interactive startup, the demo calls `SteamAPI_RestartAppIfNecessary`. For App 480,
  the local `steam_appid.txt` suppresses the restart as described in
  [Valve's documentation](https://partner.steamgames.com/doc/sdk/api#SteamAPI_RestartAppIfNecessary).
  The file must contain exactly the ASCII digits `480`, optionally followed by LF or CRLF.
  The demo rejects extra spaces, a byte order mark and UTF-16.
- After `SteamAPI_InitFlat`, the running App ID must match the game and both
  `BIsSubscribed()` and `BIsSubscribedApp(gameId)` must return true. Steam must confirm the
  player and the license owner. Both SteamIDs must represent individual accounts in the
  same Steam universe. A different [license owner](https://partner.steamgames.com/doc/api/ISteamApps#GetAppOwner)
  is valid when Steam confirms Family Sharing. The demo discards the other account's SteamID.
  A [timed trial](https://partner.steamgames.com/doc/api/ISteamApps#BIsTimedTrial) expires as
  soon as reported playtime reaches the limit. The demo accepts a license confirmed by
  the client in offline mode.
- Aurora Pass also requires `BIsSubscribedApp(dlcId)` and
  [`BIsDlcInstalled(dlcId)`](https://partner.steamgames.com/doc/api/ISteamApps#BIsDlcInstalled).
  The demo checks once per second and whenever it receives a
  [license update](https://partner.steamgames.com/doc/api/ISteamUser#LicensesUpdated_t)
  or [DLC installation event](https://partner.steamgames.com/doc/api/ISteamApps#DlcInstalled_t).
  The demo combines events from the same frame into one query. Its result determines
  access. Losing access resets the affected run.
- The first valid game license ties the run to the signed-in account. If the account changes
  or [communication with the local Steam client fails](https://partner.steamgames.com/doc/api/ISteamUser#IPCFailure_t),
  the game discards the license data and requires a restart. Steam's regular offline mode
  remains available.
- The demo initializes the Steam API before OpenGL and uses Manual Dispatch to process
  [overlay events](https://partner.steamgames.com/doc/features/overlay) every frame.

For your own Steamworks app, set both IDs when publishing and use a fresh output directory.
With a custom App ID, the demo refuses to start if a leftover `steam_appid.txt` is present.
These commands create local files only.

```powershell
dotnet publish src/SteamShim.Demo -c Release -r win-x64 -o artifacts/demo-partner `
    -p:SteamAppId=$myAppId -p:SteamDlcId=$myDlcId
dotnet publish src/SteamShim.Demo -c Release -r win-x86 -o artifacts/demo-partner-x86 `
    -p:SteamAppId=$myAppId -p:SteamDlcId=$myDlcId
```

## Automated tests

Offline tests run without Steam or a window. Each test uses its own temporary directory.
MSTest, the console runner and the Windows workflow run the same cases. They cover license
changes, trial expiration, both courses, pausing, command-line options, JSON reports and
file signatures.

```powershell
# Run all tests or one named test
dotnet test tests/SteamShim.Demo.Tests -c Release
dotnet test tests/SteamShim.Demo.Tests -c Release --filter Name=TrialExpiresExactlyAtTheLimit

# Write machine-readable results with one entry per test
dotnet test tests/SteamShim.Demo.Tests -c Release --logger "trx;LogFileName=demo.trx"

# Run the same cases in the console and print the check count
dotnet run --project tests/SteamShim.Demo.Tests -c Release

# Check the offline tests and the NativeAOT packages together
./steam.ps1 demo -Check

# Check existing packages only (x64 by default)
./tests/SteamShim.Demo.Tests/Check-Publish.ps1
./tests/SteamShim.Demo.Tests/Check-Publish.ps1 -PublishDir artifacts/demo-x86 -Architecture x86

# The remaining commands require a running Steam client.
# Query the Steam client without opening a game window
$demo = './artifacts/demo/SteamShim.Demo.exe'
$state = & $demo --probe --report artifacts/demo-state.json | ConvertFrom-Json
$state.architecture
$state.status
$state.steam.appLicensed
$state.steam.ownLicense
$state.steam.trial
$state.steam.dlcStatus
$state.dlcUnlocked
$state.integrity.signature
$state.integrity.failure
$state.integrity.windows
$state.licenseChecks
$state.licenseEvents

# Repeat the query with the x86 package
$demo86 = './artifacts/demo-x86/SteamShim.Demo.exe'
$state86 = & $demo86 --probe --report artifacts/demo-state-x86.json | ConvertFrom-Json
$state86.architecture

# Open the game window, request the overlay and write a local report
& $demo --seconds 8 --open-overlay --report artifacts/demo-window.json | Out-Null

# Verify the license, DLC status, overlay event and PNG capture
./tests/SteamShim.Demo.Tests/Check-Publish.ps1 -LiveOverlay
./tests/SteamShim.Demo.Tests/Check-Publish.ps1 -PublishDir artifacts/demo-x86 -Architecture x86 -LiveOverlay
```

The package test runs temporary copies of the executable with missing or invalid files.
It compares the exit code with the JSON status, checks that stdout matches the report
and verifies the initial runtime protection results. With `-LiveOverlay`, it then runs
the published game for eight seconds. The checks must continue to pass while the window
renders. The test removes its report and PNG capture during cleanup.

### Command-line options

| Option | Behavior |
| --- | --- |
| `--probe` | Prints a JSON object to stdout without opening a window. For a custom app, the probe skips the Steam restart request. The Steam library may write messages to stderr. |
| `--report FILE.json` | Replaces the local file about twice a second during play and writes a final snapshot on exit. Relative paths start in the caller's working directory. |
| `--seconds 1..3600` | Limits how long the game window stays open. |
| `--capture FILE.png` | Saves one screenshot of the game window. |
| `--open-overlay` | Requests the friends list once when the overlay becomes ready. |
| `--shim-test` | Runs live checks against a loaded SteamShim module after Steam starts and records the results under `shim`. It adds all twelve exposure checks as required entries. The option also works with `--probe`. |
| `--wait-shim 1..60000` | Sets the maximum wait for the module in milliseconds. Requires `--shim-test`. |
| `--start-delay 0..60000` | Delays startup by the specified number of milliseconds. Requires `--shim-test`. |

Normal runs (without `--shim-test`) always execute the exposure audit by default: all twelve
exposure checks plus `detection.environment` and `detection.ini-map` are mandatory and
require no shim whitelist. There is no separate strict or compatibility profile or flag.

The `--seconds`, `--capture` and `--open-overlay` options require a window. Checking overlay
availability reliably also requires a rendered window.

**Privacy** — Reports and screenshots may contain the player's name and SteamID.
The demo keeps these files local.

### JSON report

The report uses `schemaVersion: 1` and records `architecture` as `x64` or `x86`.
SteamIDs are strings to preserve the exact digits.

- `steam` is `null` if the query failed. Check `dlcUnlocked` separately for access to
  the bonus course. After a successful query, `steam.dlcStatus` reports `baseGameLocked`,
  `notLicensed`, `notInstalled` or `ready`.
- `licenseChecks` counts license queries. `licenseEvents` counts incoming license and DLC
  notifications. Multiple notifications in a frame trigger a single query.
- `overlayRequested` records a request, `overlayEvents` counts actual state changes and
  `overlayActive` shows the current state.
- `shim` is `null` unless a shim test ran. Its fields are `module`, `dataDirectory`,
  `checks`, `passed`, `passedCount` and `failedCount`. Each check records its `category`,
  `name`, `status` and `detail`. All twelve exposure checks are required entries in `checks`.
- `integrity.checks` lists the 14 default exposure-audit checks for normal runs: all twelve
  exposure checks plus `detection.environment` and `detection.ini-map`. A failed audit check
  sets `integrity.passed` to `false` and `integrity.failure` to `exposure`. If the regular
  integrity check already failed, the audit records a failed `audit.not-run` check with the
  earlier failure as detail. `--shim-test` reports its exposure checks under `shim` instead of
  the normal-run audit.
- Within `integrity`, the fields `nativeDebugger`, `hooking`, `dllInjection`,
  `codeIntegrity` and `emulator` report `clear`, `detected` or `unavailable`.
  `steamApiSignature` reports `valid`, `invalid` or `unavailable`.
  `protectionFinding` summarizes any findings and is otherwise `null`.
- `integrity.failure` is `null` on success. On failure it gives the first reason the game
  blocked play. Possible values are `buildType`, `executable`, `signature`, `dllRestrictions`,
  `controlFlowGuard`, `raylib`, `steamApi`, `debugger`, `hooking`, `dllInjection`,
  `codeIntegrity`, `steamApiSignature`, `emulator` and `exposure`.

| Exit code | Meaning |
| --- | --- |
| 0 | Base game available |
| 1 | Runtime or file error |
| 2 | Steam, a required interface or the App ID file is unavailable or invalid, including `steamIpcFailure` |
| 3 | Package, runtime, Windows protection or the default exposure audit failed |
| 4 | `wrongApp`, `noLicense`, `invalidAccount`, `accountChanged`, `ownerMismatch` or `trialExpired` |
| 5 | Restart through Steam requested |
| 6 | The game reported `ready`, but at least one check in `--shim-test` did not report `passed` |
| 64 | Invalid arguments |

## Live SteamShim checks

`tests/Check-Shim.ps1` exercises the signed x64 and x86 demo packages through
`SteamShim.Loader.exe`. The suite covers the explicit Core and Native checks, both loader
architectures, cross-architecture delegation and different startup modes. It also checks
that a normal probe still rejects an injected DLL. A successful test run must pass all
expected checks, report the correct architecture and write its fixture files to the
isolated data directory.

The `x64-loadlib-map`, `x64-loadlib-map-hidden`, `x86-delegate-map` and
`x86-delegate-map-hidden` cases exercise the managed-launch transport: the complete runtime
INI arrives through `--ini-map` and no `SteamShim.ini` is written into the game folder.
`--shim-test` also adds `detection.environment`, which checks that the loader's
`STEAMSHIM_READY_EVENT`/`STEAMSHIM_EARLY_CLOAK` handshake and any `SteamShim`-named events
are no longer visible in the game process (and, with `HideModule`, that
`STEAMSHIM_INI_MAP` is absent).
With `[Misc] HideModule=false`, `--shim-test` adds `detection.ini-map`, which verifies that
the game can see `STEAMSHIM_INI_MAP` and the named section in the session's
`BaseNamedObjects`. With `HideModule=true`, the loader removes the environment entry and
uses an opaque mapping derived from the target PID; the shim opens it and the loader
releases it after initialization. The check then requires that neither an environment entry
nor a product-named section nor a mapping under the PID-derived name is visible. This is an
exposure test of the implemented transport, not a guarantee against anti-cheat software
that enumerates every named object or reverse-engineers the PID-derived name.

The demo also records twelve **exposure audits**:
client signature/publisher, interface vtable/method provenance,
client exports, `LoadLibraryW` vs. `GetModuleHandleW`, client-path environment, registry
redirect, mapped/private image scan, inline hooks, shim-owned thread scan, local artifacts,
Steam App ID and loader processes. `--shim-test` registers all twelve as required
`shim.checks` regardless of `[Misc] HideModule`; a finding fails `shim.passed` and yields
exit code 6. The `exposure.registry-redirect` check distinguishes an absent key from an
access or query error: an absent key is the documented clean result, while an access-denied
open, an unreadable value or an API/direct disagreement fails the check.

The exposure checks report structural and observable exposure, not only PEB membership.
With `HideModule=true`, `exposure.hidden-image` still finds the mapped `SteamShim.dll` or
overlay image through `VirtualQuery`/`GetMappedFileNameW`, `exposure.interface-origin`
still traces interface vtables/methods outside the Valve client, and
`exposure.overlay-thread` still finds shim-owned thread starts. A shimmed normal run
therefore reports these exposures and blocks with `integrity.failure="exposure"`;
`HideModule` hides loader lists, not the mapped image or code provenance. The
`exposure.loader` check is clean under HideModule because a direct launch lets the loader
detach after successful injection. `exposure.local-artifacts` is clean in a deployment that
keeps the payload, loader and configuration outside the game folder, uses `--ini-map` or an
external INI, configures `[Storage] DataDirectory` outside `%LOCALAPPDATA%\SteamShim` and
leaves no stale local data behind (HideModule suppresses the welcome marker).

The functional live harnesses (`Check-Shim.ps1`, `Check-Stealth.ps1`) and the packaging
checks (`Check-Publish.ps1`) set the test-only environment variable
`STEAMSHIM_TEST_NO_EXPOSURE_AUDIT=1` for scenarios that exercise injection or startup
behavior. It suppresses the normal-run exposure audit and the exposure checks inside
`--shim-test`; every suppression prints `exposure audit: skipped (...)` in the harness
output. It is not a user-facing option; default demo runs never set it. `Check-Stealth.ps1`
also runs scenarios without the switch: `x64-clean-audit` launches the clean package
directly and requires every `integrity.checks` entry to pass except pre-existing host
`%LOCALAPPDATA%\SteamShim` Library data, while `x64-exposure-audit` and
`x86-exposure-audit` inject the hidden shim and require the audit to report
`integrity.failure="exposure"`, including failed `exposure.hidden-image`,
`exposure.interface-origin` and `exposure.overlay-thread` checks, and block with exit
code 3. Other checks may also fail in a shimmed normal run. The clean scenario records the
host directory and welcome markers before the run; only those exact tokens may be
classified as pre-existing, and all other entries (including `exposure.hidden-image`,
`exposure.interface-origin` and `exposure.overlay-thread`) must pass.

`exposure.hooks` audits the LoadLibrary/registry hook set used during bootstrap; a passing
result does not mean the process is hook-free. A mismatch is attributed to Steam when the
prologue jumps into a loaded, Valve-signed `gameoverlayrenderer` or `steamclient` module
(Steam's overlay/client installs its own LoadLibrary/registry hooks); the shim's hooks,
private trampolines, other detours and unbacked targets still fail the check. With
`HideModule=true`, a targeted inline hook on `steamclient64.dll!CreateInterface` remains
after the client hand-off and is outside the demo's hook audit.
The hook audit decodes near and short jumps, absolute `mov reg, imm; jmp reg` sequences,
and x86 absolute `FF 25` slots as well as x64 RIP-relative `FF 25` slots in both process
architectures. It follows bounded relay stubs in readable unbacked memory, including
Steam's x64 `FF 25 00 00 00 00` form with the pointer stored immediately after the stub,
before requiring a loaded, Valve-signed `gameoverlayrenderer` or `steamclient` target.
Every prologue, slot and relay target is read through bounded `ReadProcessMemory` calls
with full-length checks; unreadable, execute-only, unmapped or page-crossing targets end
the jump chain and remain findings instead of faulting the audit process.

A failed audit check sets
`integrity.failure` to `exposure`, `status` to `integrityFailed` and the exit code to 3.
With `HideModule=true`, `exposure.loader` and a clean-deployment
`exposure.local-artifacts` pass; the mapped image, interface provenance and shim-owned
threads remain findings. The clean external deployment applies to normal runs
without `--shim-test`; the `--shim-test` profile's `setup.module` check still expects the shim
in the application folder. Functional and stealth harness scenarios use the internal
`STEAMSHIM_TEST_NO_EXPOSURE_AUDIT=1` test switch described above and print the skipped
state. A failed audit check is serialized under `integrity.checks`.

The suite covers all nine `[Interfaces]` groups — Apps, User, Utils, Storage, UserStats,
Friends, UGC, Inventory and AppTicket. The ticket check uses
`ISteamAppTicket001::GetAppOwnershipTicketData` through the exported `CreateInterface`
interface because the flat API has no getter for it. The tests compare the configured
`FakeAppId` behavior with the original interface in the `x64-appticket-off` and
`x86-appticket-off` cases.

```powershell
./build.ps1
./steam.ps1 demo
pwsh -File tests/Check-Shim.ps1

# x64 only
pwsh -File tests/Check-Shim.ps1 -SkipX86
```

Live tests require a running, signed-in Steam client and the `Build` and `Demo` artifacts.
`-KeepWork` retains temporary reports and traces. `-SkipX86` omits the x86 cases.
For non-hidden scenarios the script sets `SHIM_TEST_LOG=<file>` automatically to record
timestamped startup stages and individual checks. Hidden-map scenarios intentionally omit
this instrumentation. On failure, the script prints the end of the log.

The script generates the reference configuration, `schema.json`, `inventory.json` and
Workshop content. Use an isolated test configuration because the shim test writes stats,
achievements and inventory to the configured `DataDirectory`. The Core checks that write
data require `[ShimTest] Enable=true`. The test suite also covers differences in startup
timing between the x64 and x86 loaders, including delayed initialization.

### Runtime detection tests

`tests/Check-Stealth.ps1` covers the detection side of live testing. The normal probe
keeps module, import table, hook, code integrity and debugger checks active. The suite
examines playability, the overall integrity result, individual findings and the Steam API
signature. It includes a negative control to verify that the demo can still detect
an injected module. It also runs scenarios without the audit suppression switch:
`x64-clean-audit` requires the mandatory audit to pass on a clean package (pre-existing host
`%LOCALAPPDATA%\SteamShim` data may be classified separately, with every shim-specific
check still required to pass), while `x64-exposure-audit` and `x86-exposure-audit` require
the audit to detect the injected hidden shim's mapped image, interface provenance and
shim-owned threads and block with `integrity.failure="exposure"`. The remaining PEB,
functional and watch scenarios suppress the audit and print `exposure audit: skipped (...)`.

Coverage includes x64 and x86, the available loader methods, overlay settings, verification
and startup options, cross-architecture delegation and configuration-file launches. The
additional functional cases cover both architectures, attachment to a running process and
watch mode. The loader suite separately tests the debug loop and `RemoveSteamAppId`
with its own targets. The demo requires its local `steam_appid.txt`, and the debugger
check detects the debug loop.

```powershell
./build.ps1
./steam.ps1 demo
pwsh -File tests/Check-Stealth.ps1

# x64 only, excluding the additional functional tests
pwsh -File tests/Check-Stealth.ps1 -SkipX86 -SkipFunctional
```

This script also requires a running, signed-in Steam client and the `Build` and `Demo`
artifacts. `-KeepWork` retains reports and traces. `-SkipFunctional` omits the additional
shim-test, attach and watch cases; the clean and hidden-shim audit scenarios still run.
Each run writes its report to a separate temporary directory and leaves the game packages
unchanged.

## Local integrity checks

Each direct `dotnet publish` creates a fresh ECDSA P-256 key pair in memory. The build
embeds the public key in the executable, signs the finished executable with the private key
using SHA-256 and discards the private key. A repeat build with `steam.ps1 demo`
can reuse the complete signed package without storing a private key. The detached
`.exe.sig` signature verifies the local package. Windows Authenticode uses a separate
certificate system.

The demo checks the signature and the checksum in `.exe.sha256` independently. Both must
pass, so recalculating the checksum alone cannot validate a modified executable.
The DLLs must match the pinned SHA-256 hashes for their NuGet versions. While running,
the demo locks the verified files against ordinary writes and deletion. It loads the Steam
API by absolute path and compares executable PE sections in memory with the files on disk,
accounting for base relocations. This also detects changes confined to memory.

Replacing the entire executable can also replace its self-check. For that reason,
`Check-Publish.ps1` verifies the signature before launch with a separately stored public
key. The default Release key files depend on the target architecture.

| Architecture | Public key |
| --- | --- |
| x64 | `artifacts/managed/obj/SteamShim.Demo/native-build/Release/net11.0-windows/win-x64/DemoSigningKey.pub` |
| x86 | `artifacts/managed/obj/SteamShim.Demo/native-build/Release/net11.0-windows/win-x86/DemoSigningKey.pub` |

Publishing again replaces these files. When archiving a build, keep the corresponding
public key separately and pass it to the test with `-PublicKeyFile`.

## Windows protection and limitations

The demo restricts the [DLL search path](https://learn.microsoft.com/windows/win32/dlls/dynamic-link-library-security)
to the application directory and System32. It requests Windows policies that block
[remote DLLs and low-integrity images](https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-process_mitigation_image_load_policy),
prefer System32 and disable
[legacy extension points](https://learn.microsoft.com/defender-endpoint/exploit-protection-reference#disable-extension-points).
These settings apply only to the demo process. The demo reads the effective policies back
and blocks play if any required restriction is missing. Both published NativeAOT builds
require [Control Flow Guard](https://learn.microsoft.com/windows/win32/secbp/control-flow-guard).
Press **F3** to view the process status.

An invalid executable, a bad signature, a missing Windows policy or an unexpected graphics
library stops startup before Steam or the graphics library loads. Interactive launches
show a Windows message in these cases. If only the Steam library differs, the in-game
diagnostics remain visible.

### Debugger detection

`managedDebuggerAttached` reports `Debugger.IsAttached`. The independent `nativeDebugger`
check covers `IsDebuggerPresent`, `CheckRemoteDebuggerPresent`, the `BeingDebugged` and
`NtGlobalFlag` fields of the PEB, and the `ProcessDebugPort`, `ProcessDebugObjectHandle`
and `ProcessDebugFlags` queries through `NtQueryInformationProcess`. It also checks the
current thread's hardware breakpoint registers through `GetThreadContext`. A debugger
produces `detected`. A failed or unsupported check produces `unavailable`. Either result
blocks play.

### Hook and tamper detection

The `hooking` check compares the main module's import address table with export addresses
resolved from the original files and loaded modules. This includes API sets and forwarded
exports. The check resolves the expected addresses independently of `GetProcAddress`.
For security-sensitive exports in `kernel32.dll`, `ntdll.dll` and `bcrypt.dll`, it also
compares the first 32 bytes at the expected address with a clean copy of the file. The
check detects redirected imports, inline hooks at entry points and substituted modules
for API set exports.

The `codeIntegrity` check compares all executable PE sections of the main module with their
on-disk contents, byte for byte. It also checks `steam_api64.dll` on x64, `steam_api.dll`
on x86 and `raylib.dll` as they load. It applies base relocations in the same way as the
Windows loader for both PE32 and PE32+. This detects in-memory patches even when the
executable signature and file hashes are valid.

### Module and license checks

In addition to the Windows image load policies, the demo checks loaded modules about once
a second. Files directly in `%WINDIR%\System32` or `%WINDIR%\SysWOW64`, and modules under
the servicing-owned `%WINDIR%\WinSxS` component store, are treated as system modules.
Subdirectories of System32/SysWOW64, including writable ones such as
`System32\spool\drivers\color` and `System32\Tasks`, need a valid Authenticode signature
like external modules; the same applies to other Windows subdirectories such as
`%WINDIR%\Temp`. An unsigned module there, including a renamed system module copy, is
reported as `untrustedWindowsModule`, while a validly signed vendor module is allowed. In
the application directory, the published NativeAOT build expects only `SteamShim.Demo.exe`,
`raylib.dll` and the architecture-specific Steam library. Development builds also allow
additional runtime modules there. Other modules need a valid Authenticode signing
certificate and must come from outside the temporary directory.

The `dllInjection` field reports `detected` for unexpected DLLs in the application directory,
unsigned third-party modules, unsigned modules in non-system Windows subdirectories, copies
of the Steam API or `raylib.dll` outside the package and modules loaded from `%TEMP%`.

The Steam Overlay works with its Valve-signed DLL loaded from the Steam directory.
Previous tests of the published NativeAOT packages opened the friends list with
`gameoverlayrenderer64.dll` on x64 and `GameOverlayRenderer.dll` on x86. Steam loaded
additional Valve-signed modules and hooked OpenGL, DirectInput and XInput. The protection
checks remained `clear` or `valid`, and `overlayEnabled`, `overlayRequested` and
`overlayActive` were all `true`.

License checks run independently. The matching Steam API library must have the pinned
SHA-256 hash and a valid Authenticode signature. The demo checks the signature with
`WinVerifyTrust` and reports the result in `steamApiSignature`. The `steamApi` and
`emulator` fields identify a mismatched or substituted library. Game and DLC access
depend on local Steam API responses, refreshed periodically and on license events.

### Protection limits

The demo runs these checks before Steam starts, after initialization and about once a
second during play. Every required check must report `clear` or `valid`. An unavailable
check also blocks play. A runtime failure ends the license session immediately with
`integrityFailed` and exit code 3. The checks look for changes independently of the tool
that made them.

These protections run in user mode. They cannot prevent attacks at the kernel, hypervisor
or hardware level, replacement of the entire build or targeted changes to the verifier.
Inline hooks that security software installs in `ntdll.dll` or `KernelBase.dll` can trigger
`hooking` and block play. The demo provides no server-side validation of game state or
anti-cheat service. It never uploads the executable, reports or game data.

The demo leaves the [Steam DRM wrapper](https://partner.steamgames.com/doc/features/drm)
unapplied because Valve documents no .NET support or separate NativeAOT approval.
The `steamDrmWrapper` field therefore remains `notApplied`.

Offline tests cover status precedence, debugger signals, module policies and PE checks
using synthetic relocated images for x86 and x64. They also cover all mandatory exposure
checks, the registry fail-closed error paths and a mapped, PEB-hidden image fixture that the
native memory scan must report. `Check-Publish.ps1` also verifies the runtime protection
fields and architecture of each published package.
