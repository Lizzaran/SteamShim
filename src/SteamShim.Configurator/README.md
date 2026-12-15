# SteamShim.Configurator

For `SteamShimConfigurator.GUI.exe`, see [Desktop UI](../../tools/DesktopUI/README.md) for the profile format, settings storage and store search.

Avalonia GUI (net11.0, cross-platform: Windows/Linux/macOS) for editing the
`SteamShim.ini` — the loader section `[Loader]` **and** the fix sections
(`[Main]`, `[Misc]`, `[Interfaces]`, `[DLC]`) in a single window.

## Features

The General page groups the language, build ID and local folders. The bottom
bar indicates unsaved changes. Use `Ctrl+O` to open, `Ctrl+S` to save and
`Ctrl+Shift+S` to save a copy.

- **Lossless round trip**: comments, blank lines and unknown keys stay
  byte-identical when saving; only managed keys are replaced.
- Save, discard or cancel when leaving a modified document. A cancelled save
  or a validation error keeps the document open.
- Duplicate keys and invalid Boolean values block opening. The editor reports
  a failed startup file in the window. Numeric input errors block saving.
- Blank display names remain valid entries. Duplicate numeric IDs and names
  without an ID block saving.
- **Documentation right in the UI**: every toggle shows its INI key (e.g.
  `Method`, `HideModule`, `Overlay`).
- **CLI preview**: generates the matching `SteamShimLoader.exe` command
  line live, including a copy button — handy for shortcuts.
- File and folder dialogs via Avalonia's StorageProvider
  (platform-independent).

## Launch

```
SteamShim.Configurator.exe [path\to\SteamShim.ini]
```

Without an argument the window starts empty; with an INI path the file is
loaded directly.

## Build

```powershell
dotnet publish src\SteamShim.Configurator -c Release -r win-x64
# linux: -r linux-x64, macOS: -r osx-x64
```

The project targets .NET 11, uses Avalonia 12.2.1 and enables NativeAOT publishing. Output size depends on the platform and build settings.

## Architecture

| File | Role |
|---|---|
| `../SteamShim.Common/IniFile.cs` | lossless INI round trip (line model) |
| `../SteamShim.Common/IniSchema.cs` | key table, strict validation, CLI construction |
| `../SteamShim.Shell/ViewModels/ConfigEditorViewModel.cs` | entire state, load/save/validate |
| `Views/MainWindow.axaml(.cs)` | Application window and document actions |
| `../SteamShim.Shell/Views/ConfigEditorView.axaml` | Six editor tabs |
| `../SteamShim.Shell/Views/EditorDialogs.cs` | File pickers, messages and confirmations |
