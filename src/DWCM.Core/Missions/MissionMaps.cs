using System;
using System.Collections.Generic;

namespace DWCM.Core;

/// <summary>
/// Map keys used inside DummyWar mission files (Scenario.Map) and their human names.
/// DummyWar 0.0.6 ships only the SummerSteppe scene ("Fields of Sorrow"); missions whose
/// Map points to an old 0.0.5 map are silently skipped by the 0.0.6 Missions menu.
/// </summary>
public static class MissionMaps
{
    public const string ModernMap = "SummerSteppe";
    public const string ModernMapDisplay = "Fields of Sorrow";

    private static readonly Dictionary<string, string> DisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SummerSteppe"] = ModernMapDisplay,
        ["EasternBattle"] = "Eastern Battle",
        ["DeadGround"] = "Dead Ground",
        ["CombatZone"] = "Ruined Town"
    };

    private static readonly HashSet<string> ModernMaps = new(StringComparer.OrdinalIgnoreCase) { "SummerSteppe" };
    private static readonly HashSet<string> LegacyMaps = new(StringComparer.OrdinalIgnoreCase) { "CombatZone", "EasternBattle", "DeadGround" };

    /// <summary>True when the installed DummyWar 0.0.6 can show and load this mission on its map.</summary>
    public static bool IsModernCompatible(string? map) =>
        !string.IsNullOrWhiteSpace(map) && ModernMaps.Contains(map.Trim());

    /// <summary>True for maps that exist in DummyWar 0.0.5 only.</summary>
    public static bool IsLegacyOnly(string? map) =>
        !string.IsNullOrWhiteSpace(map) && LegacyMaps.Contains(map.Trim()) && !ModernMaps.Contains(map.Trim());

    public static bool IsKnown(string? map) =>
        !string.IsNullOrWhiteSpace(map) && (ModernMaps.Contains(map.Trim()) || LegacyMaps.Contains(map.Trim()));

    public static string DisplayName(string? map)
    {
        var key = (map ?? "").Trim();
        if (key.Length == 0) return "";
        return DisplayNames.TryGetValue(key, out var name) ? name : key;
    }

    /// <summary>Human-readable map: "Fields of Sorrow (SummerSteppe)" or the raw key when unknown.</summary>
    public static string Describe(string? map)
    {
        var key = (map ?? "").Trim();
        if (key.Length == 0) return "не указана";
        var display = DisplayName(key);
        return string.Equals(display, key, StringComparison.OrdinalIgnoreCase) ? key : $"{display} ({key})";
    }

    /// <summary>The canonical scene key for a user-supplied map name; used before writing Map.</summary>
    public static string Canonical(string? map)
    {
        var key = (map ?? "").Trim();
        if (ModernMaps.Contains(key)) return ModernMap;
        foreach (var legacy in LegacyMaps)
            if (string.Equals(legacy, key, StringComparison.OrdinalIgnoreCase)) return legacy;
        return key;
    }
}
