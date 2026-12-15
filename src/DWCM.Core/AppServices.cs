using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DWCM.Core;

public sealed class AppServices
{
    public AppPaths Paths { get; }
    public SettingsStore Settings { get; }
    public ModStore Mods { get; }
    public BuildStore Builds { get; }
    public ArchiveInspector Inspector { get; }
    public ArchiveInstaller Installer { get; }
    public BepInExInstaller BepInEx { get; }
    public LegacyBuildService Legacy { get; }
    public ModernProfileStore Profiles { get; }
    public CatalogClient Catalog { get; }
    public MigrationAnalyzer Migration { get; }
    public MissionStore Missions { get; }

    public List<GameInstallInfo> Games { get; private set; } = new();
    public GameInstallInfo? ModernGame => Games.FirstOrDefault(g => g.Kind == GameKind.Modern);
    public GameInstallInfo? LegacyGame => Games.FirstOrDefault(g => g.Kind == GameKind.Legacy);

    public event Action? Changed;

    public AppServices(AppPaths? paths = null)
    {
        Paths = paths ?? new AppPaths();
        Log.FilePath = Paths.LogFile;
        Settings = new SettingsStore(Paths);
        Mods = new ModStore(Paths);
        Builds = new BuildStore(Paths);
        Inspector = new ArchiveInspector(Paths);
        Installer = new ArchiveInstaller(Paths, Mods);
        BepInEx = new BepInExInstaller(Paths);
        Legacy = new LegacyBuildService(Paths, BepInEx);
        Profiles = new ModernProfileStore(Paths.ModernProfilesDir);
        Catalog = new CatalogClient(Paths);
        Migration = new MigrationAnalyzer(Paths);
        Missions = new MissionStore(Paths);
        RefreshGames();
        try { Profiles.EnsureDefaultAndActive(); } catch (Exception ex) { Log.Warn("profiles: " + ex.Message); }
        // Source-level compatibility fix: missions made in 0.0.5 often store the Player as a vehicle passenger,
        // which makes 0.0.6 start in observer mode. Repair every such installed mission once, with backups.
        try
        {
            var repaired = Missions.RepairPlayerSpawns();
            if (repaired.Count > 0) Log.Info("Миссии с исправленным стартом игрока: " + string.Join(", ", repaired));
        }
        catch (Exception ex) { Log.Warn("missions player-start repair: " + ex.Message); }
    }

    public void RefreshGames()
    {
        Games = GameLocator.DetectAll(Settings.Current);
        var legacy = Games.FirstOrDefault(g => g.Kind == GameKind.Legacy);
        if (legacy != null) Settings.Current.LegacyGameRoot = legacy.Root;
        var modern = Games.FirstOrDefault(g => g.Kind == GameKind.Modern);
        if (modern != null) Settings.Current.ModernGameRoot = modern.Root;
        Settings.Save();
        EnsureDwmpBuild();
        Changed?.Invoke();
    }

    /// <summary>
    /// Adds the user's DWMP installation as a ready 0.0.5 build (Doorstop) and
    /// makes it the default for the "LAUNCH 0.0.5" button. No files are bundled:
    /// DWMP is copied from the user's own 0.0.5 folder when a build is launched.
    /// </summary>
    public void EnsureDwmpBuild()
    {
        if (LegacyGame == null) return;
        if (!File.Exists(Path.Combine(LegacyGame.Root, "DummyWar.Multiplayer.dll"))) return;

        var names = new[] { "DWMP Steam Mod", "DWMP only", "DWMP" };
        var builds = Builds.All();
        var build = builds.FirstOrDefault(b => b.GameKind == GameKind.Legacy &&
            names.Any(n => string.Equals(n, b.Name, StringComparison.OrdinalIgnoreCase)));
        if (build == null)
        {
            build = Builds.Create("DWMP Steam Mod", GameKind.Legacy, LegacyGame.Root, LegacyLoader.Doorstop);
        }
        else
        {
            var changed = false;
            if (!string.Equals(build.Name, "DWMP Steam Mod", StringComparison.Ordinal))
            {
                build.Name = "DWMP Steam Mod";
                changed = true;
            }
            if (build.Loader != LegacyLoader.Doorstop)
            {
                build.Loader = LegacyLoader.Doorstop;
                changed = true;
            }
            if (changed) Builds.Save(build);
        }

        if (string.IsNullOrWhiteSpace(Settings.Current.DefaultLegacyBuildId) ||
            !builds.Any(b => string.Equals(b.Id, Settings.Current.DefaultLegacyBuildId, StringComparison.Ordinal)))
        {
            Settings.Current.DefaultLegacyBuildId = build.Id;
            Settings.Save();
        }
    }

    public void NotifyChanged() => Changed?.Invoke();

    public void SetGamePath(GameKind kind, string root)
    {
        if (kind == GameKind.Modern) Settings.Current.ModernGameRoot = root;
        else Settings.Current.LegacyGameRoot = root;
        Settings.Save();
        RefreshGames();
        if (kind == GameKind.Modern && ModernGame == null)
            throw new InvalidOperationException("В этой папке не найдена DummyWar 0.0.6 (DummyWar.exe + GameAssembly.dll).");
        if (kind == GameKind.Legacy && LegacyGame == null)
            throw new InvalidOperationException("В этой папке не найдена DummyWar 0.0.5 (DummyWar.exe + DummyWar_Data/Managed).");
        NotifyChanged();
    }

    public InstalledMod InstallArchive(string archivePath, BuildDefinition? legacyBuild, string? modernProfile,
        IProgress<string>? progress = null, string source = "local", bool adaptMissionsForModern = false)
    {
        progress?.Report("Проверка архива…");
        var inspection = Inspector.Inspect(archivePath);
        Log.Info($"Архив {Path.GetFileName(archivePath)}: {inspection.KindText}. {inspection.Reason}");
        try
        {
            if (inspection.Kind == ContentKind.ModernPackage)
            {
                if (ModernGame == null) throw new InvalidOperationException("Не найдена установленная DummyWar 0.0.6.");
                if (ProcessUtil.IsGameRunning()) throw new InvalidOperationException("Закройте игру перед установкой мода.");
                progress?.Report("Установка .dwm…");
                var mod = Installer.InstallModern(inspection, Paths.ModernModsDir, source);
                try
                {
                    Profiles.EnsureDefaultAndActive();
                    Profiles.Unpin(mod.PackageId, mod.Version);
                    var target = modernProfile;
                    if (string.IsNullOrWhiteSpace(target)) target = Profiles.State().Active;
                    if (target != "Vanilla") Profiles.SetMod(target, mod.PackageId, true, mod.Version);
                }
                catch (Exception ex) { Log.Warn("profile update: " + ex.Message); }
                NotifyChanged();
                return mod;
            }

            if (inspection.Kind == ContentKind.Mission)
            {
                // Missions are plain JSON in Documents\DummyWar\Missions and are read by both
                // the 0.0.6 and 0.0.5 games; no game installation or launcher is needed to install one.
                if (inspection.Missions.Count == 0) throw new InvalidDataException("В файле не найдено ни одной миссии DummyWar.");
                progress?.Report("Установка миссии…");
                var remap = adaptMissionsForModern ? MissionMaps.ModernMap : null;
                var installed = Missions.Install(archivePath, inspection.Missions, progress == null ? null : s => progress.Report(s), remap);
                var first = installed[0];
                var title = installed.Count == 1 ? first.Title : $"«{first.Title}» (+ ещё {installed.Count - 1})";
                Log.Info("Миссии установлены в " + Paths.MissionsDir + ": " + string.Join(", ", installed.Select(m => m.Title)));
                NotifyChanged();
                return new InstalledMod
                {
                    Id = "missions", Title = title, Kind = ContentKind.Mission, GameVersion = "0.0.6 / 0.0.5",
                    Source = source, SourceArchive = archivePath, StoragePath = Paths.MissionsDir,
                    Files = installed.Select(m => m.FilePath).ToList(), InstalledAt = DateTimeOffset.Now
                };
            }

            if (inspection.Kind is ContentKind.LegacyPlugin or ContentKind.Overlay)
            {
                if (LegacyGame == null) throw new InvalidOperationException("Не найдена установленная DummyWar 0.0.5.");
                progress?.Report("Распаковка мода…");
                var mod = Installer.InstallLegacy(inspection, source);
                var build = legacyBuild ?? Builds.All().FirstOrDefault(b => b.GameKind == GameKind.Legacy);
                if (build == null)
                {
                    build = Builds.Create("Моды 0.0.5", GameKind.Legacy, LegacyGame.Root, LegacyLoader.BepInEx);
                }
                if (!build.ModIds.Contains(mod.Id)) build.ModIds.Add(mod.Id);
                if (build.Loader == LegacyLoader.Vanilla) build.Loader = LegacyLoader.BepInEx;
                Builds.Save(build);
                NotifyChanged();
                return mod;
            }

            throw new InvalidDataException(string.IsNullOrWhiteSpace(inspection.Reason)
                ? "Не понял, что это за архив."
                : inspection.Reason);
        }
        finally
        {
            ArchiveInspector.Cleanup(inspection);
        }
    }

    public void RemoveMission(MissionInfo mission)
    {
        Missions.Remove(mission);
        NotifyChanged();
    }

    /// <summary>Puts the Player entry of every installed mission on foot if it was a vehicle passenger (0.0.6 observer bug).</summary>
    public List<string> RepairMissionPlayers()
    {
        var repaired = Missions.RepairPlayerSpawns();
        if (repaired.Count > 0) NotifyChanged();
        return repaired;
    }

    /// <summary>Adapts an installed mission to the 0.0.6 map (SummerSteppe) in place, with a backup.</summary>
    public MissionInfo AdaptMissionForModern(MissionInfo mission, string mapKey = MissionMaps.ModernMap)
    {
        var adapted = Missions.AdaptMap(mission, mapKey);
        NotifyChanged();
        return adapted;
    }

    public void RemoveMod(InstalledMod mod)
    {
        if (ProcessUtil.IsGameRunning()) throw new InvalidOperationException("Закройте игру перед удалением мода.");
        Installer.Remove(mod, Paths.ModernModsDir);
        foreach (var b in Builds.All())
        {
            if (b.ModIds.Remove(mod.Id)) Builds.Save(b);
        }
        if (mod.IsModern)
        {
            try { Profiles.Forget(mod.PackageId); } catch (Exception ex) { Log.Warn("profile forget: " + ex.Message); }
        }
        NotifyChanged();
    }

    public BuildDefinition CreateLegacyBuild(string name, LegacyLoader loader)
    {
        if (LegacyGame == null) throw new InvalidOperationException("Не найдена DummyWar 0.0.5.");
        var build = Builds.Create(name, GameKind.Legacy, LegacyGame.Root, loader);
        NotifyChanged();
        return build;
    }

    public BuildResult PrepareLegacy(BuildDefinition build, IProgress<string>? progress = null)
    {
        if (LegacyGame == null) throw new InvalidOperationException("Не найдена DummyWar 0.0.5.");
        var mods = Mods.All();
        progress?.Report("Подготовка сборки…");
        var shim = Path.Combine(AppContext.BaseDirectory, "assets", "DWMP.BepInExShim.dll");
        var result = Legacy.Prepare(build, LegacyGame, mods.Where(m => build.ModIds.Contains(m.Id)).ToList(), shim);
        foreach (var w in result.Warnings) Log.Warn(w);
        progress?.Report("Сборка готова: " + result.Root);
        NotifyChanged();
        return result;
    }

    public void LaunchLegacy(BuildDefinition build)
    {
        if (ProcessUtil.IsGameRunning()) throw new InvalidOperationException("DummyWar уже запущена.");
        PrepareLegacy(build);
        Legacy.Launch(build);
        Log.Info("Запуск сборки: " + build.Name);
    }

    public void LaunchLegacyWithoutPrepare(BuildDefinition build)
    {
        if (ProcessUtil.IsGameRunning()) throw new InvalidOperationException("DummyWar уже запущена.");
        Legacy.Launch(build);
    }

    public void LaunchModern(string profile)
    {
        if (ModernGame == null) throw new InvalidOperationException("Не найдена DummyWar 0.0.6.");
        if (ProcessUtil.IsGameRunning()) throw new InvalidOperationException("DummyWar уже запущена.");
        Profiles.EnsureDefaultAndActive();
        if (!Profiles.SetActive(profile))
            throw new InvalidOperationException("Профиль не найден: " + profile);
        if (Settings.Current.LaunchModernViaLauncher)
        {
            var launcher = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "dummywar-launcher", "DummyWar Launcher.exe");
            if (File.Exists(launcher))
            {
                ProcessUtil.Launch(launcher, Path.GetDirectoryName(launcher)!);
                Log.Info("Запущен официальный лаунчер (профиль " + profile + ")");
                return;
            }
        }
        ProcessUtil.Launch(ModernGame.ExePath, ModernGame.Root);
        Log.Info("Запуск DummyWar 0.0.6, профиль: " + profile);
    }

    public ModernProfileState ModernState() => Profiles.State();

    public List<InstalledMod> ModernMods() => Mods.All().Where(m => m.IsModern).ToList();
    public List<InstalledMod> LegacyMods() => Mods.All().Where(m => m.IsLegacy).ToList();

    public async Task EnsureBepInExAsync(IProgress<string>? progress = null)
    {
        await BepInEx.EnsureAsync(progress);
        NotifyChanged();
    }

    public async Task<List<CatalogItem>> RefreshCatalogAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var items = await Catalog.FetchAllAsync(progress, ct);
        Settings.Current.CatalogUpdatedAt = DateTimeOffset.Now;
        Settings.Save();
        NotifyChanged();
        return items;
    }

    public async Task<InstalledMod> InstallCatalogAsync(CatalogItem item, BuildDefinition? legacyBuild, string? modernProfile,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (item.External)
            throw new InvalidOperationException("Этот мод размещён автором на внешнем сайте: " + item.DownloadUrl);
        var temp = Path.Combine(Paths.CacheDir, "downloads");
        Directory.CreateDirectory(temp);
        var file = Path.Combine(temp, item.Id + ".zip");
        progress?.Report("Скачивание: " + item.Title);
        var lastPercent = -1;
        var lastReport = DateTime.UtcNow;
        var downloadProgress = new Progress<(long done, long total)>(p =>
        {
            var percent = p.total > 0 ? (int)(p.done * 100 / p.total) : -1;
            if (percent >= 0)
            {
                if (percent == lastPercent) return;
                lastPercent = percent;
            }
            else
            {
                if ((DateTime.UtcNow - lastReport).TotalMilliseconds < 250) return;
                lastReport = DateTime.UtcNow;
            }

            var doneMb = p.done / 1024.0 / 1024.0;
            var text = "Скачивание: " + doneMb.ToString("0.0") + " МБ";
            if (p.total > 0)
            {
                var totalMb = p.total / 1024.0 / 1024.0;
                text += " из " + totalMb.ToString("0.0") + " МБ";
                if (percent >= 0) text += " (" + percent + "%)";
            }
            progress?.Report(text);
        });
        await Catalog.DownloadAsync(item.Id, file, downloadProgress, ct);
        try
        {
            var mod = InstallArchive(file, legacyBuild, modernProfile, progress == null ? null : new Progress<string>(s => progress.Report(s)), "catalog");
            if (mod.Kind != ContentKind.Mission && !string.IsNullOrWhiteSpace(item.Id))
            {
                mod.CatalogId = item.Id;
                Mods.Save(mod);
            }
            return mod;
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }
}
