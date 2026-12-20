# SteamShim.Shell

SteamShim.Shell is the shared Avalonia library behind SteamShim's Windows x64 desktop applications.
It supplies the profile editor, the profile file model, dialogs, window chrome and placement,
diagnostic logging and keyless Steam store search. It builds no executable:
[SteamShim.Launcher](../SteamShim.Launcher/README.md),
[SteamShim.Configurator](../SteamShim.Configurator/README.md) and
[SteamShim.Updater](../SteamShim.Updater/README.md) own the entry points and host the
library.

## Role

- **Profile editing.** One editor view model and window for Launcher and Configurator, including validation,
  reset controls, settings search, App ID lookup and DLC editing.
- **Profile files.** Typed preferences over the shared INI reader, with lossless INI round-trips,
  JSON preference files, encoding preservation and changed-file detection.
- **Desktop behaviour.** Application startup, shared window chrome and styles, window placement,
  file and folder pickers, confirmations, the unsaved-changes prompt and the diagnostic log.
  The three apps use `AppTitle` inside `WindowHeader`. Dialogs use `WindowHeader` with the
  `dialog` class, which shows the window title and a close button. Native file pickers keep
  the Windows title bar.
- **Store lookups.** Public Steam store search for game titles, App IDs and DLC lists. No key,
  cookie or Steam account is used.
- **Build verification support.** A hidden self-check that the desktop publisher runs to verify a
  built executable's identity and window layout.

Shell ends at the editor boundary. It does not own the game library, `library.json`, its backup or
its settings-move journal; those are [SteamShim.Launcher](../SteamShim.Launcher/README.md) services,
as are launching, runtime deployment, artwork and metadata caches. When a host edits a
library-managed profile, Shell calls the save callback that the host supplied. Shell never reads or
writes `library.json` itself.

## Architecture

| Area | Code | Responsibility |
| --- | --- | --- |
| Profiles | `Profiles/` | `Preferences` (typed settings) and `Profile` (open, validate and save an INI or JSON profile). |
| View models | `ViewModels/` | `ProfileEditorViewModel` for draft state and commands, `AddOnEditor` for DLC rows and undo, and small observable/command helpers. |
| Views | `Views/` | `ProfileEditorWindow`, `ProfileEditorView`, `StorePicker`, `EditorDialogs`, `UnsavedChanges` and `WindowHeader`. |
| Desktop | `Desktop/` | `DesktopApplication`, `DesktopSession`, `DesktopWindow`, `DesktopInfo` and small shared controls. |
| Store | `Store/` | `PublicStoreClient` and `StoreSearch` for public Steam store data. |
| Themes | `Themes/` | Shared `Desktop.axaml` and `Editor.axaml` styles. |

### Profiles and editing

`ProfileEditorViewModel` holds one draft `Preferences` and exposes validation errors, per-section
dirty flags and the Open, Save, Save As and reset commands. `ProfileEditorView` lays out the six
tabs (Launch, Emulation, Stealth, Injection, Interfaces and DLC), the settings search, path buttons
and DLC controls. `AddOnEditor` owns DLC rows, their last-saved values and undo; `StorePicker` fills
in App IDs and DLC catalog results. The editor writes only keys it understands, so unrelated
sections, keys, comments and line endings survive an edit.

`Profile` opens either an INI document or a `.json` preferences file. INI files go through the
shared [SteamShim.Common](../SteamShim.Common/README.md) reader and writer, which preserve the
original text outside the edited values. Read-only lookups use the last value of a repeated key, but
editing rejects duplicate keys, incomplete section headers and other malformed structures rather
than guessing around. The file's encoding is normally kept. In the one ambiguous case where an edit
turns the remaining bytes of a Windows-1252 file into valid UTF-8, the editor writes UTF-8 with a
byte order mark so a later open does not reinterpret the text. `Preferences` normalizes blank
`PollMs` and `Linger` to the loader defaults and keeps those defaults out of saved INI files.

Saving to the same file is conflict-checked. `AtomicFile.SaveDocument` holds a per-document OS mutex
and compares the bytes on disk with the snapshot last read before replacing it; a changed file
produces a conflict instead of an overwrite. Saving a copy writes a separate file, and that editor
is then detached from the host's record. When Save As is given a name without an extension, the
editor appends `.ini` and refuses to replace a different file that happens to already have that
name.

Shell only displays the settings location that its host attached: **In library** for a
library-managed profile with a host save callback, **In game folder** for a profile attached to a
game-folder INI, or **Local profile** for a plain, unattached file. Deciding between those locations,
moving settings, backing up an INI and deploying or removing runtime files all belong to Launcher.

### Desktop services

`DesktopApplication.Configure` creates the Avalonia application and loads the shared theme; the host
supplies the callback that makes its main window. `DesktopSession.Run` starts the classic desktop
lifetime, publishes the version and generated build ID through `DesktopInfo`, and implements the
hidden `--ui-check` path used by the publisher. In check mode it can compare `STEAMSHIM_TEST_BUILD`
with the executable's own build ID, suppresses disk logging and runs the host's layout checks with
hidden windows.

`DesktopWindow` applies a window's minimum and maximum sizes to the current monitor's work area,
disables maximizing, clamps a restored position to an available display and saves placement in
`desktop-<name>.json` under the SteamShim local-data root. It stores widths and heights in logical
units, positions in pixels, and optionally the selected entry and sort order. The host's XAML
defines the actual bounds. `WindowHeader` and the shared styles provide the caption area, buttons
and common control styling; `DesktopWindow` also provides the About dialog, path copy/open actions
and transient notices.

`ProfileEditorWindow` always uses the `configurator` placement key, so Launcher's game-settings
window and the standalone Configurator share `desktop-configurator.json`. Launcher's main window
uses `desktop-launcher.json`.

`DesktopInfo` keeps the version, short build label and full build ID. `DesktopInfo.Record` appends
timestamp, build label, operation, exception type and error code to
`%LOCALAPPDATA%\SteamShim\desktop.log`; it deliberately leaves out paths, search text, profile
values and cancellation messages, and restarts the file when it exceeds 256 KiB. `ReportAsync`
records the failure and then shows the host's error dialog. Cancellation is not logged and shows no
dialog; a stopping request also suppresses the dialog.

### Store access

`StoreSearch` reads public Steam endpoints: search suggestions come from `api.steampowered.com`, and
app details and DLC lists from `store.steampowered.com`, through `PublicStoreClient`. It searches
for games by title or numeric App ID, fetches an app's DLC list, and resolves a DLC name or ID.
Requests are keyless and stateless: no cookies or Steam login are used, the response language is
English, and the regional code comes from the current region (falling back to `US`). Identical
requests in flight share one transfer. Completed responses are cached in memory for two minutes, up
to 32 responses and 8 MiB of content; the HTTP timeout is 15 seconds. One short retry, inside the
original deadline, is made for HTTP 408, 500, 502, 503 or 504 without `Retry-After`, or for a
connection error or ended response; timeouts and other request errors are not retried. A server
rate limit or `Retry-After` suppresses the automatic retry.

The store is only a source of values for the editor's fields. Applying an App ID or DLC list changes
local profile data; it does not install content, edit licenses or launch anything.

## Dependencies

- [SteamShim.Common](../SteamShim.Common/README.md) for INI documents, schema and value rules,
  atomic file writes, data-directory resolution and `%LOCALAPPDATA%` paths.
- Avalonia 12.2.2 with the Fluent theme. The host applications add Avalonia.Win32, Skia and HarfBuzz
  through [Desktop.props](../../build/Desktop.props); Skia and HarfBuzz are statically linked into
  each published executable.
- All three desktop applications reference Shell. Shell's internals are
  visible to Launcher, Configurator, Updater, SteamShim.Launcher.Tests and SteamShim.Shell.Tests. Shell is a
  shared implementation for these hosts, not a published API; a new host needs an explicit reference
  and the same access to internals.

## Usage

Hosts compose the library rather than derive from it:

1. A host is a WinExe that imports [Desktop.props](../../build/Desktop.props) and
   [Desktop.targets](../../build/Desktop.targets) and references Shell. Its `Program` configures
   Avalonia through `DesktopApplication.Configure`, calls `DesktopSession.Run` with the generated
   version and build ID, and keeps any command line or single-instance policy of its own.
2. For editing, create a `ProfileEditorViewModel` and display it in a `ProfileEditorWindow`. The
   window attaches `EditorDialogs` and the unsaved-changes guard. Configurator starts with an empty
   model and opens files from there; Launcher passes a profile prepared for the selected library
   entry.
3. A plain file profile comes from `Profile.Open`; a library-managed profile comes from Launcher
   with a save callback. A host that stores profiles in its own model adds the transaction, backup
   and recovery around that callback.
4. The host defines its window bounds and app-specific screens. Shell supplies the shared dialogs,
   styling and placement, but leaves library, scanning, launch, artwork and shortcut behaviour to
   the host.

The smallest host is [SteamShim.Configurator](../SteamShim.Configurator/README.md).
[SteamShim.Launcher](../SteamShim.Launcher/README.md) shows the larger composition, including a
library window that opens the same editor.

## Build and test

Shell has no publish command or executable of its own. Building it directly is only a compile step;
the supported build publishes all three hosts:

```powershell
./steam.ps1 desktop
./steam.ps1 desktop -Application Launcher
./steam.ps1 desktop -Application Configurator
./steam.ps1 desktop -Application Updater
```

[Publish-Desktop.ps1](../../build/Publish-Desktop.ps1) stages a single-file output, then calls
`Invoke-DesktopWindowCheck` from [DesktopSupport.ps1](../../build/DesktopSupport.ps1). That starts
the candidate with `--ui-check`, verifies the build ID generated by
[Desktop.targets](../../build/Desktop.targets) and runs the hidden window checks before replacing
the previously verified executable. [DesktopStage.ps1](../../build/DesktopStage.ps1) keeps each
publish in an owned staging folder and cleans abandoned ones. Release publishes self-contained,
trimmed NativeAOT single-file `win-x64` executables; Desktop.targets also applies the repository UPX
tool to them (`PublishLzmaCompressed=true` selects the slower, smaller LZMA mode;
`PublishAotCompressed=false` disables compression).

Run the checks from the repository root with the SDK selected by [global.json](../../global.json):

```powershell
./steam.ps1 test -Quick
dotnet test tests/Desktop.slnf -c Release
pwsh -File tests/Check-Desktop.ps1
```

`-Quick` runs the desktop staging checks and the Shell and Launcher test projects. The full
`Check-Desktop.ps1` adds benchmarks and, after publishing, an isolated window check of each
executable, rejection of a mismatched configuration's build ID and the Launcher single-instance
check. The [test guide](../../tests/README.md) maps the suites. Build scripts and release layout are
described in the [build guide](../../build/README.md).

## Related documentation

- [Solution overview](../../README.md)
- [SteamShim.Launcher](../SteamShim.Launcher/README.md) – library, launch, storage and recovery
- [SteamShim.Configurator](../SteamShim.Configurator/README.md) – standalone editor host
- [SteamShim.Common](../SteamShim.Common/README.md) – INI, atomic writes and paths
- [SteamShim.Loader](../SteamShim.Loader/README.md) – runtime INI and loader options
- [Tests](../../tests/README.md) and [build scripts](../../build/README.md)
