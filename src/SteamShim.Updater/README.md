# SteamShim Updater

Open **SteamShim.Updater.exe** in an extracted Windows release to see the installed version,
latest stable version, download size and release notes. The updater can run even if the
launcher is missing. **Update now** downloads the newer release. **Verify & repair** downloads
the same release and replaces missing or changed program files. Clear **Launch SteamShim when
finished** to leave the launcher closed.

![Updater showing sample release notes, versions and package size](../../assets/screenshots/updater.png)

The screenshot uses an example release. **Check again** refreshes the release details.
The folder button opens the installation shown below the notes. When a release cannot be
verified, the window explains why and hides the install controls.

## Release notes

The **Release notes** panel displays the description of the
[latest stable GitHub release](https://github.com/Lizzaran/SteamShim/releases/latest).
Choose **View on GitHub** to open that release with its original formatting and downloads.

<details open>
<summary><strong>SteamShim 1.2.0</strong> · 20 December 2026 · Desktop updates and repair</summary>

- Read release notes, compare versions and check download sizes before updating.
- Approve a download, postpone it or skip the release from the Launcher.
- Verify signed packages, repair missing files and restore an interrupted update.
- Refresh a single game folder from the Launcher while preserving its settings.
- Get automatic App ID suggestions for unambiguous Steam Store results.

SteamShim 1.1.0 predates the Updater. The 1.2.0 desktop-only ZIP can check releases
and show their notes. Installing updates and repairing files require a complete
installation with a verification key and a signed release.

[Full changelog](../../CHANGELOG.md#120---2026-12-20)

</details>

<details>
<summary><strong>SteamShim 1.1.0</strong> · 20 December 2026 · Changelog</summary>

### Added

- Support for 91 more historical Steamworks interface versions. The ten interface families
  now cover **101 versions and 3,928 methods**.
- Tools to list, verify, extract and hash all 66 partner SDK archives. A release lockfile
  records the expected SHA-256 digests.
- The `steam.ps1 partner` command for repeatable catalog imports. Failed imports restore
  the metadata, cached headers and generated code.

### Changed

- The importer checks both the requested interface and the handler's source layout before
  using a handler. It skips older declarations when it cannot identify their layout safely.
- The x86 build generates compatibility variants only where needed for newer interface requests.
- All assemblies and desktop applications read their version from `Directory.Build.props`.

### Fixed

- The partner downloader rejects redirects to other sites before sending the session cookie.
- The compatibility check recognizes the rename from `InitiateGameConnection` to
  `InitiateGameConnection_DEPRECATED`.
- Failed SDK imports now restore cached headers for previously registered snapshots too.

### Verification and limitations

Windows checks covered NativeAOT x64 builds, native smoke tests, protocol tests, overlays
and the x86 runtime. The SDK checks covered 66 archives and 68 registered snapshots.
`ISteamRemoteStorage005` still uses dynamic tables, as do unknown and future versions.

[Original release text, installation instructions and ZIP checksum](https://github.com/Lizzaran/SteamShim/releases/tag/v1.1.0)
· [Project changelog](../../CHANGELOG.md)

</details>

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

The updater checks a detached ECDSA P-256 signature over the exact manifest bytes before
fetching the ZIP. It checks the archive length, SHA-256 digest, exact file set, sizes and
individual SHA-256 hashes before installing anything. Files are replaced individually
with same-volume backups. A failed operation rolls back. After an interruption, open the
updater and choose **Restore files**. Recovery stops if a file no longer matches either
recorded hash. Keep the hidden journal and backups until recovery succeeds.

## Publishing updates

1. Before building the first updatable release, run `./build/New-UpdateSigningKey.ps1`
   **once** on the publisher machine. Commit only the generated `build/UpdateSigning.pub`.
   Restrict access to the private PEM at
   `%LOCALAPPDATA%\SteamShim-Release\update-signing.pem` and back it up securely.
   To use another location, supply `-KeyPath` and set `STEAMSHIM_UPDATE_KEY` to that absolute
   path when packaging. Future releases need the same private key.
2. Set `Version` in `Directory.Build.props` to a new stable `X.Y.Z`. Run
   `./release.ps1 -Zip -Strict`. The desktop build embeds the public key. An unconfigured
   build can make a ZIP for manual installation only. A key mismatch fails packaging.
3. Create a GitHub release tagged `vX.Y.Z`. Upload all three files from `release/` before
   marking it latest. They are `SteamShim-X.Y.Z-win.zip`, `SteamShim-X.Y.Z-win.json` and
   `SteamShim-X.Y.Z-win.json.sig`. Keep the JSON bytes unchanged. The release description
   supplies the notes shown in the updater.

Users of releases predating the updater need to extract the first signed version manually.
An unsigned release or a build without a pinned public key supports checking only.

## Development

`./steam.ps1 desktop -Application Updater` publishes just this NativeAOT application.
`--check` checks metadata without a window and returns 0 for current, 1 for an available
update or 2 for a check failure. `--ui-check` runs the offline window checks.
The development `bundle\` layout and SDK apphost directories cannot be updated in place.

Run `./test.ps1 -Quick` for the desktop suites, `./tests/Check-Build.ps1` for package assembly
and signing, and `./tests/Check-Desktop.ps1 -SkipBenchmarks` after publishing all three apps.
