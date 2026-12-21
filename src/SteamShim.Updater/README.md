# SteamShim Updater

Open **SteamShim.Updater.exe** in an extracted Windows release to see the installed version,
latest stable version, download size and release notes. The updater can run even if the
launcher is missing. **Update now** downloads the newer release. **Verify & repair** downloads
the same release and replaces missing or changed program files. Clear **Launch SteamShim when
finished** to leave the launcher closed.

![Updater showing sample release notes, versions and package size](../../assets/screenshots/updater.png)

The screenshot uses an example release. **Check again** refreshes the release details.
The folder button opens the installation shown below the notes. When a release cannot be
used, the window explains why and hides the install controls.

## Release notes

The **Release notes** panel displays the description of the
[latest stable GitHub release](https://github.com/Lizzaran/SteamShim/releases/latest).
Choose **View on GitHub** to open that release with its original formatting and downloads.

## Update approval

Only a button click in the updater or an explicit **Update** in the launcher authorizes a
package download. A launcher approval covers one version. A different release requires
another click. The updater never terminates games or editors. Close anything locking
program files, then use **Retry installation**. Use a writable installation folder and a
non-elevated account.

## What changes

The updater runs a checked copy of itself from `%LOCALAPPDATA%\SteamShim\Updates`. It
updates the three desktop applications and both sets of loader and runtime files in the
original release folder. It preserves any existing `SteamShim.ini`, creates a missing
template, and leaves other files alone. Managed games use that central runtime. To refresh
a standalone game, use [Update files… in the Launcher](../SteamShim.Launcher/README.md#update-one-game-folder)
after updating the central installation.

The updater downloads the release ZIP from GitHub and checks its size, exact file set and
file sizes. It computes a SHA-256 hash for every file before installing anything. Files
are replaced individually with same-volume backups. A failed operation rolls back. After
an interruption, open the updater and choose **Restore files**. Recovery stops if a file
no longer matches either recorded hash. Keep the hidden journal and backups until recovery
succeeds. Updates do not require a signed package or a signing key.

## Publishing updates

1. Set `Version` in `Directory.Build.props` to a new stable `X.Y.Z`. Run
   `./release.ps1 -Zip -Strict`. This produces `release/SteamShim-X.Y.Z-win.zip`; no
   signing key or manifest is needed.
2. Create a GitHub release tagged `vX.Y.Z`, upload `SteamShim-X.Y.Z-win.zip`, and mark it
   latest. The release description supplies the notes shown in the updater.

Users of releases predating the Updater need to extract the first new release manually.

## Development

`./steam.ps1 desktop -Application Updater` publishes just this NativeAOT application.
`--check` checks metadata without a window and returns 0 for current, 1 for an available
update or 2 for a check failure. `--ui-check` runs the offline window checks.
The development `bundle\` layout and SDK apphost directories cannot be updated in place.

Run `./test.ps1 -Quick` for the desktop suites, `./tests/Check-Build.ps1` for package assembly
and `./tests/Check-Desktop.ps1 -SkipBenchmarks` after publishing all three apps.
