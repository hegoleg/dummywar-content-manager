using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using DWCM.Core;

namespace DWCM.SelfTest;

public static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        int failed = 0;
        void Report(string name, bool ok, string? detail)
        {
            Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name + (ok || string.IsNullOrWhiteSpace(detail) ? "" : " — " + detail));
            if (!ok) failed++;
        }

        if (args.Length >= 3 && args[0] == "--migrate")
        {
            try
            {
                var paths = new AppPaths();
                var analyzer = new MigrationAnalyzer(paths);
                var output = Path.GetFullPath(args[1]);
                Directory.CreateDirectory(output);
                var failures = 0;
                foreach (var input in args.Skip(2))
                {
                    if (!File.Exists(input) && !Directory.Exists(input)) continue;
                    Console.WriteLine("=== " + input);
                    var report = analyzer.Analyze(input, Path.Combine(output, ModStore.Slug(Path.GetFileNameWithoutExtension(input))),
                        new Progress<string>(Console.WriteLine));
                    Console.WriteLine("Verdict: " + report.Verdict);
                    Console.WriteLine("Summary: " + report.Summary);
                    Console.WriteLine("Report: " + report.MarkdownPath);
                    Console.WriteLine("Skeleton: " + report.SkeletonDir);
                    if (report.Blockers > 0) failures++;
                }
                return failures == 0 ? 0 : 1;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 2; }
        }

        if (args.Length >= 1 && args[0] == "--games")
        {
            var s = new AppServices();
            Console.WriteLine("Games: " + s.Games.Count);
            foreach (var g in s.Games) Console.WriteLine($"  {g.Kind} {g.Version} {g.Root} exists={g.Exists}");
            Console.WriteLine("ModernGame: " + (s.ModernGame?.Root ?? "<null>"));
            Console.WriteLine("LegacyGame: " + (s.LegacyGame?.Root ?? "<null>"));
            return 0;
        }

        if (args.Length >= 1 && args[0] == "--bepinex-e2e")
        {
            try
            {
                var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "dwcm-bep-" + Guid.NewGuid().ToString("N")));
                var installer = new BepInExInstaller(paths);
                Console.WriteLine("Installed before: " + installer.IsInstalled);
                installer.EnsureAsync(new Progress<string>(Console.WriteLine)).GetAwaiter().GetResult();
                Console.WriteLine("Installed after: " + installer.IsInstalled);
                Console.WriteLine("Preloader: " + File.Exists(Path.Combine(paths.BepInExDir, "BepInEx", "core", "BepInEx.Preloader.dll")));
                return installer.IsInstalled ? 0 : 4;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 5; }
        }

        if (args.Length >= 1 && args[0] == "--smoke-launch")
            return SmokeLaunch.Run();
        if (args.Length >= 1 && args[0] == "--modern-e2e")
            return ModernE2E.Run();
        if (args.Length >= 1 && args[0] == "--smoke-dwmp")
            return DwmpSmoke.Run();

        if (args.Length >= 2 && args[0] == "--mission-install")
        {
            try
            {
                var services = new AppServices();
                Console.WriteLine("Missions dir: " + services.Missions.Directory);
                var adapt = args.Skip(2).Any(a => string.Equals(a, "--adapt", StringComparison.OrdinalIgnoreCase));
                if (adapt) Console.WriteLine("Mode: adapt missions to " + MissionMaps.ModernMap + " for 0.0.6");
                var installed = services.InstallArchive(args[1], null, null, new Progress<string>(Console.WriteLine), "local", adapt);
                Console.WriteLine($"Installed: {installed.KindText} «{installed.Title}»");
                foreach (var m in services.Missions.All())
                    Console.WriteLine($"  «{m.Title}» | {m.Map} | {m.Soldiers}/{m.Vehicles}/{m.Objects} | {m.FilePath}");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("Mission install failed: " + ex); return 2; }
        }

        Console.WriteLine("DummyWar Content Manager — self-test");
        Console.WriteLine("====================================");

        try { ModernTests.Run(Report); }
        catch (Exception ex) { Report("ModernTests crashed", false, ex.ToString()); }
        try { LegacyTests.Run(Report); }
        catch (Exception ex) { Report("LegacyTests crashed", false, ex.ToString()); }
        try { CatalogTests.Run(Report); }
        catch (Exception ex) { Report("CatalogTests crashed", false, ex.ToString()); }
        try { UpdateTests.Run(Report); }
        catch (Exception ex) { Report("UpdateTests crashed", false, ex.ToString()); }
        try { UpdateInstallTests.Run(Report); }
        catch (Exception ex) { Report("UpdateInstallTests crashed", false, ex.ToString()); }
        try { ArchiveTests.Run(Report); }
        catch (Exception ex) { Report("ArchiveTests crashed", false, ex.ToString()); }
        try { MissionTests.Run(Report); }
        catch (Exception ex) { Report("MissionTests crashed", false, ex.ToString()); }

        if (args.Length >= 1 && args[0] == "--integration")
        {
            try { IntegrationTests.Run(Report); }
            catch (Exception ex) { Report("IntegrationTests crashed", false, ex.ToString()); }
            Console.WriteLine("====================================");
            Console.WriteLine(failed == 0 ? "ALL TESTS PASSED" : failed + " TEST(S) FAILED");
            return failed == 0 ? 0 : 1;
        }

        Console.WriteLine("====================================");
        Console.WriteLine(failed == 0 ? "ALL TESTS PASSED" : failed + " TEST(S) FAILED");

        if (args.Length >= 1 && args[0] == "--catalog")
        {
            try
            {
                var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "dwcm-catalog-" + Guid.NewGuid().ToString("N")));
                var client = new CatalogClient(paths);
                var items = client.FetchAllAsync(new Progress<string>(Console.WriteLine)).GetAwaiter().GetResult();
                Console.WriteLine($"Catalog items: {items.Count}");
                foreach (var item in items.Take(8))
                    Console.WriteLine($"  {item.Category} | {item.Title} | {item.Version} | external={item.External} | id={item.Id}");
                if (args.Length >= 3 && args[1] == "--download")
                {
                    var chosen = items.FirstOrDefault(i => i.Id.StartsWith(args[2], StringComparison.OrdinalIgnoreCase));
                    if (chosen == null) throw new InvalidOperationException("Not found: " + args[2]);
                    var dest = Path.Combine(paths.CacheDir, "live-download.zip");
                    var result = client.DownloadAsync(chosen.Id, dest, new Progress<(long done, long total)>(p => Console.WriteLine($"  {p.done}/{p.total}"))).GetAwaiter().GetResult();
                    Console.WriteLine("Downloaded: " + result + " (" + new FileInfo(result).Length + " bytes)");
                }
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 2; }
        }

        if (args.Length >= 2 && args[0] == "--inspect")
        {
            try
            {
                var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "dwcm-inspect-" + Guid.NewGuid().ToString("N")));
                var inspection = new ArchiveInspector(paths).Inspect(args[1]);
                Console.WriteLine($"Kind: {inspection.KindText}");
                Console.WriteLine($"Title: {inspection.SuggestedTitle} {inspection.SuggestedVersion}");
                Console.WriteLine($"Package: {inspection.PackageId}");
                Console.WriteLine($"Author: {inspection.Author}");
                Console.WriteLine($"Game: {inspection.GameVersion}");
                Console.WriteLine($"Reason: {inspection.Reason}");
                Console.WriteLine($"Entries: {inspection.Entries.Count}");
                if (inspection.Missions.Count > 0)
                {
                    Console.WriteLine($"Missions: {inspection.Missions.Count}");
                    foreach (var m in inspection.Missions)
                        Console.WriteLine($"  «{m.Title}» map={m.Map} ({MissionMaps.Describe(m.Map)}) modern006={MissionMaps.IsModernCompatible(m.Map)} legacyOnly={MissionMaps.IsLegacyOnly(m.Map)} soldiers={m.Soldiers} vehicles={m.Vehicles} objects={m.Objects} entry={m.SourceEntry}");
                }
                if (inspection.Manifest != null)
                {
                    Console.WriteLine($"Digest: {inspection.Manifest.Id}");
                    Console.WriteLine($"Capabilities: {string.Join(", ", inspection.Manifest.RequestedCapabilities)}");
                }
                ArchiveInspector.Cleanup(inspection);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 2; }
        }

        if (args.Length >= 2 && args[0] == "--install")
        {
            try
            {
                var cliBase = Path.Combine(Path.GetTempPath(), "dwcm-cli-" + Guid.NewGuid().ToString("N"));
                var paths = new AppPaths(cliBase, Path.Combine(cliBase, "missions"));
                var services = new AppServices(paths);
                var inspection = services.Inspector.Inspect(args[1]);
                Console.WriteLine("Detected: " + inspection.KindText + " / " + inspection.SuggestedTitle + " / " + inspection.Reason);
                if (args.Length >= 3 && args[2] == "--install-only") return failed == 0 ? 0 : 1;
                var mod = services.InstallArchive(args[1], null, null, new Progress<string>(Console.WriteLine));
                Console.WriteLine("Installed: " + mod.Id + " " + mod.Title + " -> " + mod.StoragePath);
                foreach (var m in services.Mods.All()) Console.WriteLine("  library: " + m.KindText + " " + m.Title + " " + m.StoragePath);
                return failed == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("CLI install failed: " + ex);
                return 2;
            }
        }

        return failed == 0 ? 0 : 1;
    }
}
