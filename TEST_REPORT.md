# DWCM — отчёт о проверке

Дата: **2026-12-15**. Версия: **1.5.3** (исправление установки/сборки модов 0.0.5 + включены исправления миссий 1.5.2).

## Сборка

```text
DummyWarContentManager.sln  Release — успешно, 0 предупреждений, 0 ошибок
dist\DummyWarContentManager\DummyWarContentManager.exe — 1 074 457 байт (framework-dependent)
dist\selfcontained-1.5.3\DummyWarContentManager\DummyWarContentManager.exe — 162 623 790 байт (self-contained)
version.txt — 1.5.3; build-variant.txt — framework-dependent / self-contained
```

## Автотесты

`DWCM.SelfTest` (Release): **136 PASS / 0 FAIL, ALL TESTS PASSED**.

- 127 прежних проверок (`.dwm`, профили, сборки 0.0.5, каталог, zip-slip, updater, миссии 1.5.0–1.5.2);
- 9 новых проверок legacy-модов:
  - плагин в реальной библиотечной раскладке `payload\TestPlugin.dll` + `payload\data\config.cfg` попадает в `BepInEx\plugins\Test_Plugin\`, а `payload\TestPlugin.cfg` — в `BepInEx\config\TestPlugin.cfg`;
  - в сборке нет лишнего каталога `payload` и `mod.json`;
  - старая/самодельная запись без `payload` продолжает собираться (fallback на `StoragePath`);
  - настоящий путь `ArchiveInstaller.InstallLegacy` → `LegacyBuildService.Prepare` для overlay-архива: `BepInEx\plugins\RealLayout\RealLayout.dll` оказывается в корне сборки, `README` — в корне, `game\payload` отсутствует;
  - тот же путь для плоского плагина: `BepInEx\plugins\ProbePlugin\ProbePlugin.dll`, `assets\data.bin` и `BepInEx\config\ProbePlugin.cfg` на месте, вложенного `payload` нет;
  - Doorstop находит `DummyWar.Multiplayer.dll`, лежащий внутри overlay-мода в `payload\`, и копирует его в корень сборки.

## Причина и исправление

- `ArchiveInstaller` сохраняет 0.0.5-мод в `library\legacy\<id>\` с обёрткой `payload\`, а `StoragePath` указывает на родительский каталог.
- `LegacyBuildService` раньше копировал из `mod.StoragePath`, поэтому:
  - overlay-моды (`BepInEx/plugins/...` внутри архива, например LittleBird) попадали в `game\payload\BepInEx\plugins\...` и не загружались BepInEx (`0 plugins to load`);
  - плоские DLL-плагины оказывались в `BepInEx\plugins\<Title>\payload\` и их `.cfg` не попадал в `BepInEx\config`.
- В 1.5.3 добавлен `LegacyBuildService.ResolvePayloadRoot`: для legacy-плагинов и overlay используется `StoragePath\payload` (с fallback на `StoragePath`, если `payload` нет). По этому же корню ищется loader-DLL оверлея для Doorstop.
- Self-тест раньше не ловил дефект, потому что создавал `InstalledMod.StoragePath` сразу на файлах мода, без `payload`. Теперь проверяются и реальная раскладка библиотеки, и путь через `ArchiveInstaller`.

## Проверка без запуска игры

- Настоящий `LittleBird-0.1.0-BepInEx.zip` установлен текущим кодом в изолированную временную библиотеку и подготовлен в сборку: `BepInEx\plugins\LittleBird\LittleBird.dll` на месте, `game\payload` отсутствует.
- Существующая сборка «Моды 0.0.5» (`%LOCALAPPDATA%\DummyWarContentManager\builds\legacy\моды-0-0-5-c7ecc8\game`) переподготовлена исправленным менеджером 1.5.3:
  - `BepInEx\plugins\LittleBird\LittleBird.dll` — 4 271 104 байта, SHA-256 совпадает с файлом в библиотеке CM;
  - `game\payload` отсутствует, `DWCM_BUILD.json` содержит LittleBird, `Validate` — без замечаний;
  - `doorstop_config.ini` включён, указывает на `BepInEx\core\BepInEx.Preloader.dll` и `dist\DummyWarContentManager\assets\MonoBcl`.
- Игра не запускалась по условию задачи; поведение при старте в игре не перепроверялось. Исправление подтверждено кодом, автотестами и составом файлов сборки.

## Артефакты

- `dist\DummyWarContentManager\DummyWarContentManager.exe` — framework-dependent, версия 1.5.3
- `dist\DummyWarContentManager-1.5.3.zip` — framework-dependent, с `assets`
- `dist\selfcontained-1.5.3\DummyWarContentManager\DummyWarContentManager.exe` — self-contained
- `dist\DummyWarContentManager-1.5.3-selfcontained.zip` — self-contained, с `assets`
- `dist\SHA256SUMS.txt` — SHA-256 архивов 1.5.3
