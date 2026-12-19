# SteamShim.Common

`SteamShim.Common` is the shared, UI-free support library for SteamShim's runtime and desktop tools. It builds the .NET 11 class library
`SteamShim.Common.dll` and owns the INI data models, value validation, atomic file replacement, runtime configuration transport and canonical per-user
paths. It contains no Steam emulation policy, native exports or application entry point; its public types use the `SteamShim` namespace.

## Role

`IniDocument` is the normalized INI model and `IniFile` the lossless editor. `AtomicFile` supplies atomic replacement, baseline checks and cooperative
locks; `SteamShimPaths` and `DataDirectoryPath` define and resolve the per-user layout; `IniSchema` and `ProfileNumbers` hold the shared value grammar; the
internal `IniMap` carries a runtime INI in shared memory. [Core](../SteamShim.Core/README.md), [Loader](../SteamShim.Loader/README.md),
[Shell](../SteamShim.Shell/README.md) and [Launcher](../SteamShim.Launcher/README.md) reference this project directly; Configurator reaches it through
Shell.

## Architecture

### INI models

| Type | Purpose | Behaviour |
| --- | --- | --- |
| `IniDocument` | Normalized document | Ordered, case-insensitive sections and keys; comments, spacing and line endings are dropped; a duplicate key keeps the last value. `Get`, `Section`, `Set`, `RemoveSection`, `Save`, `ToUtf8Bytes`. |
| `IniFile` | Lossless editor | Preserves raw lines, comments, spacing, line endings, final newline and source encoding. `Get`, `Set`, `SetValue`, `Remove`, `Copy`, `ValidateForEditing`, `Save`. |

Both use the same `IniReader` lexer: a `[section]` header, `key=value` split at the first `=`, and whole-line comments beginning with `;` or `#` (inline
comments are not supported). One enclosing pair of double quotes is removed from a value and `""` inside it denotes a quote. Sections and keys compare
case-insensitively. If a value has an enclosing pair but contains a non-doubled inner quote, the quotes are kept and the value is returned literally.

`IniDocument.Parse` is tolerant; an internal overload records malformed keys, duplicate keys, embedded CR/NUL and unrecognized lines, which the statistics
store in Core uses to avoid rewriting damaged files. `IniFile` reads duplicates as "last occurrence wins" but `ValidateForEditing` rejects them, empty keys
and broken headers before an edit. `IniFile.Set` with an empty or null value removes a key while `SetValue` stores an explicit empty value.

Both readers detect UTF-32, UTF-16 and UTF-8 byte-order marks, then strict BOM-less UTF-8, and fall back to strict Windows-1252 for INI documents.
`IniFile` writes using the loaded encoding and throws rather than replacing unrepresentable characters. If an edit would turn Windows-1252 bytes into
text that would reopen as UTF-8 with different characters, the file is written as explicit UTF-8 with a BOM. `IniDocument.Save` always writes its
normalized UTF-8 form and is not encoding-preserving.

### Atomic files and locking

`AtomicFile.Write` stages a temporary file in the destination directory and renames it over the target, optionally flushing first. `Create` never
overwrites an existing file and flushes to disk. `WriteIfUnchanged` compares the current bytes with a caller-held baseline and throws
`DocumentChangedException` on conflict; a null baseline means the file did not exist and uses `Create`. A failed write attempts to remove its temporary
file. These are single-file replacements, not multi-file transactions.

Named mutexes coordinate cooperating writers. `IniFile.Save` holds the per-document lock through the internal `SaveDocument` helper, checks the baseline
under it and flushes the replacement; a busy lock fails immediately. `AcquireDocumentWriter` exposes that lock to desktop code that spans several
operations and `AcquireStorageWriter` gives Core one lock per storage root. Direct external edits are not prevented, but conditional writes detect them.

### Paths and runtime transport

`SteamShimPaths` defines the canonical layout: `LocalRoot` is `%LOCALAPPDATA%\SteamShim`, `GamesRoot` is `LocalRoot\Games`, and `GameFolder(appId)` is
`GamesRoot\<appId>`, with `ArtworkFolder`, `ShortcutIconsFolder` and the `Metadata` name below. The internal `DataDirectoryPath.Resolve` expands
`%LOCALAPPDATA%` only as a complete leading component and turns absolute or relative paths into full paths; a relative value is left unchanged when a
profile has no directory yet. Core uses it for `[Storage] DataDirectory`; an empty value defaults to `%LOCALAPPDATA%\SteamShim\Games\<RealAppId>`.

`IniMap` (internal) is the Windows named-memory transport for a runtime INI. A small header holds the UTF-8 payload length and `Ready`/`Consumed` flags.
The launcher creates a mapping and passes its name to the loader; the loader reads and marks it ready, then passes the name to the injected shim in
`STEAMSHIM_INI_MAP`. For `HideModule`, the loader creates a per-process mapping whose name is derived from the target PID; the shim finds it by its own PID
and marks it consumed, so no file or product-named object is used for that path.

### Validation helpers

`IniSchema` is shared by the loader and editor: it lists the injection methods (`auto`, `loadlib`, `nt`, `apc`, `hijack`), the Boolean spellings
(`true/false`, `1/0`, `yes/no`, `on/off`) with a canonical `true/false` reader, and the interface families. `BuildCli` renders loader options as the
equivalent command line while keeping explicit `off` values. `ProfileNumbers` rejects NUL characters and trailing text; `TryId` also excludes zero. These
types validate values; see [config/SteamShim.ini](../../config/SteamShim.ini) for the template and its common keys.

## Dependencies

The project targets `net11.0` with `IsAotCompatible` and has no package or project references; it uses only the base class library. `InternalsVisibleTo`
grants Core, Loader, Shell, Launcher, Launcher.Tests and Shell.Tests access to internal helpers. Core is compiled into Native's NativeAOT `SteamShim.dll`,
and Loader is itself NativeAOT, so the library ships in both outputs as well as in the desktop applications. Native references Core, not Common, directly.

## Usage

```csharp
var document = IniDocument.Load(iniPath);
var appId = document.Get("Main", "RealAppId");
document.Set("Main", "Language", "english");
document.Save(iniPath); // normalized UTF-8, atomic replacement
```

```csharp
var editor = IniFile.Load(iniPath);
editor.ValidateForEditing();
editor.Set("Main", "Language", "english"); // an empty value removes the key
editor.Save(iniPath); // preserves layout and encoding; rejects concurrent changes
```

`IniDocument.Save` overwrites without a baseline check. Use `IniFile.Save`, or `AtomicFile.WriteIfUnchanged`, when an edit must fail after the file
changed.

## Build and test

```powershell
dotnet build src/SteamShim.Common/SteamShim.Common.csproj
dotnet run --project tests/SteamShim.Core.Tests -c Release
dotnet test tests/SteamShim.Shell.Tests -c Release
```

No standalone app or dedicated Common test project exists. Core.Tests covers normalized documents, paths, storage safety and `[Storage]` resolution;
Shell.Tests covers the lossless editor, encodings and validation; Launcher.Tests exercises the `IniMap` handshake. See the
[test guide](../../tests/README.md).

## Related documentation

- [Solution overview](../../README.md)
- [SteamShim.Core README](../SteamShim.Core/README.md) — primary library consumer
- [SteamShim.Loader README](../SteamShim.Loader/README.md)
- [SteamShim.Shell README](../SteamShim.Shell/README.md)
- [SteamShim.Launcher README](../SteamShim.Launcher/README.md)
- [Configuration reference](../../config/SteamShim.ini)
