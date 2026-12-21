# SteamShim.Core

`SteamShim.Core` is the managed policy and state library of the SteamShim runtime. It builds the .NET 11, AOT-compatible `SteamShim.Core.dll` that turns
one validated `FixConfiguration` into a `FixRuntime` of local services for callbacks, save files, statistics, inventory, workshop metadata, schema lookup,
tickets and the per-build welcome. It is a class library with no entry point, native exports, UI or hooks; its public types live in the `SteamShim`
namespace.

## Role

Native is the only production consumer. [SteamShim.Native](../SteamShim.Native/README.md) exports `SteamShim.dll`, wraps Steam interfaces and adapts their
ABI calls to these services. Core decides what local answer or state to use; Native owns vtables, hooks, argument and string marshalling,
interface-version selection and bootstrap. The Loader owns launch and injection. Desktop Shell and Launcher projects do not reference Core; they edit
the same INI through Common. Core.Tests and Shell.Tests
reference it directly.

All persistent effects are local; the only network access is the optional Steam Web API schema download. Tickets are existing buffers with their AppID
field rewritten, not tickets obtained from a server.

## Architecture

### Configuration

`FixConfiguration` is the strict, typed view of the runtime INI. `RealAppId` is required and positive; `FakeAppId` defaults to 480; `BuildId` is 0 to
2147483647; `Language`, `InstallDir` (defaulting to the INI directory), the `[DLC]` app-id/name pairs, `UnlockAllDlc`, `HideModule` and `Overlay` (default
true) fill the remaining fields. Per-interface switches come from `[Interfaces]`, and a missing switch is enabled. Invalid IDs, DLC keys or Boolean
spellings abort loading with `FormatException`. `Load` requires the file to exist; `SourceIni` keeps the parsed document for settings read after validation
(`[Storage] DataDirectory`/`SchemaCache`, `[UGC]` titles, `[Main] SteamWebApiKey`). `SourceDirectory` is always the INI file's directory, including for
text that arrived through a memory mapping.

`Owns(id)` is true for `RealAppId`, for every ID when `UnlockAllDlc` is set, or for a `[DLC]` ID; `Enabled(name)` reads the interface switches.
`InitialEnvironment` sets `SteamAppId` and `SteamGameId` to `RealAppId` and `SteamOverlayGameId` to `FakeAppId`; `ConnectedEnvironment` then sets
`SteamAppId` to `FakeAppId` while keeping `SteamGameId` at `RealAppId`. `RewriteFriendGame` replaces a friend game id whose low 24 bits match `FakeAppId`
with the real AppID bits. Internal `LoadConfigured` accepts the runtime INI from the launcher's named mapping, the `HideModule` per-process mapping, or the
file; `ResolveDataDirectory` applies Common's token and relative-path rules and defaults to the per-user game folder when `[Storage] DataDirectory` is
empty.

### Runtime composition

`new FixRuntime(configuration, dataDirectory)` makes the data directory absolute and creates it, then wires these members. Paths are relative to the data
directory unless noted.

| Member | Implementation | State and location |
| --- | --- | --- |
| `Callbacks` | `CallbackDispatcher` | In-memory local API results and callback events. |
| `Storage` | `LocalStorage` | `Saves/` — local remote-storage files under one shared quota. |
| `Stats` | `LocalStats` | `Stats/Stats.ini` and `Stats/Achievements.ini`. |
| `Inventory` | `LocalInventory` | Definitions in `<SourceDirectory>/inventory.json`; saved properties in `inventory.json`. |
| `Workshop` | `LocalWorkshop` | Item folders in `<SourceDirectory>/Workshop/<id>/`; titles from `[UGC]`. |
| `Schema` | `SchemaCatalog` | `[Storage] SchemaCache` or the Steam Web API. |
| `Tickets` | `TicketService` | Stateless AppID rewriting. |
| `SteamId`, `PersonaName` | Mutable identity | Filled and updated by Native from Steam state. |

`LocalInventory.NewContext()` and `LocalWorkshop.NewContext()` create per-interface contexts that share loaded data while keeping result and query handles
local. `LocalLeaderboards` is not a `FixRuntime` member: Native creates one per interface context, and its boards and single synthetic download entry exist
only in memory.

### Services

- **Callbacks.** `CallbackDispatcher` separates two local handle spaces: tagged 64-bit API call handles, recognised only while the dispatcher has issued
  them, and compact opaque 1337-to-20000 handles for 32-bit APIs such as inventory results and leaderboard IDs. It never reuses a live handle, and automatic
  wraparound recycling happens only after a successful read. A real `SteamAPICall_t` that merely looks small is still forwarded to the Steam client;
  successful local call handles report `k_ESteamAPICallFailureNone`; failed local I/O calls report `k_ESteamAPICallFailureNetworkFailure` through `GetAPICallFailureReason`. `Complete` and `CompleteWithHandle` publish results; `TryGet` and `IsCompleted` inspect a
  completed result without removing it, while `TryDequeue` removes the earliest queued event. `AddEvent` queues an event without a call handle. The
  queue is FIFO and caps handle-less events at 16,384, dropping the oldest. `Group` ties reservations and events to the service that created them so
  destroying or cancelling removes them; a pending transfer keeps its handle out of reuse until `EndTransfer`, which releases it after the header was
  read or the event was delivered.
- **Save storage.** `LocalStorage` mirrors remote storage onto `Saves/`. Its 100 MiB quota covers every file under the root, including externally created
  files. On Windows, the write lock and quota baseline are shared across instances and processes. Writes replace files atomically and a failed quota
  check leaves the old file intact; up to 64 write streams may be open. Names cannot be rooted, contain a colon, `.`/`..` or empty components, or end a
  component with a dot or space. On Windows, reparse points below the root are rejected and opened handles are checked against the canonical root. A
  missing or blocked root reads as empty and becomes usable again after repair.
- **Statistics.** `LocalStats` keeps two normalized INI documents under `Stats/`: integer and float stats in `[Stats]` of `Stats.ini` (floats use six
  decimal places), and one section per achievement in `Achievements.ini` with `Achieved=true` and a Unix `timestamp`. Setters update memory only; `Store`
  writes both files and `StoreIfChanged` writes only modified, missing or previously failed documents. Saves are atomic and baseline-checked, and each
  file is attempted independently. Documents above 8 MiB are treated as empty and never overwritten; documents with duplicate or malformed entries stay
  readable but are never overwritten. `LastSaveError` reports the condition until the file is repaired and reloaded.
- **Inventory.** `LocalInventory` loads definitions once from `<SourceDirectory>/inventory.json` and saved properties from
  `<DataDirectory>/inventory.json`, treating documents over 16 MiB as unreadable. `Create` reserves a local result handle and posts
  `InventoryResultReady`; `SetProperty` and `RemoveProperty` require a live local result, and `SetProperty` adds the item ID to the result if needed.
  `Submit` writes properties atomically with a byte baseline and reports completion only while the result still exists. A saved document that cannot be
  represented without loss (non-object groups, duplicate groups, null or non-string values) stays untouched and unsavable. `ResultItemProperty` reads
  only the saved dynamic property set; definition defaults are available through `DefinitionProperty`. `Serialize` writes an `SSHM`
  envelope from a result; `Deserialize` reads its item IDs and timestamp into a new result.
- **Workshop.** `LocalWorkshop` enumerates numeric folders in `<SourceDirectory>/Workshop` and takes an optional title from `[UGC]`; a missing or
  unreadable folder does not disable the rest of the runtime. `Create` snapshots either all items in ID order or the requested IDs in requested order,
  with at most 4,096 live queries per context. `Send` completes `UgcQueryCompleted` through a per-dispatcher callback group, `QueryResult` and
  `RequestDetails` fill fixed-layout Steam details records, and `InstallInfo` reads the actual folder size and attributes. Reparse points are skipped; no
  content is downloaded or copied.
- **Schema.** `SchemaCatalog` reads `[Storage] SchemaCache` as a local JSON cache relative to `SourceDirectory`. If no cache is configured it requests
  `GetSchemaForGame` from the Steam Web API using `[Main] SteamWebApiKey` and `RealAppId`, with a 15-second deadline, no redirects and a 4 MiB cap. A
  configured cache is the only source; failure does not fall back to the network. The snapshot is empty until publication; `Completion` exposes the task
  and `LastError` a sanitized reason. `Stats`, `Achievements` and `Attribute(name, "name" | "desc" | "hidden")` serve the parsed definitions.
- **Tickets.** `TicketService` does not mint tickets. It writes `RealAppId` at offset `0x48` in an existing session ticket when the declared length is at
  least `0x4c` and fits the caller's buffer, and in a `GetTicketForWebApiResponse_t` payload only when the 12-byte header reports success and a valid
  ticket length. Every other byte is untouched; a rejected ticket is left as supplied; `ProcessSession` always returns the caller's original handle.
- **Welcome.** `WelcomeGuard.RunOnce` shows a one-time dialog when the target executable's fingerprint (size plus last-write UTC ticks, or `missing`)
  differs from `welcome.mark` in the data directory, then writes the marker atomically. An unreadable marker shows the dialog without being overwritten,
  and marker write failures are ignored. Native supplies `IWelcomePlatform` and skips both dialog and marker when `HideModule` is enabled.
- **Steam connection.** `SteamConnectionGuard` records the `ConnectToGlobalUser` handshake result with its pipe and user handles. A zero handle marks the
  connection failed and raises its event once; the Native host subscribes to show the blocking error and close the game.

## Dependencies

The project targets `net11.0`, sets `IsAotCompatible` and references only `SteamShim.Common`; it uses no NuGet packages. Persistence uses
`System.Text.Json` and memory-mapped files; `LocalStorage` also declares direct `kernel32` and `ntdll` P/Invokes for Windows handle-verified reads, writes
and renames, with managed fallbacks on other systems. There is no application host: the assembly is compiled into Native's NativeAOT `SteamShim.dll`
output. Core.Tests and Shell.Tests reference it directly; Native.Tests and Native.X86.Tests reach it through Native.

## Usage

```csharp
var configuration = FixConfiguration.Load(iniPath);
var runtime = new FixRuntime(configuration, dataDirectory);

bool saved = runtime.Storage.Write("slot1.sav", saveBytes);
ulong call = runtime.Callbacks.Complete(callbackId, payload);
```

Native startup resolves configuration with the internal `LoadConfigured` and `ResolveDataDirectory`, builds the runtime once per process and maps each
Steam interface call to these services. Direct callers and tests can construct `FixRuntime` with any data directory. Use `NewContext()` for per-interface
inventory and workshop state, and do not retain a result or query handle after its owning service releases or destroys it.

## Build and test

```powershell
dotnet build src/SteamShim.Core/SteamShim.Core.csproj
dotnet run --project tests/SteamShim.Core.Tests -c Release
dotnet test tests/SteamShim.Shell.Tests -c Release
```

There is no executable output. Core.Tests is a console runner rather than a test-SDK project, so use `dotnet run`; Shell.Tests adds Core configuration and
persistence checks for desktop profiles. See the [test guide](../../tests/README.md) for the suite matrix and offline wrapper.

## Related documentation

- [Solution overview](../../README.md)
- [SteamShim.Common README](../SteamShim.Common/README.md)
- [SteamShim.Native README](../SteamShim.Native/README.md)
- [SteamShim.Shell README](../SteamShim.Shell/README.md)
- [Tests guide](../../tests/README.md)
- [Configuration reference](../../config/SteamShim.ini)
