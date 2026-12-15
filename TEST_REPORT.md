# DWCM — отчёт о проверке

Дата: **2026-12-15**. Версия: **1.5.1** (совместимость карт и адаптация миссий для 0.0.6).

## Сборка

```text
DummyWarContentManager.sln  Release — успешно, 0 предупреждений, 0 ошибок
dist\DummyWarContentManager\DummyWarContentManager.exe — 1 070 873 байта (framework-dependent)
dist\selfcontained-1.5.1\DummyWarContentManager\DummyWarContentManager.exe — 162 620 206 байт (self-contained)
version.txt — 1.5.1; build-variant.txt — framework-dependent / self-contained
```

## Автотесты

`DWCM.SelfTest` (Release): **111 PASS / 0 FAIL, ALL TESTS PASSED**.

Из них 34 теста миссий из 1.5.0 и 16 новых тестов карт/адаптации:

- `MissionMaps`: `SummerSteppe` — карта 0.0.6 («Fields of Sorrow»); `EasternBattle`, `DeadGround`, `CombatZone` — только 0.0.5 («Eastern Battle», «Dead Ground», «Ruined Town»); неизвестная карта не считается ни 0.0.6, ни 0.0.5;
- миссия для `EasternBattle` по-прежнему распознаётся как миссия, но помечается «не для 0.0.6», в Summary показывается человекочитаемая карта;
- `MissionFile.RemapMap`: меняется только `Map`, все остальные поля (записи, координаты, брифинг, статистика) совпадают с исходником (сравнение `JsonNode.DeepEquals`); пустая карта отклоняется;
- установка без адаптации сохраняет `Map=EasternBattle`; установка с `adaptMissionsForModern=true` записывает миссию на `SummerSteppe` с тем же составом;
- `AdaptMissionForModern`: переписывает установленный файл на месте, исходник с `EasternBattle` лежит в `backups\missions\...`, повторная адаптация — безопасный no-op;
- остальные 61 тест (`.dwm`, профили, сборки 0.0.5, каталог, zip-slip, updater) — PASS.

## Найденная причина: «Операция "Tamplier"» не появлялась в игре

- Файл `Tamplier_.json` (175 931 байт) — миссия формата 0.0.5: `Map = EasternBattle`, 32 бойца, 2 машины, 126 объектов.
- В DummyWar 0.0.6 в списке сцен (`data.unity3d`) только `SummerSteppe`; проверено экспериментом: копии той же миссии с `Map=SummerSteppe` появляются в Missions, а с `EasternBattle`, `DeadGround`, `CombatZone` — нет. Формат 0.0.5 (без полей Sky/Rules/PrimaryLook) игра принимает: `TEST-2` (обычный JSON с `Map=SummerSteppe`) отобразился и запустился.
- Значит, Content Manager устанавливал файл правильно, но игра не показывает миссии для отсутствующих в ней карт.

## Исправление и проверка

- Вкладка «Миссии» в Content Manager 1.5.1 для «Операция "Tamplier"» показала: `Eastern Battle · только 0.0.5`, предупреждение «В DummyWar 0.0.6 не появится: карта EasternBattle есть только в 0.0.5…» и кнопку **«Для 0.0.6»**.
- Нажатие «Для 0.0.6» → подтверждение → `AdaptMissionForModern`: `Map` стал `SummerSteppe`, размер файла 137 461 байт, исходник 175 931 байт сохранён в `C:\Users\Egor\AppData\Local\DummyWarContentManager\backups\missions\20261215-183419\Операция _Tamplier_.json`; в списке строка стала `Fields of Sorrow`, предупреждение и кнопка исчезли.
- DummyWar 0.0.6 запущен заново, главное меню → **Missions**: отображаются **«Операция "Tamplier"»** (`Fields of Sorrow · your own`, брифинг, Play) и **«Трёхглавый Орёл»**. Скриншот: `docs\missions-game-0.0.6-tamplier.png`.
- Копия «Tamplier» с `Map=SummerSteppe` запущена кнопкой Play: загрузилась карта, идёт бой (ALPHA SQUAD 15, BRAVO SQUAD 11, таймер, цель «Destroy the enemy»). Расстановка и координаты при адаптации не менялись, поэтому на новой карте возможны неточности — это указано в предупреждении менеджера.

## Ограничения

- Официальный DummyWar Launcher (Smiling Snail Studios, Electron 1.0.2) миссии не устанавливает и не адаптирует: в его коде нет работы с миссиями. Это делает DummyWar Content Manager.
- Адаптация меняет только карту; это не полноценный перенос геометрии/укрытий со старой карты на SummerSteppe.
- Список карт 0.0.6 зашит в менеджер (`SummerSteppe`); если игра получит новые карты, потребуется обновление списка.

## Артефакты

- `dist\DummyWarContentManager\DummyWarContentManager.exe` — framework-dependent
- `dist\DummyWarContentManager-1.5.1.zip` — framework-dependent, с `assets`
- `dist\DummyWarContentManager-1.5.1-selfcontained.zip` — self-contained, с `assets`
- `dist\SHA256SUMS.txt` — контрольные суммы (обновляется при перепаковке)
