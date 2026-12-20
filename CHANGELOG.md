# Changelog

All notable changes to SteamShim are documented in this file.

## [1.2.0] - 2026-12-20

The release package contains the x64/x86 runtime, loaders, default INI and all three
Windows x64 desktop apps. The Updater can download, install and repair releases from
GitHub.

### Added

- The standalone Updater displays GitHub release notes, installed and available
  versions, and the download size. It verifies downloaded packages, repairs missing or
  damaged program files, and can restore an interrupted installation.
- The Launcher checks for stable releases on startup. Choose **Update**, **Later**
  or **Skip this version**, or disable startup checks. Downloads require approval.
- An amber warning identifies outdated SteamShim files in a game folder. **Update
  files…** refreshes just the selected game and preserves its settings.
- **Add game** suggests an App ID when the Steam Store returns a single game or
  exactly one case-insensitive title match. Local IDs and manual edits take priority.

### Changed

- Launcher, Configurator and Updater share a title bar layout. Dialogs use a
  simpler header, and the Updater has its own icon.
- Release checks link to GitHub for manual installation when the Updater is
  unavailable. Per-game updates check for newer or edited files and require a new
  review if the file selection changes during confirmation.

## [1.1.0] - 2026-12-20

### Added

- Header-derived static support for 91 historical Steamworks interface versions,
  bringing the catalog to 101 interface versions and 3,928 methods across the
  ten statically modeled interface families.
- Steamworks partner SDK tooling to inventory, verify, extract and hash all 66
  archives offered by Valve's partner download page, with a SHA-256-pinned
  release lockfile and generated hash/interface metadata.
- `steam.ps1 partner` for transactional historical catalog imports, including
  deterministic snapshot ordering and rollback of metadata, header caches and
  generated sources.

### Changed

- Imported handlers are gated by both the target interface ABI and the ABI of
  their handler source, so newer-layout handlers cannot be mounted through
  older static tables.
- Historical imports use baseline-only header scope and skip unclassifiable
  legacy declarations instead of emitting an unsafe partial vtable.
- x86 tolerant variants are emitted only for catalog versions that can serve
  an unlisted newer interface request, keeping the historical expansion bounded.
- The product version is defined once as `1.1.0` in `Directory.Build.props` and
  inherited by all assemblies and desktop applications.

### Fixed

- Partner downloads refuse redirects outside `https://partner.steamgames.com`
  before forwarding the authenticated session cookie.
- The `InitiateGameConnection` to `InitiateGameConnection_DEPRECATED` rename is
  treated as an ABI-compatible rename rather than a signature break.
- Partner SDK import rollback restores header caches for both local and
  previously registered archive snapshots.

### Verification

- Full Windows verification passes, including NativeAOT x64 publishing, native
  smoke and protocol checks, overlay scenarios and the x86 runtime suite.
- Partner history verification covers all 66 archives and 68 registered SDK
  snapshots.

`ISteamRemoteStorage005` remains on the dynamic path because its obsolete
by-value request structure cannot be classified safely by the current ABI
model. Unlisted and future interface versions likewise continue through the
runtime's dynamic tables.
