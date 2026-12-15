# SteamShim desktop applications

The Windows x64 desktop applications manage local profiles and the game library. Both applications include their runtime and graphics libraries. Copy the corresponding `.GUI.exe` to run it on its own.

| Application | Minimum | Default | Maximum |
| --- | --- | --- | --- |
| Launcher | 880 × 580 | 1120 × 754 | 1440 × 960 |
| Configurator | 800 × 580 | 1040 × 744 | 1280 × 960 |

Dimensions are in logical units. Windows display scaling affects the actual pixel size. Resize with the window edges. The maximize button stays visible and disabled.

The launcher allows one window per Windows user and session. A second launch signals the existing window, which restores itself if minimized and requests focus. The separate configurator can run in multiple windows. Both title bars show the version and the first eight characters of the build ID. Hover over the label for the full ID.

The launcher loads the library in the background. It reuses the parsed document while the file remains byte-identical and hands out separate copies for editing. On a storage error, refresh the library before trying another change.

Use **Ctrl+F** to search by title, folder, executable or App ID. After a short pause, the launcher checks standalone profiles in the background, including games you have never selected. It reads the executable and App ID from the game folder’s INI. Clearing or changing the query cancels the previous search.

## Profiles

- **Managed** saves the profile in the game's entry in `%LOCALAPPDATA%\SteamShim\library.json`.
- **Standalone** reads and saves `SteamShim.ini` in the selected folder. The library retains the entry and storage mode. When selecting a game, the launcher reads the profile details in the background.
- Switching modes requires confirmation. Before a file is replaced or removed, the editor saves a copy in `%LOCALAPPDATA%\SteamShim\ProfileBackups`. Only fields supported by this editor move into the managed profile. Original comments and other INI fields remain available in the backup.
- **Restore backup** is available when the library is missing or damaged and a previous snapshot exists. Review the game count before confirming. See [library recovery](../../README.md#library-recovery).
- When two windows edit the same INI or `.gui.json` profile, saving an outdated copy shows a conflict. Use **Save as** to keep your edits in a separate file before reopening the original.
- A mode switch records a temporary `library.json.profile-move` journal. After an interruption the launcher compares the saved mode and the file fingerprints. It finishes a committed move or rolls back an unfinished move. If the files have changed independently, it stops and keeps the journal for a retry. Existing backup retention is unchanged.

## Catalog and editing

**Find App ID** searches for games. **Find DLC** accepts a DLC name, a game title or an ID. An exact game title or a game ID opens its add-on list. Public Steam searches send the query or ID and regional country code. Results depend on the catalog available in that region.

Identical requests share an in-flight lookup. Canceling the last waiting request stops the transfer. Public results are cached in memory for two minutes with limits of 32 responses and 8 MiB of response data. Transient errors allow one short retry within the original timeout. A server rate limit or an explicit retry delay prevents the automatic retry.

**Find DLC** keeps your selections as you filter. **Select visible** selects only the current results. Entries already in your profile are disabled. **Add selected** appends the new entries.

**Add all DLC** replaces the list with the public catalog for the App ID entered under **Steam Fix**. Saving preserves the new order. **Clear all** requires confirmation. **Undo** restores the previous list before the next list edit or save. **All interfaces** changes the selection for the entire profile. Use **Save** to keep changes. These operations only edit profile data. They do not install content, modify licenses or launch games.

## Local checks

Use the SDK selected by [global.json](../../global.json). A system SDK can be used without the optional local `.dotnet` directory. The directory can be a junction pointing outside the checkout.

Run the [desktop checks](../../tests/QUALITY.md#desktop-applications) after publishing. The checks use temporary data and compare the build IDs to the current source files.

Normal desktop sessions record diagnostic codes in `%LOCALAPPDATA%\SteamShim\desktop.log`. Entries contain a UTC timestamp, build label, operation, exception type and error code. Paths, search terms and profile contents stay out of the log. The file restarts when it exceeds 256 KiB.
