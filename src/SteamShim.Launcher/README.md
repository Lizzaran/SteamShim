# SteamShim.Launcher

SteamShim.Launcher is the Windows x64 game-library application. It adds games, stores their profiles
and launch settings, starts them through SteamShim's loader, deploys the standalone runtime and
caches artwork and metadata. It builds on the shared [SteamShim.Shell](../SteamShim.Shell/README.md)
library and produces the self-contained NativeAOT executable `SteamShim.Launcher.exe`.

![Launcher with Solar Run selected, its quick settings visible and Game details expanded](../../assets/screenshots/launcher-library.png)

In this sample library, expand **Game details** to see where Launcher saves the
[Solar Run](../SteamShim.Demo/README.md) profile. Use **Quick settings** to change the overlay,
language or launch options. Choose **Game settings** to open the full editor.

## Role

- **Library and profiles.** Owns `library.json`, its lock, previous snapshot and settings-move
  journal, per-game settings in either the library or a game-folder `SteamShim.ini`, and the backups
  around a mode switch.
- **Games and launches.** Scans folders, runs the add-game wizard, launches through the loader,
  records play history, deploys or removes standalone runtime files and creates desktop shortcuts.
- **Desktop integration and caches.** One window per user session, `--play` callbacks, window
  activation, and public artwork, metadata and shortcut-icon caches.

The launcher does not implement the editor: it hosts the [Shell](../SteamShim.Shell/README.md)
profile window for the selected record and supplies its save callback. The loader, shim and overlay
are separate products that it starts or, for standalone mode, copies.

## Architecture

| Area | Code | Responsibility |
| --- | --- | --- |
| Library | `Library/GameLibrary.cs`, `GameRecord.cs`, `LibraryImport.cs` | Versioned `library.json`, write coordination, validation and recovery snapshots. |
| Settings | `Library/GameProfiles.cs`, `GameProfiles.Move.cs`, `ProfileIndex.cs` | Managed and standalone profiles, the move journal and indexed INI reads for library cards. |
| Add game | `Library/GameScanner.cs`, `GameAutoConfig.cs`, `SteamCatalog.cs`; `ViewModels/AddGameViewModel.cs` | Executable candidates, automatic plans, App ID and DLC lookups, the add-game wizard. |
| Launch | `Library/GameLauncher.cs`, `GameRunner.cs`, `GameWindowActivator.cs`; `LauncherCommand.cs`, `LauncherInstance.cs`, `LauncherPlayListener.cs` | Mode resolution, loader starts, runtime deployment, window activation, single-instance and `--play` handling. |
| Caches and shortcuts | `Library/CoverStore.cs`, `GameInfoStore.cs`, `DesktopShortcut.cs`, `FileOwnership.cs`; `Views/GameIcon.cs` | Artwork, metadata and icon caches, `.lnk` creation and ownership receipts. |
| UI | `Views/MainWindow`, `GameDetails`, `QuickSettings`, `AddGameWindow`; `ViewModels/LauncherViewModel*.cs`, `LibrarySession.cs`, `GameCardViewModel.cs`, `GameAbout.cs` | Library window, details, quick edits, add-game window and their state. |

### Library and settings

`GameLibrary` is the only writer of `library.json` under `%LOCALAPPDATA%\SteamShim`. The version 1
document holds an ID counter, game records and a DLC index; records carry identity, paths,
executable, timestamps, mode, GUI preferences, embedded INI and hash receipts. Loads keep a byte
snapshot and return detached copies; each change takes `library.json.lock`, re-reads the bytes and
rejects the change with a reload message unless they still match its snapshot (it does not merge
concurrent edits), validates and replaces the file atomically while rotating the old bytes into
`library.json.previous`. Unknown JSON members are kept; unsupported versions or modes are refused
untouched. Closing cancels queued reads and waits for a started write.

While the window is visible, `LibraryMonitor` watches the library, standalone INIs and game
folder names. It groups notifications for 200 ms and checks only affected profiles after
an INI change. It checks the entire library and all profiles every two minutes to catch
missed notifications. The monitor shares directory watches and limits them to 512. Paths
beyond that limit and unavailable drives use the periodic check. Press `F5` to refresh now.

**Restore backup** appears when the library is missing or damaged (reported as `InvalidDataException`)
and a previous snapshot exists. It shows its game count and asks for confirmation. A damaged
current file is kept as `library.json.damaged-<guid>`; a library that is readable again is never
replaced.

Settings have two modes, shown as **Settings location**:

- **In library** (`ProfileMode = Managed`). The profile is part of the record: `GuiSettings` holds
  typed preferences and `IniText` an embedded INI. Shell saves through
  `GameLibrary.UpdateDesktopProfile`; no file is written. A launch validates those values and
  composes the runtime INI from them, filling gaps from the record and embedded text.
- **In game folder** (`ProfileMode = Standalone`). `SteamShim.ini` beside the game is authoritative;
  the library keeps the mode, history and receipts. Records without a `ProfileMode` fall back to
  the legacy `Standalone` flag: `true` selects In game folder and `false` selects In library, the
  default for newly added games.

Mode switching is confirmed and journalled: a captured INI fingerprint cancels the move if the file
changes before confirmation. The move backs up any original INI to
`ProfileBackups\<gameId>-<ticket>.ini` and writes `library.json.profile-move` (game ID, GUID and
SHA-256 hashes), moves supported settings, and switches the library record and runtime files; other
edits pause while the journal exists. After an interruption, `GameProfiles.RecoverInterruptedMove`
completes or rolls back from the library commit and fingerprints. Recovery stops and leaves the
journal if an INI or backup it must use has changed, or if the journal is unreadable or invalid. Deployment never
overwrites a destination and records a receipt per file; moving back deletes only matching
receipts, keeping modified or foreign files.

### Add game and discovery

`GameScanner` finds x64 and x86 executables, prefers plausible games over helpers and setup tools,
and reads an existing `SteamShim.ini` or `steam_appid.txt`. `GameAutoConfig.Analyze` derives the
executable, suggested title, engine, App ID and notes; the add-game window shows these, loads any
existing DLC list, fetches DLC through `SteamCatalog`, and offers **Test launch**: a real loader run
of up to 30 seconds that saves no library entry and may leave the game open. Adding validates the
record and uses the same library writer. Dropping folders or pressing `Ctrl+O` selects a game that
is already present instead of duplicating it. `ProfileIndex` supplies cached, content-checked
profile details for cards and background searches of standalone INIs.

### Launch and integration

`GameLauncher.Start` recovers pending moves, resolves the current mode and builds the launch record
with `GameProfiles.ForLaunch`. A managed launch composes the runtime INI from the current values and
starts `SteamShim.Loader.exe` from the launcher's runtime set with `--exe`, `--dll` and
`--ini-map=<name>`, waiting for the loader to open that mapping. No INI is written into the game
folder, and the DLL is chosen by target architecture. A standalone launch runs the loader in the
game folder with its own `SteamShim.ini`; the launcher may correct `[Loader] Exe` only in an
unchanged, tracked file. Both paths record `LastPlayed`.

The runtime set is `bundle\` beside the launcher when present, otherwise the launcher's own folder.
The `artifacts/dist/launcher` layout uses `bundle\`; a release places the loader, runtime DLLs and
their x86 siblings beside the executables. Standalone deployment copies the loader, shim, overlay
and x86 siblings plus the Configurator when available, from that runtime set.

A desktop shortcut runs the launcher with `--play=<gameId>`. A listening window receives the request
over a per-user, per-session named pipe and resolves it against the current mode; with no window,
the process opens the library and launches the game without showing UI. Normal second launches
signal the existing window through a per-user/session mutex. Shortcut files are never overwritten,
and a duplicate gets a numbered name; recreate a shortcut after moving the launcher or removing and
re-adding a game.

### Artwork and metadata

`CoverStore` fetches community icons, covers and banners from Steam's public CDN. A tile prefers the
community icon, the executable icon, the cover and the game initial. Images are cached in memory (96
entries, 24 MiB) and as `cover.jpg`, `hero.jpg` and `icon.jpg` under `Games\<AppID>\Artwork`, with
SHA-256 receipts in `.steamshim-artwork-v1`; the 192 MiB disk budget evicts oldest downloads.
`GameInfoStore` keeps up to 256 descriptions and tag lists in memory and in
`Games\<AppID>\Metadata\<country>.json`. It returns fresh cached data for seven days without
contacting the store, then keeps the stale data visible while refreshing.
**Refresh metadata** bypasses the caches; failures keep the last usable data.

## Usage

### Add a game

Choose **Add game** or press `Ctrl+O` and select the game folder. In **Game details**, check
the detected executable and Steam App ID. You can change **Library title** without renaming
the folder or executable.

If local files provide no ID, opening a folder in **Add game** sends the suggested title
and your region to the public Steam Store search used by **Find App ID**. The wizard fills
in the ID for a single game result or a single exact title match ignoring case. Review
the suggested game in the status bar before adding it. For ambiguous results, use
**Find App ID** or enter the ID yourself. Editing the title or ID cancels the lookup.

![Add game wizard showing SteamShim.Demo.exe, the edited library title Solar Run and Steam App ID 480](../../assets/screenshots/launcher-add-game.png)

You can fetch add-ons under **DLC** or run **Test launch** under **Scan results** before
choosing **Add game**. To skip the wizard, drop folders onto the library. Launcher adds
them directly after scanning.

### Manage the library

- **Find and arrange games.** `Ctrl+F` searches titles, folders, executable names and App IDs. The
  funnel and location filters select **All locations**, **In library** or **In game folder**; the
  star limits the list to favourites and the sort menu chooses title, last-played or recently-added
  order.
- **Edit.** **Open profile** opens an INI or JSON file independently of the selected game.
  Press `F2` to rename an entry or use **Change folder…** to relink a moved game. `Delete`
  asks before removing the entry and leaves game files untouched.
- **Play and shortcuts.** **Play** resolves and starts the current mode. **Create desktop shortcut**
  is in the game's menu; the shortcut follows later mode switches and records play history.
  **Refresh metadata** requests fresh artwork and tags.
- **Recover.** Warnings identify a missing folder, missing INI, unreadable file or invalid profile
  and offer the matching action; `F5` reloads after a repair. A damaged library can be restored from
  `library.json.previous`. An interrupted mode move is resolved on the next refresh or launch, or
  reports the pending journal.

### Updates

The primary release window checks GitHub in the background after the library loads, at most
once per 12 hours after a successful check. Startup failures are silent. No checks run for
shortcuts, secondary instances, development bundles or hidden window tests.

Choose **Update** to authorize the displayed version. The [Updater](../SteamShim.Updater/README.md)
downloads and verifies it before asking the launcher to close normally. **Later** keeps the
header indicator. **Skip this version** suppresses automatic prompts for that release.
If the Updater is missing, the notification links to GitHub for manual installation and
hides the **Update** button.
The **Updates** menu opens the updater, checks manually even for skipped versions, or toggles
startup checks. Preferences live in `%LOCALAPPDATA%\SteamShim\updates.json`.

### Update one game folder

Games set to **In library** use the installed SteamShim files directly. For **In game folder**
games, the Launcher compares its local files with the versions it previously copied into
each folder. An amber **Update available** warning appears in the library. Press `F5` to
refresh after changing files outside the Launcher.

![Solar Run selected with an update warning and the Update files button](../../assets/screenshots/launcher-game-update.png)

Close the game, select it and choose **Update files…**. You can also right-click the game
or open **…** and choose **Update SteamShim files…**. Check the folder and file count,
then confirm. This copies the installed loader, shim, overlay and Configurator components
that need updating, including the 32-bit files. It can restore a missing tracked file.

The Launcher leaves `SteamShim.ini`, game data and other games alone. It never copies the
Launcher or Updater into a game folder. It skips untracked files and stops if a tracked
file has been edited or is newer than the installed version. A manual copy that already
matches the installed file is left in place. If the set of files changes while the
confirmation is open, review the update again. If a file is locked, close the program
using it and try again.

An update creates `library.json.runtime-<gameId>` next to the library before changing files.
The Launcher prepares missing files under temporary `.repair` names so a manual copy
made during the repair stays in place. It saves the update ID and file hashes together
in the library. On the next library load or launch, it restores the old files if the
library commit failed, or finishes removing backups if the commit succeeded. If a file
or backup has changed, **Interrupted update** appears on the affected game. Keep the
journal, backups and any `.repair` files, check the folder, then select **Try again**.
Other games remain available. If the journal cannot be resolved because the game folder
moved or the library reference changed, right-click the game and choose **Discard update
recovery…** to forget the journal. Receipts for files that still match the interrupted
update's target are reconciled, while files that match neither the old nor the new state
are untracked; game files, backups and `.repair` files stay in place for inspection.

### Command line

| Argument | Behaviour |
| --- | --- |
| `--play=<id>`, `--play <id>` | Launches library record `id`. With a listening launcher, the request goes through its named pipe and this process exits; otherwise it starts the game through the loader without opening a window. Invalid IDs are not treated as a play request. |
| `--ui-check` | Hidden self-check used by the publisher and tests: temporary library, build identity, window and dialog layout, and no diagnostic log. |
| `--ui-check-instance <GUID>` | Test-only variant with isolated instance-mutex and activation-event names; it does not open a play pipe. `<GUID>` must be 32 hex digits (`N` format). The first process waits for activation; a second with the same GUID exits with code 12. |

## Dependencies

- [SteamShim.Shell](../SteamShim.Shell/README.md) for the editor, dialogs, window chrome and public
  store client; it brings [SteamShim.Common](../SteamShim.Common/README.md) for INI files, atomic
  writes and path helpers.
- Avalonia through [Desktop.props](../../build/Desktop.props) with Win32, Skia and HarfBuzz; the
  executable is self-contained NativeAOT for `win-x64`. Windows also provides the named mutex and
  pipe, shell-link, message-box and foreground-window APIs.
- The loader and shim are runtime inputs, not project references: managed launches need the runtime
  set beside the launcher, standalone launches need it in the game folder. See
  [SteamShim.Loader](../SteamShim.Loader/README.md) for loader arguments and the runtime INI.

## Build and test

Run from the repository root with the SDK selected by [global.json](../../global.json):

```powershell
./steam.ps1 desktop -Application Launcher
./steam.ps1 desktop
./steam.ps1 test -Quick
pwsh -File tests/Check-Desktop.ps1
```

The first command stages the executable, runs the hidden window and build-identity checks, and
installs it at `artifacts/bin/SteamShim.Launcher/Release/net11.0/SteamShim.Launcher.exe`.
Without `-Application`, `desktop` publishes all three applications. Shared publish settings, single-file
NativeAOT output and staging are described in the [Shell guide](../SteamShim.Shell/README.md); the
[build guide](../../build/README.md) covers packaging and the release layout. A release contains
all three desktop EXEs and the loader/runtime set when their publishes succeed. `-SkipGui` or a failed
publish without `-Strict` omits all three. The development bundle keeps the loader and DLLs in
`bundle\`.

`test -Quick` runs the desktop staging checks and the Shell and Launcher suites (`dotnet test
tests/Desktop.slnf -c Release` runs the suites directly). After publishing, the full
`tests/Check-Desktop.ps1` also checks each executable in isolation, rejects a mismatched build ID
and verifies the launcher's single-instance handoff. The [test guide](../../tests/README.md) maps
the suites.

## Related documentation

- [Solution overview](../../README.md)
- [SteamShim.Shell](../SteamShim.Shell/README.md) – shared editor, dialog, window and store services
- [SteamShim.Configurator](../SteamShim.Configurator/README.md) – standalone profile editor
- [SteamShim.Loader](../SteamShim.Loader/README.md) – loader arguments and the runtime INI
