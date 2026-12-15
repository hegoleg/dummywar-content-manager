using System;
using System.Collections.Generic;
using System.IO;

namespace DWCM.Core;

public enum GameKind
{
    Unknown = 0,
    Legacy = 1,   // DummyWar 0.0.5 (Mono) - BepInEx / Doorstop
    Modern = 2    // DummyWar 0.0.6+ (IL2CPP) - .dwm packages
}

public enum ContentKind
{
    Unknown = 0,
    LegacyPlugin = 1,
    ModernPackage = 2,
    Overlay = 3,
    Mission = 4
}

public enum LegacyLoader
{
    Vanilla = 0,
    BepInEx = 1,
    Doorstop = 2,
    BepInExDwmp = 3
}

public sealed class GameInstallInfo
{
    public string Root { get; set; } = "";
    public GameKind Kind { get; set; }
    public string Version { get; set; } = "";
    public string Source { get; set; } = "";

    public string ExePath => Path.Combine(Root, "DummyWar.exe");
    public string ManagedDir => Path.Combine(Root, "DummyWar_Data", "Managed");
    public bool Exists => !string.IsNullOrEmpty(Root) && File.Exists(ExePath);
    public string Display => Kind == GameKind.Modern
        ? $"DummyWar {Version} (0.0.6+ / .dwm)"
        : $"DummyWar {Version} (0.0.5 / BepInEx)";

    public bool IsGameRunning()
    {
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("DummyWar"))
            {
                try
                {
                    if (!p.HasExited) return true;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }
}

public sealed class InstalledMod
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Version { get; set; } = "";
    public ContentKind Kind { get; set; }
    public string Author { get; set; } = "";
    public string GameVersion { get; set; } = "";
    public string Source { get; set; } = "local";
    public string SourceArchive { get; set; } = "";
    public string CatalogId { get; set; } = "";
    public string PackageId { get; set; } = "";
    public string Digest { get; set; } = "";
    public string StoragePath { get; set; } = "";
    public List<string> Files { get; set; } = new();
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.Now;

    public bool IsModern => Kind == ContentKind.ModernPackage;
    public bool IsLegacy => Kind == ContentKind.LegacyPlugin || Kind == ContentKind.Overlay;
    public string KindText => Kind switch
    {
        ContentKind.ModernPackage => ".dwm / 0.0.6",
        ContentKind.LegacyPlugin => "BepInEx / 0.0.5",
        ContentKind.Overlay => "Overlay / 0.0.5",
        ContentKind.Mission => "Миссия",
        _ => "?"
    };
}

public sealed class ArchiveEntryInfo
{
    public string FullName { get; set; } = "";
    public long Length { get; set; }
}

public sealed class ArchiveInspection
{
    public ContentKind Kind { get; set; }
    public string ArchivePath { get; set; } = "";
    public string SuggestedTitle { get; set; } = "";
    public string SuggestedVersion { get; set; } = "";
    public string PackageId { get; set; } = "";
    public string Author { get; set; } = "";
    public string GameVersion { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? DwmEntryPath { get; set; }
    public string? ExtractedDwmPath { get; set; }
    public string? TempDir { get; set; }
    public DwmManifest? Manifest { get; set; }
    public List<MissionInfo> Missions { get; set; } = new();
    public List<ArchiveEntryInfo> Entries { get; set; } = new();
    public bool IsInteresting => Kind != ContentKind.Unknown;

    public string KindText => Kind switch
    {
        ContentKind.ModernPackage => "Мод .dwm для 0.0.6",
        ContentKind.LegacyPlugin => "BepInEx-плагин для 0.0.5",
        ContentKind.Overlay => "Файлы поверх игры 0.0.5",
        ContentKind.Mission => "Миссия",
        _ => "Неизвестный архив"
    };
}

public sealed class BuildDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public GameKind GameKind { get; set; }
    public string GameRoot { get; set; } = "";
    public LegacyLoader Loader { get; set; } = LegacyLoader.BepInEx;
    public List<string> ModIds { get; set; } = new();
    public string ProfileName { get; set; } = "";
    public string BuildRoot { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    public string LoaderText => Loader switch
    {
        LegacyLoader.Vanilla => "Vanilla",
        LegacyLoader.BepInEx => "BepInEx",
        LegacyLoader.Doorstop => "DWMP (Doorstop)",
        LegacyLoader.BepInExDwmp => "BepInEx + DWMP",
        _ => Loader.ToString()
    };

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

public sealed class AppSettings
{
    public string? LegacyGameRoot { get; set; }
    public string? ModernGameRoot { get; set; }
    public string? DefaultLegacyBuildId { get; set; }
    public string? CatalogPinnedModId { get; set; }
    public string Language { get; set; } = "ru";
    public bool LaunchModernViaLauncher { get; set; }
    public bool FirstRunDone { get; set; }
    public DateTimeOffset? CatalogUpdatedAt { get; set; }
}

public sealed class ModernModEntry
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string Digest { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class ModernProfile
{
    public int SchemaVersion { get; set; } = 1;
    public string Name { get; set; } = "Default";
    public string Platform { get; set; } = "";
    public string GameVersion { get; set; } = "";
    public List<ModernModEntry> Mods { get; set; } = new();
    public List<string> Order { get; set; } = new();
}

public sealed class ModernProfileState
{
    public string Active { get; set; } = "Default";
    public List<ModernProfileSummary> List { get; set; } = new();
}

public sealed class ModernProfileSummary
{
    public string Name { get; set; } = "";
    public List<string> On { get; set; } = new();
}

public sealed class CatalogItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Version { get; set; } = "";
    public string ModVersion { get; set; } = "";
    public string Author { get; set; } = "";
    public bool Verified { get; set; }
    public bool External { get; set; }
    public string DownloadUrl { get; set; } = "";
    public string CoverId { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public int Downloads { get; set; }
    public int Likes { get; set; }
    public long UpdatedAt { get; set; }
    public string Category => Version.Contains("0.0.6", StringComparison.OrdinalIgnoreCase) ? "0.0.6" : "0.0.5";
}

public static class Known
{
    public const string ModernLocalLow = @"C:\Users\Public\AppData\LocalLow\Smiling Snail Studios\DummyWar";
    public const string DefaultLegacyRoot = @"C:\Games\DummyWar-005-Multiplayer";
    public const string BepInExVersion = "5.4.23.6";
    public const string BepInExZipUrl = "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x64_5.4.23.6.zip";
}
