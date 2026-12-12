using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using DWCM.Core;

namespace DWCM.SelfTest;

public static class IntegrationTests
{
    public static void Run(Action<string, bool, string?> report)
    {
        var day = DateTime.Now.ToString("HHmmss");
        Console.WriteLine("Integration: real game / real archives");

        // 1. A real .dwm from dummywar.dev (downloaded before the test).
        var dwm = @"C:\Users\Egor\AppData\Local\Temp\opencode\battle-tweaks.zip";
        if (File.Exists(dwm))
        {
            var root = Path.Combine(Path.GetTempPath(), "dwcm-modern-" + Guid.NewGuid().ToString("N"));
            var paths = new AppPaths(root);
            var inspector = new ArchiveInspector(paths);
            var inspection = inspector.Inspect(dwm);
            report("real .dwm ZIP detected", inspection.Kind == ContentKind.ModernPackage, inspection.Reason);
            report("real .dwm manifest id", inspection.Manifest?.Id == "dwmods.battle-tweaks", inspection.Manifest?.Id);
            var validation = DwmPackage.Validate(inspection.ExtractedDwmPath!);
            report("real .dwm checksums", validation.Ok, string.Join("; ", validation.Errors));
            var store = new ModStore(paths);
            var installer = new ArchiveInstaller(paths, store);
            var mod = installer.InstallModern(inspection, null, "test");
            report("real .dwm installed to temp library", File.Exists(Path.Combine(mod.StoragePath, mod.Id + ".dwm")), mod.StoragePath);
            report("real .dwm digest recorded", mod.Digest.Length == 64, mod.Digest);
            ArchiveInspector.Cleanup(inspection);
            try { Directory.Delete(root, true); } catch { }
        }
        else
        {
            Console.WriteLine("  (skipped: " + dwm + " not found)");
        }

        // 2. Real 0.0.5 game + real BepInEx mod.
        var gameRoot = @"C:\Games\DummyWar-005-Multiplayer";
        var realZip = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", "Smiling Snail Studios", "DummyWar", "Mods", "Packages",
            "RealTrauma-0.9.1.zip");
        if (!File.Exists(Path.Combine(gameRoot, "DummyWar.exe")) || !File.Exists(realZip))
        {
            Console.WriteLine("  (skipped legacy integration: game or RealTrauma ZIP not found)");
            return;
        }

        var temp = Path.Combine(Path.GetTempPath(), "dwcm-legacy-" + Guid.NewGuid().ToString("N"));
        var app = new AppPaths(temp);
        // Use the already downloaded BepInEx instead of hitting the network.
        var bepSource = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DummyWarContentManager", "tools", "BepInEx_5.4.23.6_win_x64");
        if (Directory.Exists(bepSource)) CopyDir(bepSource, app.BepInExDir);
        else return;

        try
        {
            var settings = new SettingsStore(app);
            settings.Current.LegacyGameRoot = gameRoot;
            settings.Save();
            var services = new AppServices(app);
            report("real 0.0.5 detected", services.LegacyGame != null, services.LegacyGame?.Root);

            var before = Sha256(Path.Combine(gameRoot, "DummyWar.Multiplayer.dll"));
            var mod = services.InstallArchive(realZip, null, null, new Progress<string>(s => Console.WriteLine("  " + s)), "integration");
            report("real RealTrauma ZIP installed", mod.IsLegacy && mod.Files.Any(f => f.EndsWith("RealTrauma.dll", StringComparison.OrdinalIgnoreCase)), mod.StoragePath);

            var build = services.Builds.All().First(b => b.GameKind == GameKind.Legacy);
            build.Loader = LegacyLoader.BepInEx;
            build.Name = "Integration BepInEx";
            services.Builds.Save(build);
            var result = services.PrepareLegacy(build);
            var buildRoot = result.Root;
            report("legacy build DummyWar.exe", File.Exists(Path.Combine(buildRoot, "DummyWar.exe")), buildRoot);
            report("legacy build data junction", Directory.Exists(Path.Combine(buildRoot, "DummyWar_Data")), null);
            report("legacy build BepInEx preloader", File.Exists(Path.Combine(buildRoot, "BepInEx", "core", "BepInEx.Preloader.dll")), null);
            report("legacy build plugin copied", Directory.GetFiles(Path.Combine(buildRoot, "BepInEx", "plugins"), "RealTrauma.dll", SearchOption.AllDirectories).Length > 0, null);
            var ini = File.ReadAllText(Path.Combine(buildRoot, "doorstop_config.ini"));
            report("legacy build doorstop -> BepInEx", ini.Contains("enabled = true") && ini.Contains("BepInEx\\core\\BepInEx.Preloader.dll"), null);
            report("base game untouched", Sha256(Path.Combine(gameRoot, "DummyWar.Multiplayer.dll")) == before, null);

            // BepInEx + DWMP shim
            var shim = Path.Combine(@"C:\Dev\DummyWar-ContentManager\assets", "DWMP.BepInExShim.dll");
            build.Loader = LegacyLoader.BepInExDwmp;
            build.Name = "Integration BepInEx+DWMP";
            services.Builds.Save(build);
            var result2 = services.PrepareLegacy(build);
            var b2 = result2.Root;
            report("DWMP plugin copied", File.Exists(Path.Combine(b2, "BepInEx", "plugins", "DWMP", "DummyWar.Multiplayer.dll")), null);
            report("DWMP shim copied", File.Exists(Path.Combine(b2, "BepInEx", "plugins", "DWMP", "DWMP.BepInExShim.dll")), null);
            report("DWMP ini copied", File.Exists(Path.Combine(b2, "BepInEx", "plugins", "DWMP", "DummyWar_MP.ini")), null);
            var ini2 = File.ReadAllText(Path.Combine(b2, "doorstop_config.ini"));
            report("BepInEx+DWMP loader", ini2.Contains("BepInEx\\core\\BepInEx.Preloader.dll"), null);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static void CopyDir(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(source, dest));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(source, dest), true);
    }
}
