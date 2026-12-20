# SteamShim.Configurator

SteamShim.Configurator is the standalone Windows x64 profile editor. It opens one INI or JSON
profile file, edits it with the shared [SteamShim.Shell](../SteamShim.Shell/README.md) editor and
saves it back; it keeps no game library and launches no games. The artifact is the self-contained
NativeAOT executable `SteamShim.Configurator.exe`.

![Configurator editing Solar Run’s SteamShim.ini with Show console window switched on](../../assets/screenshots/configurator-launch.png)

The title bar shows the active profile and an amber dot when edits are unsaved. Hover over
a shortened name to see the full name. A matching dot beside **Launch** marks the changed tab.
Here, **Show console window** is the edited setting. The bottom bar shows which file **Save**
will update.

## Role

Configurator is the thin host for the shared profile editor: it starts an empty
`ProfileEditorViewModel`, opens a file on request and closes with the shared unsaved-changes guard.
Editor, profile format, validation, store pickers and dialogs come from Shell.

It edits only the file the user selects. It does not read or write `library.json` and cannot switch
a game between **In library** and **In game folder**. Saving a game's `SteamShim.ini` changes that
file only; no loader or runtime file is copied or removed. Use
[SteamShim.Launcher](../SteamShim.Launcher/README.md) to edit a managed entry or change its settings
location. Several windows may be open at once; the shared save check reports conflicts.

## Architecture

[Program.cs](Program.cs) configures Avalonia through Shell's `DesktopApplication`, starts it with
`DesktopSession.Run` and the generated version and build ID, and supplies a window factory that
creates the `ProfileEditorViewModel` and `ProfileEditorWindow`. The shared window attaches dialogs
and the unsaved-changes guard and stores its placement in `desktop-configurator.json`. Rendering
uses Win32, Skia and HarfBuzz as for Launcher.

[WindowChecks.cs](WindowChecks.cs) holds the hidden layout checks run by the publisher: six editor
tabs, DLC rows, pickers, validation and reset behaviour, and window limits. All other code is
[SteamShim.Shell](../SteamShim.Shell/README.md) apart from this host's own [Program.cs](Program.cs).

## Dependencies

- [SteamShim.Shell](../SteamShim.Shell/README.md), which brings
  [SteamShim.Common](../SteamShim.Common/README.md) for INI files, atomic writes and paths. There is
  no reference to Launcher, Core or the runtime products.
- Avalonia and the Win32/Skia/HarfBuzz backends through [Desktop.props](../../build/Desktop.props)
  and [Desktop.targets](../../build/Desktop.targets); the executable is a self-contained NativeAOT
  `win-x64` build.

## Usage

Start `SteamShim.Configurator.exe` and choose **Open** (`Ctrl+O`) to select an `.ini` or
`.json` profile. Press `Ctrl+F` to search across tabs. For example, search for `directory`
and select **Data directory** to jump to **Local folders** on the **Emulation** tab.

**Save** (`Ctrl+S`) updates the open file. **Save as…** (`Ctrl+Shift+S`) writes a copy.
Configurator reports a conflict if another program changed the file and asks before
discarding unsaved edits when you close the window.

A profile opened directly is labelled **Local profile**. The **In library** and **In game folder**
labels appear only when Launcher attaches a library-managed profile or a game-folder profile to the
same editor. Applying a Steam App ID or DLC list edits profile data only; it does not install
content or change Steam licences.

## Build and test

Run from the repository root with the SDK selected by [global.json](../../global.json):

```powershell
./steam.ps1 desktop -Application Configurator
./steam.ps1 test -Quick
dotnet test tests/Desktop.slnf -c Release
pwsh -File tests/Check-Desktop.ps1
```

The publish command stages the executable, runs the hidden window and build-identity checks, and
installs the verified file at
`artifacts/bin/SteamShim.Configurator/Release/net11.0/SteamShim.Configurator.exe`; the
complete release places it with the other desktop application. Shared publish settings and staging are
described in the [Shell guide](../SteamShim.Shell/README.md).

`-Quick` runs the desktop staging checks and the Shell and Launcher test suites, which include the
editor tests; `Desktop.slnf` runs those suites directly. Configurator has no separate test project:
its window check runs during publishing and in the full `tests/Check-Desktop.ps1`.

## Related documentation

- [Solution overview](../../README.md)
- [SteamShim.Shell](../SteamShim.Shell/README.md) – editor, profile format, dialogs and store search
- [SteamShim.Launcher](../SteamShim.Launcher/README.md) – library records and settings modes
- [SteamShim.Common](../SteamShim.Common/README.md) – INI reader and atomic writes
- [Tests](../../tests/README.md) and [build scripts](../../build/README.md)
