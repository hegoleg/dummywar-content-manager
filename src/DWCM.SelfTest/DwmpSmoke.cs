using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DWCM.Core;

namespace DWCM.SelfTest;

public static class DwmpSmoke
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
        var build = services.Builds.All().FirstOrDefault(b => b.Name == "DWMP only");
        if (build == null)
            build = services.Builds.Create("DWMP only", GameKind.Legacy, services.LegacyGame.Root, LegacyLoader.Doorstop);
        build.Loader = LegacyLoader.Doorstop;
        build.Name = "DWMP only";
        services.Builds.Save(build);
        Console.WriteLine("Preparing " + build.Name);
        var result = services.PrepareLegacy(build);
        Console.WriteLine("Build root: " + result.Root);
        foreach (var w in result.Warnings) Console.WriteLine("WARN: " + w);
        var log = Path.Combine(result.Root, "dwmp.log");
        try { File.Delete(log); } catch { }
        services.LaunchLegacyWithoutPrepare(build);
        Console.WriteLine("Launching " + Path.Combine(result.Root, "DummyWar.exe"));
        Process? game = null;
        for (int i = 0; i < 60 && game == null; i++)
        {
            Thread.Sleep(500);
            game = Process.GetProcessesByName("DummyWar").FirstOrDefault();
        }
        if (game == null) { Console.Error.WriteLine("DummyWar did not start"); return 3; }
        Console.WriteLine("DummyWar PID: " + game.Id);
        var found = false;
        for (int i = 0; i < 40; i++)
        {
            Thread.Sleep(500);
            if (File.Exists(log)) { found = true; break; }
            if (game.HasExited) break;
        }
        Console.WriteLine("dwmp.log: " + (found ? "FOUND" : "not created"));
        if (found)
        {
            var text = File.ReadAllText(log);
            foreach (var line in text.Split('\n').Where(l => l.Contains("Multiplayer") || l.Contains("Steam") || l.Contains("manager")).Take(8))
                Console.WriteLine("  " + line.Trim());
        }
        Thread.Sleep(2000);
        try { game.CloseMainWindow(); } catch { }
        Thread.Sleep(1500);
        if (!game.HasExited) { try { game.Kill(true); } catch { } }
        return found ? 0 : 4;
    }
}
