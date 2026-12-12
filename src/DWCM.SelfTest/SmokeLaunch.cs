using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DWCM.Core;

namespace DWCM.SelfTest;

public static class SmokeLaunch
{
    public static int Run()
    {
        var paths = new AppPaths();
        var services = new AppServices(paths);
        if (services.LegacyGame == null)
        {
            Console.Error.WriteLine("0.0.5 not found");
            return 2;
        }
        var realZip = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", "Smiling Snail Studios", "DummyWar", "Mods", "Packages",
            "RealTrauma-0.9.1.zip");
        if (!File.Exists(realZip))
        {
            Console.Error.WriteLine("RealTrauma zip not found: " + realZip);
            return 2;
        }

        var existing = services.Mods.All().FirstOrDefault(m =>
            m.Title.StartsWith("RealTrauma", StringComparison.OrdinalIgnoreCase));
        var mod = existing ?? services.InstallArchive(realZip, null, null, new Progress<string>(Console.WriteLine), "smoke");
        var build = services.Builds.All().FirstOrDefault(b =>
            b.GameKind == GameKind.Legacy && b.Name == "BepInEx + RealTrauma");
        if (build == null)
        {
            build = services.Builds.Create("BepInEx + RealTrauma", GameKind.Legacy, services.LegacyGame.Root, LegacyLoader.BepInEx);
            build.Loader = LegacyLoader.BepInExDwmp;
        }
        if (!build.ModIds.Contains(mod.Id)) build.ModIds.Add(mod.Id);
        build.Name = "BepInEx + RealTrauma";
        build.Loader = LegacyLoader.BepInExDwmp;
        services.Builds.Save(build);

        Console.WriteLine("Preparing " + build.Name);
        var result = services.PrepareLegacy(build);
        Console.WriteLine("Build root: " + result.Root);
        foreach (var w in result.Warnings) Console.WriteLine("WARN: " + w);

        var log = Path.Combine(result.Root, "BepInEx", "LogOutput.log");
        try { File.Delete(log); } catch { }
        Console.WriteLine("Launching " + Path.Combine(result.Root, "DummyWar.exe"));
        services.LaunchLegacyWithoutPrepare(build);

        Process? game = null;
        for (int i = 0; i < 60 && game == null; i++)
        {
            Thread.Sleep(500);
            game = Process.GetProcessesByName("DummyWar").FirstOrDefault();
        }
        if (game == null)
        {
            Console.Error.WriteLine("DummyWar process did not start");
            return 3;
        }
        Console.WriteLine("DummyWar PID: " + game.Id);

        var found = false;
        for (int i = 0; i < 60; i++)
        {
            Thread.Sleep(500);
            if (File.Exists(log) && new FileInfo(log).Length > 0)
            {
                found = true;
                break;
            }
            if (game.HasExited) break;
        }
        Console.WriteLine("BepInEx log: " + (found ? "FOUND " + log : "not created"));
        if (found)
        {
            string text;
            using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs))
                text = sr.ReadToEnd();
            Console.WriteLine("BepInEx version line: " + text.Split('\n').FirstOrDefault(l => l.Contains("BepInEx"))?.Trim());
            Console.WriteLine("Plugins loaded: " + text.Split('\n').Count(l => l.Contains("Loading [") || l.Contains("plugin")));
        }

        Thread.Sleep(3000);
        if (!game.HasExited)
        {
            try { game.CloseMainWindow(); } catch { }
            Thread.Sleep(2000);
        }
        if (!game.HasExited)
        {
            try { game.Kill(true); } catch { }
        }
        try { game.Dispose(); } catch { }

        return found ? 0 : 4;
    }
}
