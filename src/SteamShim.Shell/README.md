# SteamShim desktop applications

The Windows x64 desktop applications manage local profiles and the game library. Both applications include their runtime and graphics libraries. Copy `SteamShim.Launcher.exe` or `SteamShim.Configurator.exe` to run it on its own.

Both apps use the Windows Segoe UI font. Skia renders through the Windows OpenGL driver (WGL) with a software fallback, so the executables can omit ANGLE and the embedded Inter fonts. Hardware acceleration depends on the display driver. Skia and HarfBuzz remain statically linked.

| Window | Minimum | Default | Maximum |
| --- | --- | --- | --- |
| Launcher | 880 × 580 | 1120 × 754 | 1440 × 960 |
| Configurator | 880 × 600 | 1040 × 744 | 1280 × 960 |
| Add game | 800 × 660 | 980 × 720 | 1280 × 960 |
| Store search for App IDs and DLC | 580 × 460 | 740 × 600 | 1040 × 850 |
| About | 420 × 200 | Fits content | 420 × 320 |
| Rename game | 440 × 220 | Fits content | 440 × 300 |
| Unsaved changes | 420 × 160 | Fits content | 420 × 240 |
| Messages and confirmations | 500 × 168 | Fits content | 500 × 460 |

Dimensions are in logical units. Both limits adjust to the current monitor's work area and display scaling. None of the application windows can be maximized. The first four windows support resizing from their edges. Add game shows only the close button in its title bar. The launcher, configurator and store search keep their minimize and disabled maximize buttons. The smaller dialogs have a fixed width and adjust their height to the content. Windows manages the native file and folder pickers.

The launcher allows one window per Windows user and session. A second launch signals the existing window, which restores itself if minimized and requests focus. A desktop shortcut starts the game through the launcher instead of linking the game executable. If a launcher window is open, that window handles the request; otherwise the launcher resolves the current profile and starts the game without opening a window. The separate configurator can run in multiple windows. Select the information icon or press **F1** for the version and short build ID. Hover over the version for the full build ID. Press **Esc** or select **×** to close the dialog. The two applications use the same version from [Desktop.props](../../build/Desktop.props).

The launcher loads the library in the background. It reuses the parsed document while the file remains byte-identical and hands out separate copies for editing. On a storage error, refresh the library before trying another change.

Closing the launcher cancels queued work and discards late results from reads already in progress. A running library write or recovery operation finishes before the window closes. Changing the selected game cancels the previous details request.

Use **Ctrl+F** to search by title, folder, executable or App ID. After a short pause, the launcher checks profiles in game folders in the background, including games you have never selected. The **In library** filter skips this search of game folders. Clearing or changing the query cancels the previous search.

Use the star below the search box to show only favorites. The funnel filters games by where their settings are saved. Select **All locations** or click the **×** on the active location to remove that filter while keeping your search and favorites selection.

The **×** button and **Esc** in the search box clear only the search text. **Clear filters** resets the search, favorites filter and location together, keeping the sort order. An empty result preserves the last selected game for when you clear the search or restart the launcher.

Position and size are saved separately in `%LOCALAPPDATA%\SteamShim\desktop-launcher.json` and `desktop-configurator.json`. The launcher also remembers the selected entry and sort order. Window sizes use logical units and positions use screen pixels. If a monitor disappears, the window returns to an available display.

## Library actions and artwork

- In **Add game**, review the executable, library title and Steam App ID under **Game details**. **Find App ID** opens the same search as the Configurator. The reset arrows restore detected values. **Scan results** shows the details of the folder scan.
- The **DLC** tab lists names and IDs from the local profile. **Fetch DLC** merges store results and keeps existing choices by ID. Entries start checked. Use **Ctrl+F** to filter by name or ID and **Esc** to clear the filter. With a filter, the selection buttons affect only visible rows. Clear the filter and choose **Clear all** to add the game without DLC entries. Saving updates the proposed library entry and leaves the original INI untouched.
- Drag one or more local folders into the launcher or press **Ctrl+O**. The launcher checks the current library before adding folders. A folder already in the library is selected without creating a duplicate. If another window removed the game, you can add its folder again immediately.
- Use the star next to **Game settings** or **Pin to favorites** to keep a game at the top. The sort menu below the search box offers **Title (A–Z)**, **Title (Z–A)**, **Last played** and **Recently added**. The order applies separately to favorites and other games. Games with no play history appear last within each group when sorting by last played.
- **Open profile** opens an INI or JSON file. **Game settings** edits the selected game's profile. Double-clicking an entry or pressing **Enter** in the list or library search performs no action. Press **F2** to rename and **Delete** in the list to request removal. Removing an entry requires confirmation. If the record changes during confirmation, review the updated entry and confirm again.
- Choose **Create desktop shortcut** from the right-click or three-dot menu to create a shortcut that asks the launcher to start the game. The shortcut uses the current settings, launch options and loader for managed (**In library**) and standalone (**In game folder**) games. It keeps working after switching modes and records the play history. The shortcut uses the same icon as the library tile: the community icon when available, then the game executable icon, then the cover artwork. Converted game icons are cached under `%LOCALAPPDATA%\SteamShim\Games\<RealAppId>\ShortcutIcons`. Existing shortcuts are kept. Create a new shortcut if you move the launcher or remove and re-add the game.
- Right-click an entry or use the three-dot menu to rename, relink a moved folder, copy a path, open Explorer or refresh metadata. Relinking leaves files in place. In a saved managed profile, absolute paths below the previous game folder follow the new folder. External paths keep their values. Standalone profiles are read from the new location.
- The banner shows when you last played the selected game. Hover over the date to see the exact local date and time.
- **About the game** shows the cover, up to three lines of the English Steam description and up to four community tags. Hover over the description to read the full text. Store, Community, Guides and SteamDB open in the default browser. A positive Steam App ID in the selected profile enables the links and lookup.
- **Quick settings** edits the same profile as the Configurator. **Steam overlay** and **Language** changes save immediately. **Launch options** save on Enter or when the field loses focus. Automatic refresh keeps your draft. If another editor changes the same text, the launcher pauses saving and shows a warning. Copy your draft if you want to keep it, then press Esc to load the saved text. If you switch games with outstanding drafts, the launcher asks before discarding them on exit.
- Expand **Game details** to switch **Settings location** between **In library** and **In game folder**, check the Steam App ID and executable, or copy and open the game folder. The header shows the current location and architecture even when collapsed. Warnings stay visible below the banner.
- Every five seconds the active launcher checks the library and profile files. It detects external library repairs even while displaying a load error. It checks the library and recently changed profiles by content because rapid writes can share both timestamps. For settled INIs on NTFS, the launcher checks metadata between periodic content checks. Unchanged INIs reuse their parsed details. Press **F5** to clear that cache and refresh the library.
- A warning offers **Change folder…** for a missing game folder, **Open folder** for a missing INI and **Try again** for a file access failure. For an invalid INI, review the error and use **Edit in Notepad**. Save the corrected file and press **F5** or wait for the next refresh.
- Visible entries use the Steam Community icon. If it is unavailable, the launcher tries the executable's Windows icon, then the Steam cover and finally the game's initial. The selected game uses a separate cover and banner. For uncached icons the launcher requests the icon hash from `api.steampowered.com` by App ID and region. All artwork comes from `shared.fastly.steamstatic.com`. No local paths, account credentials or Steam client cache are used.
- The launcher caches compressed images in memory (96 entries, 24 MiB) and stores JPEGs in `%LOCALAPPDATA%\SteamShim\Games\<AppID>\Artwork` as `cover.jpg`, `hero.jpg` and `icon.jpg`. An image placed in the folder during an automatic download takes priority.
- The launcher requests the selected game's public store details and tag preview from `store.steampowered.com` by App ID and region. It keeps up to 256 descriptions and tag lists in memory for instant switching and caches them in `%LOCALAPPDATA%\SteamShim\Games\<AppID>\Metadata\<country>.json` across restarts. After seven days, the launcher shows the saved data while checking for updates. If Steam supplies no community tags, the launcher uses previously saved tags or store genres and features.
- **Refresh metadata** requests a new community icon, cover, banner, description and tags, even when cached. Failed downloads leave the last usable data in place. F5 refreshes the library and profiles without forcing new downloads.
- When trimming the disk cache to 192 MiB across all games, the launcher removes the oldest downloads first. Each candidate must have a matching SHA-256 record under `Artwork\.steamshim-artwork-v1`. Older images without a record remain usable until refreshed. Untracked or manually replaced files may leave the folder above the target size.

## Configurator

The header shows the selected game or file. The footer shows the storage mode, file path and unsaved changes. Use **Ctrl+F** and type a setting name. Choose a result with **↑** or **↓** and press **Enter** to focus it. Press **Esc** or click outside the results to dismiss the search.

The language list keeps existing custom language values. Amber markers identify edited fields and sections. Invalid IDs and duplicate DLC rows show an inline message. The curved arrow restores an individual default. Copy and folder buttons act on the displayed path. **Ctrl+O** opens a profile, **Ctrl+S** saves and **Ctrl+Shift+S** saves a copy.

Leave **Watch interval** and **Linger after exit** blank to use the loader defaults (25 ms and 5 s). Entering a default value or resetting the field keeps the override out of the profile.

Hover over an interface switch for a description. Its reset button turns just that switch off. The arrow on a DLC row restores its ID and name to the last saved values. A new row uses the values it had when added. Resetting a row leaves the other entries in place.

## Profiles

The editor and Core share [one INI reader](../SteamShim.Common/IniReader.cs). Core keeps a table of values. The editor retains the original lines, comments and encoding. Both read the last value of a repeated key. Resolve duplicate keys before editing a file. The editor normally keeps the file's encoding. In a Windows-1252 file, removing a single character can make the remaining bytes look like UTF-8. In that case the editor writes UTF-8 with a byte order mark to preserve the text across subsequent opens.

Leave **Data directory** blank to use `%LOCALAPPDATA%\SteamShim\Games\<RealAppId>`. The editor shows the default for a valid App ID. **Open in Explorer** expands only a leading `%LOCALAPPDATA%` component. Relative data paths start in the INI directory or, for managed profiles, the game directory. Copy retains an explicit value and uses the resolved default for an empty field. Clearing the data directory stores an empty override, so the default applies again. Existing files stay in place.

- **In library** saves the profile in the game's entry in `%LOCALAPPDATA%\SteamShim\library.json`. The library and editor read the saved profile settings first and use the embedded INI and library metadata when no settings have been saved yet. Search and artwork use the same App ID and executable shown by the editor.
- **In game folder** reads and saves `SteamShim.ini` in the selected folder. The library retains the entry and storage mode. When selecting a game, the launcher reads the profile details in the background.
- If a folder occupies the expected INI path, the library shows a warning and disables quick edits for that profile.
- Resetting the last supported Standalone value leaves a default language setting so the launcher can still read the profile. For a game opened from the library, **Open in Explorer** resolves other relative paths against the game folder when there is no absolute installation directory. Copy keeps the displayed value.
- Switching modes requires confirmation. Changing the game INI while the question is open cancels the move. Before a file is replaced or removed, the editor saves a copy in `%LOCALAPPDATA%\SteamShim\ProfileBackups` with the game ID and the move’s unique ID in the filename. Only fields supported by this editor move into the managed profile. Original comments and other INI fields remain available in the backup.
- **Restore backup** is available when the library is missing or damaged and a previous snapshot exists. Review the game count before confirming. A successful restore clears the query and mode filter so all restored games are visible. See [library recovery](../../README.md#library-recovery).
- The library and recovery preview both reject unknown file versions and profile modes. Use a compatible launcher to open a newer file.
- When two windows edit the same INI or `.json` profile, saving an outdated copy shows a conflict. Use **Save as** to keep your edits in a separate file before reopening the original.
- When you omit the extension, the Configurator appends `.ini`. If that creates a different destination that already exists, select the full filename explicitly to replace it.
- If an INI section header is incomplete, fix the square brackets before editing or changing modes. The warning protects settings that would otherwise be read under the wrong section.
- A mode switch records a temporary `library.json.profile-move` journal. Other library edits pause until the move is complete. After an interruption the launcher compares the saved mode and the file fingerprints. It finishes a committed move or rolls back an unfinished move. Before removing the original it verifies the backup and recreates a missing copy from the original if available. A changed backup or profile stops recovery and leaves the journal in place. Keep all copies and check the files before refreshing the library.

## Catalog and editing

Under **Steam Fix**, both **Steam App ID** and **Fake App ID** have a **Find App ID** button. The search starts with that field’s current value. Search by game title or ID. A selection updates only the field named in the dialog title. Cancel leaves both fields unchanged.

**Find DLC** accepts a DLC name, a game title or an ID. An exact game title or a game ID opens its add-on list. Public Steam searches send the query or ID and regional country code. Results depend on the catalog available in that region.

Identical requests share an in-flight lookup. Canceling the last waiting request stops the transfer. Public results are cached in memory for two minutes with limits of 32 responses and 8 MiB of response data. Transient errors allow one short retry within the original timeout. A server rate limit or an explicit retry delay prevents the automatic retry.

**Find DLC** keeps your selections as you filter. **Select visible** selects only the current results. Entries already in your profile are disabled. **Add selected** appends the new entries.

**Add all DLC** replaces the list with the public catalog for the App ID entered under **Steam Fix**. Saving preserves the new order. **Clear all** requires confirmation. **Undo** restores the previous list before the next list edit or save. **All interfaces** changes the selection for the entire profile. Use **Save** to keep changes. These operations only edit profile data. They do not install content, modify licenses or launch games.

## Project layout

[Configurator](../SteamShim.Configurator/) opens the shared [profile editor](Views/ProfileEditorWindow.axaml) directly. [Launcher](../SteamShim.Launcher/) opens the same window for a selected library entry. Both programs use the same [view model](ViewModels/ProfileEditorViewModel.cs), [profile format](Profiles/), [store search](Store/), [window controls](Desktop/Controls/) and [styles](Themes/).

Launcher owns its [views](../SteamShim.Launcher/Views/), [view models](../SteamShim.Launcher/ViewModels/) and [library services](../SteamShim.Launcher/Library/). [GameProfiles](../SteamShim.Launcher/Library/GameProfiles.cs) supplies the editor with a profile and, for managed entries, a save callback. Shell has no project reference to either application.

The [Launcher entry point](../SteamShim.Launcher/Program.cs) and [Configurator entry point](../SteamShim.Configurator/Program.cs) each create their own main window. The [shared Avalonia application](Desktop/DesktopApplication.axaml) loads the theme for both. Each project builds one Windows x64 executable. Build both with `dotnet build SteamShim.sln -c Release`. Use the publish script below for the standalone files.

## Local checks

Use the SDK selected by [global.json](../../global.json). A system SDK can be used without the optional local `.dotnet` directory. The directory can be a junction pointing outside the checkout.

Run `pwsh -File steam.ps1 desktop` from the repository root to publish both self-contained applications. Use `-Application Launcher` or `-Application Configurator` to build one. The script stages each executable next to its release path, checks the build ID and a hidden test window, and replaces the previous executable after the checks pass. Exit the running application before publishing.

[DesktopSupport.ps1](../../build/DesktopSupport.ps1) resolves the output paths through MSBuild and runs the same version and window checks during publishing and isolated testing. If desktop publishing fails during a release, `release.ps1` skips both GUI files and reports a warning.

The publisher holds an exclusive `.desktop-<id>.owner` file while it uses the matching folder. It cleans its temporary output on success or failure. After an abrupt termination, the next publish for that application retries cleanup. Active, unmarked and linked directories are left alone. SDK compilation intermediates remain reusable. Byte-identical executables still pass through the window check and keep their original timestamps. Release builds fold identical methods and omit managed stack trace data and EventSource tracing. Use Debug builds for detailed diagnostics.

Desktop publishing compresses both NativeAOT executables with the repository's [UPX 5.3.1](../../dependencies/UPX/dependency.json) tool. The default mode reduces each executable by about 60% and adds roughly 0.1 s to the first visible window. Setting `PublishLzmaCompressed=true` reduces them by about 66% but adds roughly 0.5 s. Set `PublishAotCompressed=false` to publish uncompressed binaries.

Run the [desktop checks](../../tests/QUALITY.md#desktop-applications) after publishing. The checks use temporary data and compare the build IDs to the current source files.

Normal desktop sessions record diagnostic codes in `%LOCALAPPDATA%\SteamShim\desktop.log`. Library, folder and artwork failures share the same format. Entries contain a UTC timestamp, build label, operation, exception type and error code. Paths, search terms, profile contents and normal cancellations stay out of the log. The file restarts when it exceeds 256 KiB.
