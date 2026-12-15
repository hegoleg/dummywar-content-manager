# DWCM — отчёт о проверке

Дата: **2026-12-15**. Версия: **1.5.0** (поддержка миссий).

## Сборка

```text
DummyWarContentManager.sln  Release — успешно, 0 предупреждений, 0 ошибок
dist\DummyWarContentManager\DummyWarContentManager.exe — 1 058 585 байт (framework-dependent)
dist\selfcontained-1.5.0\DummyWarContentManager\DummyWarContentManager.exe — 162 607 918 байт (self-contained)
version.txt — 1.5.0; build-variant.txt — framework-dependent / self-contained
```

## Автотесты

`DWCM.SelfTest` (Release): **95 PASS / 0 FAIL, ALL TESTS PASSED**.

Из них 34 новых теста миссий (`MissionTests`):

- распознавание настоящего формата миссии: `Map`, `Name`, `Entries`, брифинг, подсчёт бойцов (Kind 0), техники (Kind 1) и объектов (Kind 2);
- `.json` без `Name` получает имя файла; UTF-8 с BOM читается; переименованный файл (не `.json`) определяется по содержимому;
- обычный JSON (`mod.json`), повреждённый JSON и JSON с чужими полями вместо записей отклоняются с понятной причиной, без падения;
- ZIP с миссией во вложенной папке, ZIP с двумя миссиями и лишним JSON (лишний пропускается), ZIP только с чужим JSON — не миссия;
- ZIP с путём `../evil.json` отклоняется (zip-slip), запись идёт только в папку миссий;
- установка `.json` через `AppServices.InstallArchive` без сборки 0.0.5: файл `<название>.json` в папке миссий, список и статистика читаются;
- повторная установка того же названия не создаёт дубликат, старый файл уходит в `backups\missions\...`, содержимое обновляется;
- установка всех миссий из ZIP, не-миссии из него не копируются;
- `RemoveMission` удаляет файл, не трогает остальные, отказывает файлам вне папки миссий и путям с `..`;
- опасное название миссии с `/`, `..`, `:` не выводит файл за пределы папки миссий.

Остальные 61 тест (`.dwm`, профили, сборки 0.0.5, каталог, zip-slip, updater) продолжают проходить — все PASS.

## Настоящий файл миссии

`2f90deaa87762289.json` (240 757 байт) из `Downloads`:

```text
Kind: Миссия
Title: Трёхглавый Орёл
Game: 0.0.6 / 0.0.5
Reason: Карта SummerSteppe · бойцов: 116 · техники: 13 · объектов: 7.
Missions: 1
  «Трёхглавый Орёл» map=SummerSteppe soldiers=116 vehicles=13 objects=7
```

Установлен в `C:\Users\Egor\Documents\DummyWar\Missions\Трёхглавый Орёл.json`
(240 757 байт, байты исходника).

## UI (Content Manager, сборка из `bin\Release`)

Проверено через UI Automation и снимки окна:

- в боковом меню появилась вкладка **«Миссии»**; заголовок «Миссии», подзаголовок с путём `Документы\DummyWar\Missions`;
- вкладка показывает установленную миссию: название, карту `SummerSteppe`, «бойцов: 116 · техники: 13 · объектов: 7», начало брифинга, полный путь, кнопки «Папка» и «Удалить»;
- **«Добавить миссию (.json / .zip)»** открывает диалог с фильтром миссий; выбор копии миссии с названием «Проверка UI — Орёл» показал диалог подтверждения «Установка миссии» (куда, карта, состав) → после «Да» файл `Проверка UI — Орёл.json` (185 771 байт) появился в папке, список показал «Миссий: 2»;
- **«Удалить»** у этой строки: подтверждение «Удаление миссии» → файл удалён, список снова «Миссий: 1», в статусе «Удалена миссия «Проверка UI — Орёл»»;
- лог `dwcm.log`: ошибка 1.4.0 `InvalidDataException: это не ZIP-архив` на `.json` больше не возникает — вместо неё `Установлена миссия «...» → ...`.

## Проверка в игре DummyWar 0.0.6

- `DummyWar.exe` (0.0.6) запущен, главное меню → вкладка **Missions**;
- в списке отображается **«Трёхглавый Орёл»**, подпись `Fields of Sorrow · your own`, начало брифинга и кнопка **Play**;
- скриншот: `docs\missions-game-0.0.6.png`.

## Ограничения

- Официальный DummyWar Launcher (Smiling Snail Studios, Electron 1.0.2) миссии не устанавливает: в его коде нет работы с миссиями, есть только игра/обновления и мастерская `.dwm`. Миссии ставит DummyWar Content Manager.
- Формат миссии — JSON редактора DummyWar; произвольные JSON отклоняются.

## Артефакты

- `dist\DummyWarContentManager\DummyWarContentManager.exe` — framework-dependent
- `dist\DummyWarContentManager-1.5.0.zip` — framework-dependent, с `assets`
- `dist\DummyWarContentManager-1.5.0-selfcontained.zip` — self-contained, с `assets`
- `dist\SHA256SUMS.txt` — контрольные суммы (обновляется при перепаковке)
