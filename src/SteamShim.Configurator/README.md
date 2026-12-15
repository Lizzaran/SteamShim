# SteamShim.Configurator

Avalonia GUI (net11.0, cross-platform: Windows/Linux/macOS) for editing the
`SteamShim.ini` — the loader section `[Loader]` **and** the fix sections
(`[Main]`, `[Misc]`, `[Interfaces]`, `[DLC]`) in a single window.

## Features

- **Lossless round trip**: comments, blank lines and unknown keys stay
  byte-identical when saving; only managed keys are replaced.
- **Strict validation like the DLL itself**: invalid numbers/methods block
  saving with a precise message; missing paths appear only as a hint.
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

The output is **a single, self-contained exe (~49 MB, compressed)** — the
.NET 11 runtime is embedded (SelfContained + PublishSingleFile +
compression), so **no installation whatsoever** is needed on the target
system. Publish once per target platform (`-r linux-x64`, `-r osx-x64`
accordingly). Note: NativeAOT fails with Avalonia 11.3.2 (DComposition
stubs, see the csproj comment); if that gets fixed later on, switching to
`PublishAot` is possible — the exe would then shrink considerably once more.

## Architecture

| File | Role |
|---|---|
| `Models/IniFile.cs` | lossless INI round trip (line model) |
| `Models/IniSchema.cs` | key table, strict validation, CLI construction |
| `ViewModels/MainViewModel.cs` | entire state, load/save/validate |
| `Views/MainWindow.axaml(.cs)` | UI (5 tabs) + platform-neutral dialogs |
