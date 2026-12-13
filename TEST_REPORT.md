# DWCM — отчёт о проверке

Дата: **2026-12-13**, время проверки: **15:10–15:20 +05:00**.

## Сборка

```text
DummyWarContentManager.sln  Release — успешно, 0 предупреждений, 0 ошибок
dist\DummyWarContentManager\DummyWarContentManager.exe — 1 041 177 байт
dist\selfcontained-1.4.0\DummyWarContentManager\DummyWarContentManager.exe — 162 590 510 байт
dist\DummyWarContentManager\assets\MonoBcl\mscorlib.dll — 4 638 208 байт
dist\DummyWarContentManager\assets\DWMP.BepInExShim.dll — 5 120 байт
version.txt — 1.4.0; build-variant.txt — framework-dependent / self-contained
```

## Автотесты

`DWCM.SelfTest` (Release): **61 PASS / 0 FAIL, ALL TESTS PASSED**.

Проверены:

- валидация `.dwm` (manifest/checksums, SHA-256, digest, подмена файла, path traversal);
- профили 0.0.6 (создание, активный, включение/выключение, переименование, сохранение);
- классификация архивов: flat DLL, BepInEx layout, wrapper-folder overlay;
- сборки 0.0.5: Vanilla, Doorstop, BepInEx — layout, junction, hardlink, INI, плагины;
- каталог dummywar.dev: парсинг, cache, external, download ZIP;
- zip-slip и лимиты;
- updater: проверка версии, выбор asset, URL allowlist, SHA-256/digest,
  безопасная распаковка, ошибки, helper-скрипт, startup error report;
- живое скачивание asset 1.3.1 с GitHub: 21 576 191 байт, SHA-256 совпал с digest.

Команда:

```powershell
& "$env:LOCALAPPDATA\dotnet8\dotnet.exe" run --project src\DWCM.SelfTest -c Release
```

## Интеграция с настоящими файлами

`--integration`: **ALL TESTS PASSED**.

- реальный `battle-tweaks.zip` с dummywar.dev → `.dwm` распознан, checksums/digest верны, установлен в тестовую библиотеку;
- реальная DummyWar 0.0.5 (`C:\Games\DummyWar-005-Multiplayer`);
- реальный `RealTrauma-0.9.1.zip` → BepInEx-плагин установлен в тестовую библиотеку;
- сборка BepInEx: `DummyWar.exe` + junction `DummyWar_Data` + `BepInEx/core/BepInEx.Preloader.dll` + `RealTrauma.dll`;
- базовая игра не изменена (SHA-256 `DummyWar.Multiplayer.dll` до/после совпал);
- сборка BepInEx + DWMP: `DummyWar.Multiplayer.dll`, `DWMP.BepInExShim.dll`, `DummyWar_MP.ini` на месте, doorstop указывает на BepInEx.

## Запуск игры

`--smoke-launch`:

```text
BepInEx log: FOUND ...\BepInEx\LogOutput.log
[Message: BepInEx] BepInEx 5.4.23.6 - DummyWar
[Info   : BepInEx] Loading [DWMP BepInEx Shim 1.0.0]
[Info   :DWMP BepInEx Shim] DWMP started through BepInEx shim
[Info   : BepInEx] Loading [Real Trauma 0.9.1]
[Info   :Real Trauma] Real Trauma 0.9.1: 16 hook(s) in place.
[Message: BepInEx] Chainloader startup complete
```

`--smoke-dwmp`: сборка Doorstop запущена, `dwmp.log` создан:

```text
DummyWar Multiplayer 0.9.7 entrypoint (scene hook)
```

## Онлайн-мод по кнопке 0.0.5

Сборка **«DWMP Steam Mod»** (`dwmp-only-116d39`, loader Doorstop) назначена
сборкой по умолчанию в `settings.json` (`defaultLegacyBuildId`). При выборе версии
0.0.5 она автоматически выбирается в шапке. Проверка нажатия «ЗАПУСТИТЬ 0.0.5»
через UI Automation:

```text
selected = DWMP Steam Mod
DummyWar PID 14384 запущен
dwmp.log: Manager created
dwmp.log: Update check: latest 0.9.7, local 0.9.7
dwmp.log: Lobby list: 0 server(s).
```

Это и есть онлайн-мод (DWMP Steam), взятый из базовой папки 0.0.5.

`--bepinex-e2e`: официальный BepInEx 5.4.23.6 x64 скачан с GitHub, размер и SHA-256 совпали, preloader распакован.

## 0.0.6 end-to-end

`--modern-e2e`:

```text
Installed: Battle Tweaks -> ...\LocalLow\Smiling Snail Studios\DummyWar\Mods\Packages\dwmods.battle-tweaks.dwm
File exists: True
Active profile: Default, enabled: True
After remove, file exists: False
After remove, in profile: False
```

## Каталог

`--catalog`: получено **63** мода с dummywar.dev; `--catalog --download 5778bccd` скачал ZIP 7 677 байт.

## UI

Запуск опубликованного exe проверен через UI Automation:

- окно `DummyWar Content Manager` создаётся, процесс отвечает;
- вкладки Library/Builds/Catalog/Settings находятся;
- каталог показывает **64 из 64** (кэш), список модов и обложки (WebP), они кэшируются в `%LOCALAPPDATA%\DummyWarContentManager\cache\covers`;
- сборки и библиотека читаются.

## Миграционный анализ 0.0.5 → 0.0.6

Команда `--migrate` проанализировала пять ZIP-модов из `Mods\Packages`:

| Мод | Вердикт | Harmony | Типов игры |
|---|---|---:|---:|
| DummyWar Global AI Overhaul | Ручной порт: C#/Harmony | 4 | 14 |
| Body and Action Camera | Ручной порт: C#/Harmony | 2 | 6 |
| Immersive Death | Ручной порт: C#/Harmony | 4 | 2 |
| Smart Combat (RCOS) | Ручной порт: C#/Harmony | 2 | 27 |
| Real Trauma | Ручной порт: C#/Harmony | 2 | 17 |

Для каждого создан `report.md`, `report.json` и заготовка DWSDK (`skeleton/`). Автоматический `.dwm` не создаётся: все пять — BepInEx DLL-плагины с Harmony/Assembly-CSharp, а 0.0.6 не загружает DLL.

Вкладка **«Миграция 0.0.5 → 0.0.6»** в приложении показывает эти отчёты и умеет анализировать новые ZIP/DLL.

## Артефакты

- `dist\DummyWarContentManager\DummyWarContentManager.exe`
- `dist\DummyWarContentManager-1.3.1.zip`
- `dist\SHA256SUMS.txt`

SHA-256 ZIP: см. `dist\SHA256SUMS.txt` (файл обновляется при каждой перепаковке).
