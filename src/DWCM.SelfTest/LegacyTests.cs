using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DWCM.Core;

namespace DWCM.SelfTest;

public static class LegacyTests
{
    public static void Run(Action<string, bool, string?> report)
    {
        if (report == null) throw new ArgumentNullException(nameof(report));

        var temp = Path.Combine(Path.GetTempPath(), "dwcm-legacy-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            RunAll(report, temp);
        }
        finally
        {
            try { DeleteTree(temp); } catch { }
        }
    }

    private static void RunAll(Action<string, bool, string?> report, string temp)
    {
        var gameRoot = Path.Combine(temp, "DummyWar");
        var appBase = Path.Combine(temp, "app");
        Directory.CreateDirectory(gameRoot);

        // --- fake DummyWar 0.0.5 installation ---------------------------
        WriteFile(gameRoot, "DummyWar.exe", "fake-dummywar-exe");
        var unityPlayer = new byte[4 * 1024 * 1024 + 1];
        new Random(1234).NextBytes(unityPlayer);
        WriteFile(gameRoot, "UnityPlayer.dll", unityPlayer);
        WriteFile(gameRoot, "DummyWar_Data/Managed/Assembly-CSharp.dll", "fake-managed-assembly");
        WriteFile(gameRoot, "MonoBleedingEdge/foo", "fake-mono");
        WriteFile(gameRoot, "winhttp.dll", "base-winhttp");
        WriteFile(gameRoot, "doorstop_config.ini",
            "[General]\nenabled = false\ntarget_assembly = Wrong.dll\n\n[UnityMono]\ndebug_enabled = false\n");
        WriteFile(gameRoot, ".doorstop_version", "4.3.0.0");
        WriteFile(gameRoot, "DummyWar.Multiplayer.dll", "base-dwmp-dll");
        WriteFile(gameRoot, "DummyWar_MP.ini", "[DWMP]\nEnabled = true\n");
        WriteFile(gameRoot, "steam_appid.txt", "12345");
        WriteFile(gameRoot, "README.txt", "do not copy");
        WriteFile(gameRoot, "Player.log", "do not copy");

        var gameFingerprint = Fingerprint(gameRoot);

        // --- fake manager dirs + fake installed BepInEx ------------------
        var paths = new AppPaths(appBase);
        WriteFakeBepInEx(paths);

        var installer = new BepInExInstaller(paths);
        Check(report, "Legacy/BepInEx/fake-installed", () =>
        {
            if (!installer.IsInstalled)
                throw new Exception("Тестовый BepInEx не распознан как установленный (скачивание недопустимо).");
        });

        var service = new LegacyBuildService(paths, installer);
        var game = new GameInstallInfo
        {
            Root = gameRoot,
            Kind = GameKind.Legacy,
            Version = "0.0.5"
        };

        // --- fake plugin payload ----------------------------------------
        var pluginRoot = Path.Combine(temp, "mods", "plugin");
        WriteFile(pluginRoot, "TestPlugin.dll", "plugin-binary");
        WriteFile(pluginRoot, "data/config.cfg", "cfg");
        WriteFile(pluginRoot, "mod.json", "{\"id\":\"plugin\"}");
        var pluginMod = new InstalledMod
        {
            Id = "plugin",
            Title = "Test Plugin",
            Kind = ContentKind.LegacyPlugin,
            StoragePath = pluginRoot
        };

        // --- Vanilla -----------------------------------------------------
        var vanilla = NewBuild("vanilla-test", LegacyLoader.Vanilla);
        BuildResult? vanillaResult = null;
        Check(report, "Legacy/Vanilla/prepare", () =>
        {
            vanillaResult = service.Prepare(vanilla, game, Array.Empty<InstalledMod>());
        });

        if (vanillaResult is { } v)
        {
            Check(report, "Legacy/Vanilla/layout", () =>
            {
                MustFile(v.Root, "DummyWar.exe");
                MustFile(v.Root, "UnityPlayer.dll");
                MustFile(v.Root, "steam_appid.txt");
                MustDirectory(v.Root, "DummyWar_Data");
                MustDirectory(v.Root, "MonoBleedingEdge");
                MustFile(v.Root, "DWCM_BUILD.json");

                var data = Path.Combine(v.Root, "DummyWar_Data");
                if ((File.GetAttributes(data) & FileAttributes.ReparsePoint) == 0)
                    throw new Exception("DummyWar_Data не является junction.");

                MustNotExist(v.Root, "winhttp.dll");
                MustNotExist(v.Root, "doorstop_config.ini");
                MustNotExist(v.Root, "DummyWar.Multiplayer.dll");
                MustNotExist(v.Root, "README.txt");
                MustNotExist(v.Root, "Player.log");

                if (!v.Files.Contains("DummyWar.exe", StringComparer.OrdinalIgnoreCase))
                    throw new Exception("BuildResult.Files не содержит DummyWar.exe.");

                var buildRoot = Path.GetFullPath(paths.BuildsDir) + Path.DirectorySeparatorChar;
                if (!Path.GetFullPath(v.Root).StartsWith(buildRoot, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Сборка создана вне каталога builds: " + v.Root);
            });

            Check(report, "Legacy/Vanilla/validate", () => MustBeEmpty(service.Validate(vanilla), "Validate"));

            Check(report, "Legacy/Vanilla/disk-usage", () =>
            {
                if (service.DiskUsage(vanilla) <= 0)
                    throw new Exception("DiskUsage вернул 0.");
            });
        }

        // --- Doorstop ----------------------------------------------------
        var doorstop = NewBuild("doorstop-test", LegacyLoader.Doorstop);
        BuildResult? doorstopResult = null;
        Check(report, "Legacy/Doorstop/prepare", () =>
        {
            doorstopResult = service.Prepare(doorstop, game, Array.Empty<InstalledMod>());
        });

        if (doorstopResult is { } d)
        {
            Check(report, "Legacy/Doorstop/layout", () =>
            {
                MustFile(d.Root, "winhttp.dll");
                MustFile(d.Root, "doorstop_config.ini");
                MustFile(d.Root, ".doorstop_version");
                MustFile(d.Root, "DummyWar.Multiplayer.dll");
                MustFile(d.Root, "DummyWar_MP.ini");
                MustDirectory(d.Root, "DummyWar_Data");
                MustDirectory(d.Root, "MonoBleedingEdge");

                if (File.ReadAllText(Path.Combine(d.Root, "winhttp.dll")) != "base-winhttp")
                    throw new Exception("Doorstop получил не тот winhttp.dll.");
            });

            Check(report, "Legacy/Doorstop/ini", () =>
            {
                AssertIniValue(Path.Combine(d.Root, "doorstop_config.ini"), "General", "enabled", "true");
                AssertIniValue(Path.Combine(d.Root, "doorstop_config.ini"), "General", "target_assembly",
                    "DummyWar.Multiplayer.dll");
            });

            Check(report, "Legacy/Doorstop/validate", () => MustBeEmpty(service.Validate(doorstop), "Validate"));
        }

        // --- BepInEx -----------------------------------------------------
        var bepInExBuild = NewBuild("bepinex-test", LegacyLoader.BepInEx);
        BuildResult? bepInExResult = null;
        Check(report, "Legacy/BepInEx/prepare", () =>
        {
            bepInExResult = service.Prepare(bepInExBuild, game, new[] { pluginMod });
        });

        if (bepInExResult is { } b)
        {
            Check(report, "Legacy/BepInEx/layout", () =>
            {
                MustFile(b.Root, "winhttp.dll");
                MustFile(b.Root, "doorstop_config.ini");
                MustFile(b.Root, ".doorstop_version");
                MustFile(b.Root, Path.Combine("BepInEx", "core", "BepInEx.Preloader.dll"));
                MustFile(b.Root, Path.Combine("BepInEx", "core", "BepInEx.dll"));
                MustFile(b.Root, Path.Combine("BepInEx", "plugins", "Test_Plugin", "TestPlugin.dll"));
                MustFile(b.Root, Path.Combine("BepInEx", "plugins", "Test_Plugin", "data", "config.cfg"));
                MustNotExist(b.Root, Path.Combine("BepInEx", "plugins", "Test_Plugin", "mod.json"));
                MustFile(b.Root, "DWCM_BUILD.json");

                var manifest = File.ReadAllText(Path.Combine(b.Root, "DWCM_BUILD.json"));
                if (!manifest.Contains("\"modIds\"", StringComparison.Ordinal))
                    throw new Exception("DWCM_BUILD.json не содержит modIds.");
                if (!manifest.Contains("\"plugin\"", StringComparison.Ordinal))
                    throw new Exception("DWCM_BUILD.json не содержит id мода.");
            });

            Check(report, "Legacy/BepInEx/ini", () =>
            {
                AssertIniValue(Path.Combine(b.Root, "doorstop_config.ini"), "General", "enabled", "true");
                AssertIniValue(Path.Combine(b.Root, "doorstop_config.ini"), "General", "target_assembly",
                    @"BepInEx\core\BepInEx.Preloader.dll");
            });

            Check(report, "Legacy/BepInEx/validate", () => MustBeEmpty(service.Validate(bepInExBuild), "Validate"));
        }

        // --- the base game must never be modified ------------------------
        Check(report, "Legacy/base-game/untouched", () =>
        {
            if (Fingerprint(gameRoot) != gameFingerprint)
                throw new Exception("Файлы базовой игры изменились.");

            if (Directory.Exists(Path.Combine(gameRoot, "BepInEx")))
                throw new Exception("BepInEx попал в базовую игру.");
            if (File.Exists(Path.Combine(gameRoot, "DWCM_BUILD.json")))
                throw new Exception("DWCM_BUILD.json попал в базовую игру.");
            if (File.ReadAllText(Path.Combine(gameRoot, "winhttp.dll")) != "base-winhttp")
                throw new Exception("winhttp.dll базовой игры изменён.");

            var data = Path.Combine(gameRoot, "DummyWar_Data");
            if ((File.GetAttributes(data) & FileAttributes.ReparsePoint) != 0)
                throw new Exception("DummyWar_Data базовой игры стал junction.");
        });
    }

    private static BuildDefinition NewBuild(string id, LegacyLoader loader) => new()
    {
        Id = id,
        Name = id,
        GameKind = GameKind.Legacy,
        Loader = loader,
        UpdatedAt = DateTimeOffset.Now
    };

    private static void WriteFakeBepInEx(AppPaths paths)
    {
        WriteFile(paths.BepInExDir, "winhttp.dll", "bepinex-winhttp");
        WriteFile(paths.BepInExDir, "doorstop_config.ini",
            "[General]\nenabled = false\ntarget_assembly = Wrong.dll\n");
        WriteFile(paths.BepInExDir, ".doorstop_version", "4.3.0.0");
        WriteFile(paths.BepInExDir, "BepInEx/core/BepInEx.Preloader.dll", "fake-preloader");
        WriteFile(paths.BepInExDir, "BepInEx/core/BepInEx.dll", "fake-bepinex");
        WriteFile(paths.BepInExDir, "BepInEx/config/BepInEx.cfg", "[Logging]\nEnabled = true\n");
    }

    private static void Check(Action<string, bool, string?> report, string name, Action body)
    {
        try
        {
            body();
            report(name, true, null);
        }
        catch (Exception ex)
        {
            report(name, false, ex.Message);
        }
    }

    private static void MustFile(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        if (!File.Exists(path)) throw new Exception("Нет файла: " + relative);
    }

    private static void MustNotExist(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        if (File.Exists(path) || Directory.Exists(path))
            throw new Exception("Лишний элемент в сборке: " + relative);
    }

    private static void MustDirectory(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        if (!Directory.Exists(path)) throw new Exception("Нет папки: " + relative);
    }

    private static void MustBeEmpty(List<string> items, string what)
    {
        if (items.Count != 0)
            throw new Exception(what + ": " + string.Join(", ", items));
    }

    private static void AssertIniValue(string path, string section, string key, string expected)
    {
        if (!File.Exists(path)) throw new Exception("Нет INI: " + path);

        string? currentSection = null;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                currentSection = line[1..^1];
                continue;
            }

            if (!string.Equals(currentSection, section, StringComparison.OrdinalIgnoreCase))
                continue;

            var equals = line.IndexOf('=');
            if (equals <= 0) continue;

            if (!line[..equals].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                continue;

            var actual = line[(equals + 1)..].Trim();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"[{section}] {key} = '{actual}', ожидалось '{expected}'.");
            return;
        }

        throw new Exception($"{Path.GetFileName(path)}: нет [{section}] {key}.");
    }

    private static string Fingerprint(string root)
    {
        var entries = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path) + ":" + new FileInfo(path).Length)
            .OrderBy(line => line, StringComparer.OrdinalIgnoreCase);
        return string.Join("\n", entries);
    }

    private static void WriteFile(string root, string relative, string content) =>
        WriteFile(root, relative, System.Text.Encoding.UTF8.GetBytes(content));

    private static void WriteFile(string root, string relative, byte[] content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, content);
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path)) return;

        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path, false);
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(entry, false);
                else
                    DeleteTree(entry);
            }
            else
            {
                try { File.SetAttributes(entry, FileAttributes.Normal); } catch { }
                File.Delete(entry);
            }
        }

        Directory.Delete(path, false);
    }
}
