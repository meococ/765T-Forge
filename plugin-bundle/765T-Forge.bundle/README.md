# Autoloader bundle skeleton

Multi-year Autoloader bundle via `PackageContents.xml`:
- **AutoCAD 2021** (`R24.0`, `net48`) → `Contents/Windows/2021/Forge.Plugin.dll`
- **AutoCAD 2024** (`R24.3`, `net48`) → `Contents/Windows/2024/Forge.Plugin.dll`
- **AutoCAD 2025** (`R25.0`, `net8`) → `Contents/Windows/2025/Forge.Plugin.dll`
- **AutoCAD 2026** (`R25.1`, `net8`) → `Contents/Windows/2026/Forge.Plugin.dll`

1. Build/install the plugin for each target year (`scripts/install-plugin.ps1 -Year <Year>`).
2. Or copy `Forge.Plugin.dll` (+ deps except Autodesk `Ac*.dll`) into `Contents/Windows/<Year>/` next to this package.
3. Copy the whole `765T-Forge.bundle` folder into `%APPDATA%\Autodesk\ApplicationPlugins` (preferred on AutoCAD 2026). Avoid `%PROGRAMDATA%` as primary.
4. Restart AutoCAD; confirm `MCP_STATUS` and matching `FORGE_AUTOCAD_TOKEN`.

This skeleton does not ship Autodesk binaries.
