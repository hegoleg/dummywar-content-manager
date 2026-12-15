using System;
using System.IO;

namespace DWCM.Core;

public sealed class AppPaths
{
    public string BaseDir { get; }
    public string LibraryDir { get; }
    public string LegacyLibraryDir { get; }
    public string ModernLibraryDir { get; }
    public string BuildsDir { get; }
    public string BackupsDir { get; }
    public string CacheDir { get; }
    public string LogsDir { get; }
    public string ToolsDir { get; }
    public string BepInExDir { get; }
    public string SettingsFile { get; }
    public string BuildsFile { get; }
    public string LogFile { get; }
    public string CatalogCacheFile { get; }
    public string MissionsDir { get; }

    public AppPaths(string? baseDir = null, string? missionsDir = null)
    {
        BaseDir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DummyWarContentManager");
        LibraryDir = Path.Combine(BaseDir, "library");
        LegacyLibraryDir = Path.Combine(LibraryDir, "legacy");
        ModernLibraryDir = Path.Combine(LibraryDir, "modern");
        BuildsDir = Path.Combine(BaseDir, "builds");
        BackupsDir = Path.Combine(BaseDir, "backups");
        CacheDir = Path.Combine(BaseDir, "cache");
        LogsDir = Path.Combine(BaseDir, "logs");
        ToolsDir = Path.Combine(BaseDir, "tools");
        BepInExDir = Path.Combine(ToolsDir, "BepInEx_5.4.23.6_win_x64");
        SettingsFile = Path.Combine(BaseDir, "settings.json");
        BuildsFile = Path.Combine(BaseDir, "builds.json");
        LogFile = Path.Combine(LogsDir, "dwcm.log");
        CatalogCacheFile = Path.Combine(CacheDir, "catalog.json");
        // The game reads custom missions from Documents\DummyWar\Missions (same in 0.0.5 and 0.0.6).
        MissionsDir = string.IsNullOrWhiteSpace(missionsDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DummyWar", "Missions")
            : missionsDir;
        Ensure();
    }

    public void Ensure()
    {
        foreach (var dir in new[]
                 {
                     BaseDir, LibraryDir, LegacyLibraryDir, ModernLibraryDir, BuildsDir,
                     BackupsDir, CacheDir, LogsDir, ToolsDir
                 })
        {
            try { Directory.CreateDirectory(dir); } catch { }
        }
    }

    public string ModernModsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData", "LocalLow", "Smiling Snail Studios", "DummyWar", "Mods", "Packages");

    public string ModernProfilesDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData", "LocalLow", "Smiling Snail Studios", "DummyWar", "Mods", "Profiles");

    public string ModernLogsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData", "LocalLow", "Smiling Snail Studios", "DummyWar", "Mods", "Logs");

}
