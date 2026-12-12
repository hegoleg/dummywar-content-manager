# DummyWar Content Manager 1.0.0

Первый публичный релиз неофициального менеджера контента для **DummyWar**.

## Что внутри

- поддержка **0.0.6+** (`.dwm`, DWSDK/Lua) и **0.0.5 Hotfix1** (BepInEx DLL, DWMP, BepInEx+DWMP);
- drag-and-drop ZIP / `.dwm` / папок;
- проверка `.dwm` по `manifest.json`, `checksums.json` и SHA-256;
- профили 0.0.6 в родном формате игры;
- изолированные сборки 0.0.5 — базовая игра не изменяется;
- сборка онлайн-мода по умолчанию: кнопка «ЗАПУСТИТЬ 0.0.5» запускает выбранную сборку (на тестовой машине — «Мой онлайн-мод (DWMP)»);
- каталог dummywar.dev;
- тёмный русский интерфейс, переключатель 0.0.6 / 0.0.5.

## Проверено

- реальный `.dwm` Battle Tweaks: checksums, установка, профиль, удаление;
- RealTrauma 0.9.1 + BepInEx 5.4.23.6 на 0.0.5;
- DWMP 0.9.7 отдельной сборкой;
- DWMP + RealTrauma одновременно через `DWMP.BepInExShim.dll`;
- запуск DWMP: `Manager created`, Steam lobby polling;
- каталог: 63 мода, скачивание;
- self-test: **ALL TESTS PASSED**.

## Установка

1. Скачайте один из архивов:
   - `DummyWarContentManager-1.0.zip` — нужен .NET 8 Desktop Runtime;
   - `DummyWarContentManager-1.0-selfcontained.zip` — ничего дополнительно не нужно.
2. Распакуйте **целиком**: рядом с exe должна остаться папка `assets` (Mono BCL + DWMP shim).
3. Запустите `DummyWarContentManager.exe`.

## Важно

- DummyWar и его файлы принадлежат **Smiling Snail Studios**. Релиз не содержит файлов игры.
- BepInEx скачивается с официального GitHub при первом использовании.
- Старые DLL-моды не работают на 0.0.6 — это ограничение IL2CPP, а не менеджера.
- Онлайн-мод в сборке 0.0.5 берётся из вашей базовой папки игры; обновляйте его там.

SHA-256 архивов смотрите в `SHA256SUMS.txt` в разделе Assets.
