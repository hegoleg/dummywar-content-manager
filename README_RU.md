# DummyWar Content Manager

Неофициальный менеджер контента для **DummyWar** — аналог Content Manager для Assetto Corsa: перетащил ZIP — мод установился куда надо; профили/сборки — запуск игры с разными наборами модов.

Поддерживает **обе ветки игры**:

| Игра | Загрузчик | Что ставится |
|---|---|---|
| **0.0.6+** (IL2CPP) | встроенный DWSDK | `.dwm` в `%LOCALAPPDATA%\..\LocalLow\Smiling Snail Studios\DummyWar\Mods\Packages` |
| **0.0.5 Hotfix1** (Mono) | BepInEx 5 / Doorstop / BepInEx+DWMP | DLL-плагины и оверлеи в отдельные папки сборок |

> Старые DLL-моды принципиально не работают на 0.0.6: игра собрана через IL2CPP. Менеджер определяет формат сам и не даст поставить `.dll` в 0.0.6.

## Возможности

- **Drag & drop**: ZIP, `.dwm`, папка. Автоопределение `.dwm` / BepInEx-плагина / оверлея / миссии.
- **Проверка `.dwm`**: manifest.json, checksums.json, SHA-256 каждого файла, digest пакета.
- **Профили 0.0.6**: читает и пишет родные профили игры (`Mods\Profiles`), активный профиль, включение/выключение модов.
- **Сборки 0.0.5**: изолированная папка на каждую сборку. Базовая игра не изменяется: `DummyWar_Data` и `MonoBleedingEdge` подключаются junction-ссылками, крупные файлы — hardlink.
- **Загрузчики**: Vanilla, BepInEx, DWMP (Doorstop), BepInEx + DWMP (через шим `DWMP.BepInExShim.dll`).
- **Каталог dummywar.dev**: список модов, фильтр 0.0.5/0.0.6, установка в один клик.
- **Миграция 0.0.5 → 0.0.6**: анализатор DLL/ассетов, отчёт о Harmony-патчах и заготовка DWSDK. Это не автоконвертер кода: 0.0.6 не загружает DLL.
- **BepInEx 5.4.23.6 x64**: скачивается с официального GitHub и проверяется по SHA-256.
- **Безопасность**: защита от zip-slip, лимиты размера/сжатия, подтверждение установки бинарных модов, игра не запускается во время установки/удаления.
- **Русский интерфейс**, тёмная тема.

## Где взять

Готовая сборка находится в `dist\DummyWarContentManager\DummyWarContentManager.exe` (framework-dependent, нужен .NET 8 Desktop Runtime), а готовый архив — `dist\DummyWarContentManager-1.4.0.zip`. **Папку `assets` рядом с exe нельзя удалять**: в ней лежит полная Mono BCL и шим DWMP. Для полностью автономной сборки:

```powershell
.\build.ps1 -SelfContained
```

## Как пользоваться

1. Запустить `DummyWarContentManager.exe`.
2. Убедиться, что игра найдена (слева внизу). Если нет — **Настройки → Обзор** и указать `DummyWar.exe`.
3. Перетащить ZIP в окно. Менеджер покажет, что нашёл, и спросит подтверждение.
4. **Сборки** → выбрать/создать сборку, отметить моды, **Запустить сборку**.

### 0.0.6

- Профили создаются прямо в игре; менеджер их читает и меняет.
- «Ваниль» — запуск без модов, её нельзя изменить.
- Для входа в аккаунт можно включить запуск через официальный DummyWar Launcher в настройках.

### 0.0.5

- «Сборка» — это отдельная папка `%LOCALAPPDATA%\DummyWarContentManager\builds\legacy\<id>\game` с собственной копией загрузчика и выбранных модов.
- Выбранная в шапке сборка запоминается как **сборка по умолчанию**: кнопка «ЗАПУСТИТЬ 0.0.5» запускает именно её.
- `BepInEx` скачивается в `%LOCALAPPDATA%\DummyWarContentManager\tools`.
- `DWMP` берётся из базовой папки 0.0.5 (там уже лежат `DummyWar.Multiplayer.dll`, `winhttp.dll`, `doorstop_config.ini`).
- `BepInEx + DWMP` использует шим, который вызывает `DummyWar.Multiplayer.Bootstrap.Start()` из BepInEx-плагина.

## Структура данных

```
%LOCALAPPDATA%\DummyWarContentManager\
  settings.json
  builds.json
  library\
    legacy\<id>\payload\...      DLL/конфиги/оверлей
    modern\<id>\<id>.dwm         копия .dwm
  builds\legacy\<id>\game\       изолированная сборка 0.0.5
  tools\BepInEx_5.4.23.6_win_x64
  cache\, logs\, backups\
```

В папке с exe:

```
assets\MonoBcl\...        полная Mono BCL 4.5 (для BepInEx на 0.0.5)
assets\DWMP.BepInExShim.dll
```

## Сборка из исходников

```powershell
.\build.ps1
```

Требуется .NET 8 SDK и Windows. Скрипт собирает Core, WPF-приложение, SelfTest, шим (если есть 0.0.5 и BepInEx), запускает тесты и публикует `dist\DummyWarContentManager`.

## Ограничения

- 0.0.6: `.dwm` проверяется по manifest/checksums; `signature.json` не проверяется (публичный ключ сайта не входит в менеджер).
- 0.0.5: моды — это исполняемый код. Устанавливайте только то, чему доверяете.
- Каталог dummywar.dev может меняться; внешние ссылки менеджер не скачивает.
- `BepInEx + DWMP` проверен на RealTrauma: оба загружаются, но конфликтующие моды могут не ужиться — для этого и нужны отдельные сборки.
- В логе BepInEx будет предупреждение, что Unity log forwarding недоступен: в этой игре вырезаны соответствующие методы, на загрузку модов это не влияет.

## Лицензии и права

- DummyWar и его файлы принадлежат **Smiling Snail Studios**. Проект не содержит файлов игры.
- BepInEx — LGPL-2.1, скачивается отдельно с GitHub.
- Mono BCL в `assets\MonoBcl` — Mono 6.12.0.199; лицензии Mono см. в `THIRD_PARTY_NOTICES.md`.
- DWMP — см. его репозиторий/файлы, поставляемые автором DWMP.
- Код менеджера — MIT (см. `LICENSE`).
