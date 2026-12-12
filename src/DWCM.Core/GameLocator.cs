using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DWCM.Core;

public static class GameLocator
{
    public static List<GameInstallInfo> DetectAll(AppSettings? settings = null)
    {
        var found = new List<GameInstallInfo>();

        // --- 0.0.6 via the official launcher's install.json -----------------
        try
        {
            var installRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DummyWar");
            var installJson = Path.Combine(installRoot, "install.json");
            if (File.Exists(installJson))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(installJson));
                var root = doc.RootElement;
                var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "0.0.6" : "0.0.6";
                AddCandidate(found, Path.Combine(installRoot, "game"), GameKind.Modern, version, "official launcher");
            }
        }
        catch (Exception ex) { Log.Warn("install.json: " + ex.Message); }

        // --- 0.0.6 via the launcher's settings.json -------------------------
        try
        {
            var settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DummyWar Launcher", "settings.json");
            if (File.Exists(settingsPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (doc.RootElement.TryGetProperty("installDir", out var dir))
                {
                    var value = dir.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                        AddCandidate(found, Path.Combine(value, "game"), GameKind.Modern, "0.0.6", "launcher settings");
                }
            }
        }
        catch (Exception ex) { Log.Warn("launcher settings: " + ex.Message); }

        // --- 0.0.5 locations -------------------------------------------------
        var legacy = new List<string>();
        if (settings?.LegacyGameRoot is { Length: > 0 } configured) legacy.Add(configured);
        legacy.Add(Known.DefaultLegacyRoot);
        legacy.Add(@"C:\Games\DummyWar Alpha 0.0.5 Hotfix1");
        legacy.Add(@"C:\Games\DummyWar-005");
        legacy.Add(@"C:\Games\DummyWar");
        legacy.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "DummyWar Alpha 0.0.5 Hotfix1"));
        foreach (var path in legacy.Distinct(StringComparer.OrdinalIgnoreCase))
            AddCandidate(found, path, GameKind.Legacy, "0.0.5 Hotfix1", "common path");

        // --- Any extra roots from settings ----------------------------------
        if (settings?.ModernGameRoot is { Length: > 0 } modern)
            AddCandidate(found, modern, GameKind.Modern, "0.0.6+", "settings");

        return found
            .GroupBy(g => Path.GetFullPath(g.Root), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(g => g.Kind)
            .ThenBy(g => g.Root)
            .ToList();
    }

    public static void AddCandidate(List<GameInstallInfo> list, string root, GameKind hint, string version, string source)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            root = Path.GetFullPath(root);
            var exe = Path.Combine(root, "DummyWar.exe");
            if (!File.Exists(exe)) return;

            var kind = hint;
            var managed = Path.Combine(root, "DummyWar_Data", "Managed", "Assembly-CSharp.dll");
            var il2cpp = File.Exists(Path.Combine(root, "GameAssembly.dll")) ||
                         File.Exists(Path.Combine(root, "DummyWar_Data", "il2cpp_data", "Metadata", "global-metadata.dat"));
            if (il2cpp) kind = GameKind.Modern;
            else if (File.Exists(managed)) kind = GameKind.Legacy;

            if (kind == GameKind.Legacy)
            {
                try
                {
                    var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
                    if (!string.IsNullOrWhiteSpace(info.FileVersion) && info.FileVersion != "0.0.0.0")
                        version = info.FileVersion;
                }
                catch { }
            }

            list.Add(new GameInstallInfo { Root = root, Kind = kind, Version = version, Source = source });
        }
        catch (Exception ex) { Log.Warn("game candidate " + root + ": " + ex.Message); }
    }
}

public sealed class SettingsStore
{
    private readonly AppPaths _paths;
    public AppSettings Current { get; private set; }

    public SettingsStore(AppPaths paths)
    {
        _paths = paths;
        Current = Json.Read<AppSettings>(paths.SettingsFile) ?? new AppSettings();
        if (!Current.FirstRunDone) Current.FirstRunDone = true;
    }

    public void Save()
    {
        Json.Write(_paths.SettingsFile, Current);
    }
}

public sealed class ModStore
{
    private readonly AppPaths _paths;
    public ModStore(AppPaths paths) { _paths = paths; }

    public List<InstalledMod> All()
    {
        var result = new List<InstalledMod>();
        foreach (var root in new[] { _paths.LegacyLibraryDir, _paths.ModernLibraryDir })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.GetDirectories(root))
                {
                    var mod = Json.Read<InstalledMod>(Path.Combine(dir, "mod.json"));
                    if (mod == null) continue;
                    if (string.IsNullOrEmpty(mod.StoragePath)) mod.StoragePath = dir;
                    result.Add(mod);
                }
            }
            catch (Exception ex) { Log.Warn("mod store: " + ex.Message); }
        }
        return result
            .GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(m => m.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public InstalledMod? Find(string id) => All().FirstOrDefault(m =>
        string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(m.PackageId, id, StringComparison.OrdinalIgnoreCase));

    public string Save(InstalledMod mod)
    {
        var root = mod.IsModern ? _paths.ModernLibraryDir : _paths.LegacyLibraryDir;
        Directory.CreateDirectory(root);
        var dir = Path.Combine(root, SafeName(mod.Id));
        Directory.CreateDirectory(dir);
        mod.Id = SafeName(mod.Id);
        if (string.IsNullOrEmpty(mod.StoragePath)) mod.StoragePath = dir;
        Json.Write(Path.Combine(dir, "mod.json"), mod);
        return dir;
    }

    public void Delete(InstalledMod mod)
    {
        try
        {
            var root = Path.GetFullPath(mod.IsModern ? _paths.ModernLibraryDir : _paths.LegacyLibraryDir);
            var dir = Path.GetFullPath(mod.StoragePath);
            if (dir.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
        catch (Exception ex) { Log.Error("delete mod " + mod.Id, ex); }
    }

    public static string SafeName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        s = s.Replace(' ', '_');
        return string.IsNullOrWhiteSpace(s) ? "mod" : s.Length > 72 ? s[..72] : s;
    }

    public static string Slug(string name)
    {
        var s = new string((name ?? "").ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (s.Contains("--")) s = s.Replace("--", "-");
        s = s.Trim('-');
        return string.IsNullOrEmpty(s) ? "mod" : s.Length > 48 ? s[..48].Trim('-') : s;
    }
}
