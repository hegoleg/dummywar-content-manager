using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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

        // --- library mods use a payload/ wrapper (as ArchiveInstaller creates) ---
        var pluginRoot = Path.Combine(temp, "mods", "plugin");
        WriteFile(pluginRoot, "payload/TestPlugin.dll", "plugin-binary");
        WriteFile(pluginRoot, "payload/data/config.cfg", "cfg");
        WriteFile(pluginRoot, "payload/TestPlugin.cfg", "[General]\nEnabled = true\n");
        WriteFile(pluginRoot, "mod.json", "{\"id\":\"plugin\"}");
        var pluginMod = new InstalledMod
        {
            Id = "plugin",
            Title = "Test Plugin",
            Kind = ContentKind.LegacyPlugin,
            StoragePath = pluginRoot
        };

        // Backward compatibility: an older/hand-made library entry without payload/.
        var flatPluginRoot = Path.Combine(temp, "mods", "flat-plugin");
        WriteFile(flatPluginRoot, "FlatPlugin.dll", "flat-binary");
        WriteFile(flatPluginRoot, "FlatPlugin.cfg", "[General]\nEnabled = true\n");
        var flatPluginMod = new InstalledMod
        {
            Id = "flat-plugin",
            Title = "Flat Plugin",
            Kind = ContentKind.LegacyPlugin,
            StoragePath = flatPluginRoot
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
            bepInExResult = service.Prepare(bepInExBuild, game, new[] { pluginMod, flatPluginMod });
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
                MustFile(b.Root, Path.Combine("BepInEx", "config", "TestPlugin.cfg"));
                MustNotExist(b.Root, Path.Combine("BepInEx", "plugins", "Test_Plugin", "mod.json"));
                MustNotExist(b.Root, Path.Combine("BepInEx", "plugins", "Test_Plugin", "payload"));
                MustFile(b.Root, "DWCM_BUILD.json");

                var manifest = File.ReadAllText(Path.Combine(b.Root, "DWCM_BUILD.json"));
                if (!manifest.Contains("\"modIds\"", StringComparison.Ordinal))
                    throw new Exception("DWCM_BUILD.json не содержит modIds.");
                if (!manifest.Contains("\"plugin\"", StringComparison.Ordinal))
                    throw new Exception("DWCM_BUILD.json не содержит id мода.");
            });

            Check(report, "Legacy/BepInEx/flat-library-fallback", () =>
            {
                MustFile(b.Root, Path.Combine("BepInEx", "plugins", "Flat_Plugin", "FlatPlugin.dll"));
                MustFile(b.Root, Path.Combine("BepInEx", "config", "FlatPlugin.cfg"));
            });

            Check(report, "Legacy/BepInEx/ini", () =>
            {
                AssertIniValue(Path.Combine(b.Root, "doorstop_config.ini"), "General", "enabled", "true");
                AssertIniValue(Path.Combine(b.Root, "doorstop_config.ini"), "General", "target_assembly",
                    @"BepInEx\core\BepInEx.Preloader.dll");
            });

            Check(report, "Legacy/BepInEx/validate", () => MustBeEmpty(service.Validate(bepInExBuild), "Validate"));
        }

        // --- production installer -> library -> build (real payload layout) ---
        var archives = Path.Combine(temp, "archives");
        var overlayZip = Path.Combine(archives, "real-overlay.zip");
        WriteZip(overlayZip,
            ("BepInEx/plugins/RealLayout/RealLayout.dll", "overlay-dll"),
            ("readme.txt", "overlay-readme"),
            ("DummyWar.Multiplayer.dll", "overlay-dwmp"));
        var inspector = new ArchiveInspector(paths);
        var archiveInstaller = new ArchiveInstaller(paths, new ModStore(paths));

        ArchiveInspection? overlayInspection = null;
        Check(report, "Legacy/real-overlay/classified", () =>
        {
            overlayInspection = inspector.Inspect(overlayZip);
            if (overlayInspection.Kind != ContentKind.Overlay)
                throw new Exception("Ожидался Overlay, получено " + overlayInspection.Kind);
        });

        InstalledMod? realOverlay = null;
        Check(report, "Legacy/real-overlay/installed-with-payload", () =>
        {
            if (overlayInspection == null) throw new Exception("Нет результата Inspect.");
            realOverlay = archiveInstaller.InstallLegacy(overlayInspection, "selftest");
            MustFile(realOverlay.StoragePath, Path.Combine("payload", "BepInEx", "plugins", "RealLayout", "RealLayout.dll"));
        });

        var overlayBuild = NewBuild("real-overlay-layout", LegacyLoader.BepInEx);
        BuildResult? overlayResult = null;
        Check(report, "Legacy/real-overlay/prepare", () =>
        {
            if (realOverlay == null) throw new Exception("Мод не установлен.");
            overlayResult = service.Prepare(overlayBuild, game, new[] { realOverlay });
        });

        if (overlayResult is { } ov)
        {
            Check(report, "Legacy/real-overlay/layout", () =>
            {
                var dll = Path.Combine(ov.Root, "BepInEx", "plugins", "RealLayout", "RealLayout.dll");
                if (!File.Exists(dll) || File.ReadAllText(dll) != "overlay-dll")
                    throw new Exception("DLL оверлея не попала в BepInEx/plugins от корня сборки.");
                MustFile(ov.Root, "readme.txt");
                MustNotExist(ov.Root, "payload");
                MustNotExist(ov.Root, Path.Combine("BepInEx", "plugins", "RealLayout", "payload"));
            });
        }

        var flatZip = Path.Combine(archives, "real-plugin.zip");
        WriteZip(flatZip,
            ("ProbePlugin.dll", "flat-dll"),
            ("ProbePlugin.cfg", "[General]\nEnabled = true\n"),
            ("assets/data.bin", "plugin-data"));
        var flatInspection = inspector.Inspect(flatZip);
        var realPlugin = archiveInstaller.InstallLegacy(flatInspection, "selftest");
        var realPluginBuild = NewBuild("real-plugin-layout", LegacyLoader.BepInEx);
        BuildResult? realPluginResult = null;
        Check(report, "Legacy/real-plugin/prepare", () =>
        {
            MustFile(realPlugin.StoragePath, Path.Combine("payload", "ProbePlugin.dll"));
            realPluginResult = service.Prepare(realPluginBuild, game, new[] { realPlugin });
        });

        if (realPluginResult is { } rp)
        {
            Check(report, "Legacy/real-plugin/layout", () =>
            {
                MustFile(rp.Root, Path.Combine("BepInEx", "plugins", "ProbePlugin", "ProbePlugin.dll"));
                MustFile(rp.Root, Path.Combine("BepInEx", "plugins", "ProbePlugin", "assets", "data.bin"));
                MustFile(rp.Root, Path.Combine("BepInEx", "config", "ProbePlugin.cfg"));
                MustNotExist(rp.Root, Path.Combine("BepInEx", "plugins", "ProbePlugin", "payload"));
            });
        }

        // An overlay can also carry DWMP's loader DLL; Doorstop must find it inside payload/.
        var gameNoDwmp = Path.Combine(temp, "DummyWar-nodwmp");
        WriteFile(gameNoDwmp, "DummyWar.exe", "fake-dummywar-exe");
        WriteFile(gameNoDwmp, "UnityPlayer.dll", "fake");
        WriteFile(gameNoDwmp, "winhttp.dll", "base-winhttp");
        WriteFile(gameNoDwmp, "doorstop_config.ini", "[General]\nenabled=false\n");
        Directory.CreateDirectory(Path.Combine(gameNoDwmp, "DummyWar_Data", "Managed"));
        Directory.CreateDirectory(Path.Combine(gameNoDwmp, "MonoBleedingEdge"));
        var gameNoDwmpInfo = new GameInstallInfo { Root = gameNoDwmp, Kind = GameKind.Legacy, Version = "0.0.5" };
        var overlayDoorstop = NewBuild("real-overlay-doorstop", LegacyLoader.Doorstop);
        BuildResult? overlayDoorstopResult = null;
        Check(report, "Legacy/real-overlay/prepare-doorstop", () =>
        {
            if (realOverlay == null) throw new Exception("Мод не установлен.");
            overlayDoorstopResult = service.Prepare(overlayDoorstop, gameNoDwmpInfo, new[] { realOverlay });
        });

        if (overlayDoorstopResult is { } od)
        {
            Check(report, "Legacy/real-overlay/doorstop-uses-payload-loader", () =>
            {
                var loader = Path.Combine(od.Root, "DummyWar.Multiplayer.dll");
                if (!File.Exists(loader) || File.ReadAllText(loader) != "overlay-dwmp")
                    throw new Exception("DummyWar.Multiplayer.dll оверлея не найден в payload/.");
                MustFile(od.Root, Path.Combine("BepInEx", "plugins", "RealLayout", "RealLayout.dll"));
            });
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

    private static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var entry = zip.CreateEntry(name).Open();
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            entry.Write(bytes, 0, bytes.Length);
        }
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
