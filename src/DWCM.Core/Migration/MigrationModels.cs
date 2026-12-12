using System;
using System.Collections.Generic;
using System.Linq;

namespace DWCM.Core;

public enum MigrationSeverity
{
    Info = 0,
    Warning = 1,
    Blocker = 2
}

public sealed class MigrationFinding
{
    public string Code { get; set; } = "";
    public MigrationSeverity Severity { get; set; }
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";

    public string SeverityText => Severity switch
    {
        MigrationSeverity.Blocker => "БЛОКЕР",
        MigrationSeverity.Warning => "ВНИМАНИЕ",
        _ => "ИНФО"
    };
}

public sealed class MigrationAsset
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Size { get; set; }
    public string? ExtractedPath { get; set; }
}

public sealed class MigrationReport
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Source { get; set; } = "";
    public string OutputDir { get; set; } = "";
    public string SkeletonDir { get; set; } = "";
    public string MarkdownPath { get; set; } = "";
    public string Verdict { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public bool HasDll { get; set; }
    public bool HasHarmony { get; set; }
    public bool HasGameCode { get; set; }
    public bool HasNetwork { get; set; }
    public bool HasAssets { get; set; }
    public bool HasMissions { get; set; }
    public int Patches { get; set; }
    public int GameTypeCount { get; set; }
    public int GameMemberCount { get; set; }
    public int EmbeddedResourceCount { get; set; }

    public string PluginInfo { get; set; } = "";
    public List<string> Assemblies { get; set; } = new();
    public List<string> References { get; set; } = new();
    public List<string> GameTypes { get; set; } = new();
    public List<string> GameMembers { get; set; } = new();
    public List<string> HarmonyTargets { get; set; } = new();
    public List<string> NetworkReferences { get; set; } = new();
    public List<string> EmbeddedResources { get; set; } = new();
    public List<string> ConfigKeys { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public List<MigrationFinding> Findings { get; set; } = new();
    public List<MigrationAsset> Assets { get; set; } = new();

    public int Blockers => Findings.Count(f => f.Severity == MigrationSeverity.Blocker);
    public int Warnings => Findings.Count(f => f.Severity == MigrationSeverity.Warning);
    public string VerdictShort => Verdict;
    public string CountsText => $"DLL: {Assemblies.Count} · Harmony: {Patches} · типов игры: {GameTypeCount} · ассетов: {Assets.Count}";
}
