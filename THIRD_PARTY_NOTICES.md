# Third-party notices

## DummyWar

DummyWar, its code, assets and trademarks belong to **Smiling Snail Studios**.
This project is unofficial and is not affiliated with or endorsed by Smiling Snail Studios.
It contains no game files. The game must be obtained from its official sources.

## BepInEx

BepInEx 5 (https://github.com/BepInEx/BepInEx) is licensed under **LGPL-2.1**.
The manager does not bundle BepInEx: it downloads the official release
`BepInEx_win_x64_5.4.23.6.zip` on demand and verifies its SHA-256 before use.
The BepInEx source code is available at the link above.

## DWMP

DummyWar Multiplayer (DWMP) belongs to its authors. See the DWMP repository
and the files supplied with it. The manager copies DWMP from the user's own
DummyWar 0.0.5 installation; it does not redistribute the game or the mod.
`DWMP.BepInExShim.dll` is a small compatibility shim compiled for this project.

## Mono BCL

`assets/MonoBcl` contains the .NET 4.5 BCL assemblies from **Mono 6.12.0.199**
(https://www.mono-project.com/), used only as a managed search-path override
for BepInEx on DummyWar 0.0.5. Mono is distributed under the MIT license and
other licenses; see https://www.mono-project.com/docs/faq/licensing/ and the
Mono source repository for the complete notices. Source code:
https://github.com/mono/mono

## Other libraries

- `Mono.Cecil` 0.11.6 (MIT) — used by the migration analyzer to read metadata of DummyWar 0.0.5 assemblies. https://github.com/jbevain/cecil
- The application uses the .NET 8 base class library and WPF.

## User content

Mods installed by the user remain the property of their authors. The manager
does not grant any rights to third-party content.
