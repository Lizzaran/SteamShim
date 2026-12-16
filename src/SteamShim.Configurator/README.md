# SteamShim.Configurator

`SteamShim.Configurator.exe` is the Windows x64 profile editor. Use **Ctrl+O** to open an INI or `.json ( legacy .gui.json stays readable )` profile, **Ctrl+S** to save changes and **Ctrl+Shift+S** to save a copy. The editor asks before discarding unsaved changes.

The [application entry point](Program.cs) opens the [shared editor window](../SteamShim.Shell/Views/ProfileEditorWindow.axaml). The same editor opens from Launcher. See the [desktop guide](../SteamShim.Shell/README.md) for profile storage, keyboard shortcuts and window sizes.

## Build and verify

Run these commands from the repository root with the SDK selected by [global.json](../../global.json).

```powershell
dotnet run --project src/SteamShim.Configurator
dotnet test tests/SteamShim.Shell.Tests -c Release
pwsh -File build-release.ps1 Desktop -Application Configurator
```

The publisher verifies the build ID and opens an isolated hidden editor before installing the single-file executable under `artifacts/managed/bin/SteamShim.Configurator/Release/net11.0/`. The release package places the verified application directly in `release/`.
