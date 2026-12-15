# DummyWar Content Manager (DWCM)

**English** · [Русский](README_RU.md)

An unofficial content/mod manager for **DummyWar** — a Content Manager-style launcher with drag-and-drop ZIP installation and per-build mod profiles.

Supports both game branches:

| Game | Loader | What it installs |
|---|---|---|
| **DummyWar 0.0.6+** (IL2CPP) | built-in DWSDK | `.dwm` packages into the game's `Mods\Packages`, profiles in `Mods\Profiles` |
| **DummyWar 0.0.5 Hotfix1** (Mono) | BepInEx 5 / Doorstop / BepInEx+DWMP | BepInEx plugins and overlays into isolated per-build game folders |

> Old DLL mods cannot work on 0.0.6: the game is IL2CPP and only accepts `.dwm` packages built with DWSDK. DWCM detects the format and routes each archive to the correct branch.

## Features

- **Drag & drop** any ZIP, `.dwm`, mission `.json`, or folder. Automatic detection of `.dwm`, BepInEx plugins, game overlays, and genuine DummyWar missions.
- **DummyWar missions** — drop a mission `.json` (or a ZIP with missions): DWCM validates it, shows title, map and unit counts, and installs it into `Documents\DummyWar\Missions`. The **Missions** tab lists installed missions and lets you add, open the folder, and delete them. The official DummyWar Launcher does not install missions — use Content Manager for that.
- **Player start fix for 0.0.6 (source-level)** — DummyWar 0.0.6 opens a mission in observer mode when its `Player` entry is a vehicle passenger (`Ride`/`Seat` >= 0, common in 0.0.5 missions). DWCM now automatically puts that single entry on foot (`Ride = -1`, `Seat = -1`) on every mission install, on the "Для 0.0.6" adaptation and for all already installed missions when DWCM starts. Name, team, role, weapons, coordinates, the vehicle and all other entries stay unchanged; originals are backed up under `backups\missions`. Missions whose player is already on foot are not touched.
- **Map compatibility with 0.0.6** — DummyWar 0.0.6 lists only missions for its map `SummerSteppe` ("Fields of Sorrow"). Missions for old 0.0.5 maps (`EasternBattle`, `DeadGround`, `CombatZone`) are installed but flagged as 0.0.5-only and never appear in the 0.0.6 Missions menu. DWCM warns at install time and offers to adapt the mission to SummerSteppe; for installed missions the **"Для 0.0.6"** button does the same in place (only `Map` changes — placement, coordinates and briefing stay untouched; the old file is backed up). Without adaptation such a mission stays installed for DummyWar 0.0.5, where its map exists.
- **`.dwm` validation** — `manifest.json`, `checksums.json`, per-file SHA-256, package digest.
- **0.0.6 profiles** — reads/writes the game's own profile format and active profile.
- **0.0.5 builds** — isolated game folder per build; the base game is not modified (`DummyWar_Data` / `MonoBleedingEdge` junctions, hardlinks for large files).
- **Loaders**: Vanilla, BepInEx, DWMP (Doorstop), BepInEx + DWMP (via `DWMP.BepInExShim.dll`).
- **Online-mod default** — the selected 0.0.5 build is remembered and used by the “LAUNCH 0.0.5” button.
- **dummywar.dev catalog** — search, filter 0.0.5/0.0.6, one-click install.
- **0.0.5 → 0.0.6 migration analyzer** — extracts assets/configs/missions, reports Harmony patches and Assembly-CSharp dependencies, and generates a DWSDK skeleton. Not a code converter: 0.0.6 cannot load DLLs.
- **BepInEx 5.4.23.6 x64** — downloaded from the official GitHub release and verified by SHA-256.
- **Security** — zip-slip protection, size/ratio limits, confirmation before installing binary mods, game must be closed for install/remove.
- **Russian UI**, dark theme.

## Download

See the latest **Releases** page.

- `DummyWarContentManager-1.5.3.zip` — small build; requires **.NET 8 Desktop Runtime**.
- `DummyWarContentManager-1.5.3-selfcontained.zip` — no .NET installation required.

**Keep the `assets` folder next to the exe.** It contains the full Mono BCL needed by BepInEx on DummyWar 0.0.5 (the game ships a stripped `mscorlib`) and the DWMP shim.

## Usage

1. Run `DummyWarContentManager.exe`.
2. Check that the game path is detected in the bottom-left; otherwise open **Settings** and choose `DummyWar.exe`.
3. Drag a ZIP into the window. DWCM shows what it found and asks for confirmation.
4. Open **Builds**, pick or create a build, tick mods, press **Launch**.

### Missions

- Open **Missions** → **Add mission (.json / .zip)**, or simply drop the mission file onto the manager window.
- DWCM validates it and copies it to `Documents\DummyWar\Missions\<title>.json`. Neither 0.0.5 nor BepInEx is required for missions.
- Start the game → **Missions** tab in the main menu → pick the mission → **Play**. Verified on DummyWar 0.0.6.
- **Mission map.** DummyWar 0.0.6 ships only the `SummerSteppe` map ("Fields of Sorrow") and hides missions for other maps in its Missions menu. DWCM detects this from the `Map` field: at install time it warns and offers to **adapt the mission for 0.0.6** (replace the map with SummerSteppe while keeping placement, coordinates and briefing). For already installed missions with a foreign map the row shows a warning and the **"Для 0.0.6"** button adapts the file in place, backing up the original under `backups\missions\`. Without adaptation the mission stays installed for DummyWar 0.0.5 if its map exists there.
- Reinstalling a mission with the same title replaces the file (the old one is kept under `%LOCALAPPDATA%\DummyWarContentManager\backups\missions\`). Use **Delete** on the Missions tab to remove one.

### 0.0.6
- Profiles are the game's own profiles; **Vanilla** always means no mods.
- Optional: launch through the official DummyWar Launcher to keep the account sign-in flow.

### 0.0.5
- A build is an isolated folder under `%LOCALAPPDATA%\DummyWarContentManager\builds\legacy\<id>\game`.
- BepInEx is downloaded once into `%LOCALAPPDATA%\DummyWarContentManager\tools`.
- DWMP files are taken from the base 0.0.5 installation.
- The version switch in the header selects 0.0.6 profiles or 0.0.5 builds; the selected 0.0.5 build becomes the default for the launch button.

## Build from source

Requires Windows and .NET 8 SDK:

```powershell
.\build.ps1
```

Builds `DWCM.Core`, the WPF app, the self-test project, the DWMP BepInEx shim, runs tests, and publishes to `dist\DummyWarContentManager`.

Self-contained build:

```powershell
.\build.ps1 -SelfContained
```

## Data layout

```
%LOCALAPPDATA%\DummyWarContentManager\
  settings.json
  builds.json
  library\
    legacy\<id>\payload\...
    modern\<id>\<id>.dwm
  builds\legacy\<id>\game\
  tools\BepInEx_5.4.23.6_win_x64
  cache\, logs\, backups\missions\
```

Missions live in the game's own folder: `Documents\DummyWar\Missions\*.json`.

## Limitations

- 0.0.6: `.dwm` checksums are verified; `signature.json` is not verified (the site's public key is not embedded).
- 0.0.5: mods are executable code. Install only what you trust.
- Catalog may change; external author links are not downloaded automatically.
- BepInEx + DWMP is verified with RealTrauma, but conflicting mods may not coexist — use separate builds.

## Licenses

- DummyWar belongs to **Smiling Snail Studios**. This project contains no game files and is not affiliated with the studio.
- BepInEx is LGPL-2.1 and is downloaded separately.
- Mono BCL files in `assets/MonoBcl` come from Mono 6.12.0.199; see `THIRD_PARTY_NOTICES.md`.
- DWCM source is MIT — see `LICENSE`.
