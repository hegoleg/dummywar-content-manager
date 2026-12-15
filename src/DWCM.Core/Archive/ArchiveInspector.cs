using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace DWCM.Core;

public sealed class ArchiveInspector
{
    private readonly AppPaths _paths;
    public ArchiveInspector(AppPaths paths) { _paths = paths; }

    public ArchiveInspection Inspect(string archivePath)
    {
        if (!File.Exists(archivePath)) throw new FileNotFoundException("Архив не найден", archivePath);
        var result = new ArchiveInspection { ArchivePath = archivePath };
        var ext = Path.GetExtension(archivePath).ToLowerInvariant();
        var name = Path.GetFileNameWithoutExtension(archivePath);

        if (ext == ".dwm")
        {
            var v = DwmPackage.Validate(archivePath);
            FillModern(result, v, archivePath, null);
            return result;
        }

        // A loose mission: the game's editor exports missions as plain .json files
        // (Documents\DummyWar\Missions\*.json). Telegram/Discord attachments often keep
        // that extension, but we also sniff the content in case it was renamed.
        if (ext == ".json" || MissionFile.LooksLikeJsonFile(archivePath))
        {
            var mission = MissionFile.FromDisk(archivePath, out var missionError);
            if (mission != null)
            {
                FillMission(result, new List<MissionInfo> { mission });
            }
            else
            {
                result.Kind = ContentKind.Unknown;
                result.Reason = "Это JSON, но не миссия DummyWar: " + missionError;
            }
            return result;
        }

        List<SafeZipEntry> entries;
        try { entries = SafeZip.ReadEntries(archivePath); }
        catch (Exception ex)
        {
            result.Kind = ContentKind.Unknown;
            result.Reason = "Это не ZIP-архив: " + ex.Message;
            return result;
        }

        result.Entries = entries.Select(e => new ArchiveEntryInfo { FullName = e.Name, Length = e.Length }).ToList();
        var names = entries.Select(e => e.Name).ToList();
        var lower = names.Select(n => n.ToLowerInvariant()).ToList();

        // A raw .dwm saved with the wrong extension: manifest.json + checksums.json at root.
        if (lower.Contains("manifest.json") && lower.Contains("checksums.json"))
        {
            var v = DwmPackage.Validate(archivePath);
            FillModern(result, v, archivePath, null);
            return result;
        }

        // A workshop-style ZIP with exactly one .dwm inside.
        var dwmEntries = entries.Where(e => e.Name.EndsWith(".dwm", StringComparison.OrdinalIgnoreCase)).ToList();
        if (dwmEntries.Count == 1)
        {
            var tempDir = Path.Combine(_paths.CacheDir, "inspect", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var dwmPath = Path.Combine(tempDir, Path.GetFileName(dwmEntries[0].Name));
            try
            {
                DwmPackage.ExtractZipEntry(archivePath, dwmEntries[0].Name, dwmPath);
                var v = DwmPackage.Validate(dwmPath);
                FillModern(result, v, archivePath, dwmPath);
                result.TempDir = tempDir;
                result.DwmEntryPath = dwmEntries[0].Name;
                return result;
            }
            catch (Exception ex)
            {
                result.Kind = ContentKind.Unknown;
                result.Reason = "Не удалось прочитать .dwm из архива: " + ex.Message;
                try { Directory.Delete(tempDir, true); } catch { }
                return result;
            }
        }
        if (dwmEntries.Count > 1)
        {
            result.Kind = ContentKind.Unknown;
            result.Reason = "В архиве несколько .dwm. Для установки нужен ровно один мод.";
            return result;
        }

        bool hasDir(string dir) =>
            lower.Any(n => n.Equals(dir, StringComparison.Ordinal) ||
                           n.StartsWith(dir + "/", StringComparison.Ordinal) ||
                           n.Contains("/" + dir + "/", StringComparison.Ordinal));
        bool hasFile(string file) =>
            lower.Any(n => n.Equals(file, StringComparison.Ordinal) ||
                           n.EndsWith("/" + file, StringComparison.Ordinal));

        if (hasDir("bepinex") || hasDir("dummywar_data") || hasDir("monobleedingedge") ||
            hasFile("dummywar.exe") || hasFile("winhttp.dll") ||
            hasFile("doorstop_config.ini") || hasFile("gameassembly.dll"))
        {
            result.Kind = ContentKind.Overlay;
            result.SuggestedTitle = name;
            result.SuggestedVersion = "0.0.5";
            result.Reason = "Архив содержит файлы игры или BepInEx и будет установлен поверх изолированной копии игры (оверлей).";
            return result;
        }

        var dlls = entries.Where(e => e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList();
        if (dlls.Count > 0)
        {
            result.Kind = ContentKind.LegacyPlugin;
            result.SuggestedVersion = "0.0.5";
            result.Reason = "BepInEx-плагин: DLL будет установлен в BepInEx/plugins выбранной сборки.";
            var title = name;
            var version = "";
            try
            {
                var tempDir = Path.Combine(_paths.CacheDir, "inspect", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                var dllPath = Path.Combine(tempDir, "probe.dll");
                using (var fs = File.OpenRead(archivePath))
                using (var za = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
                {
                    var e = za.Entries.First(x => SafeZip.Normalize(x.FullName) == dlls[0].Name);
                    using var s = e.Open();
                    using var o = File.Create(dllPath);
                    s.CopyTo(o);
                }
                var an = AssemblyName.GetAssemblyName(dllPath);
                title = !string.IsNullOrWhiteSpace(an.Name) ? an.Name! : Path.GetFileNameWithoutExtension(dlls[0].Name);
                if (an.Version != null && an.Version != new Version(0, 0, 0, 0)) version = an.Version.ToString();
                var vi = FileVersionInfo.GetVersionInfo(dllPath);
                if (!string.IsNullOrWhiteSpace(vi.ProductName)) title = vi.ProductName!;
                if (!string.IsNullOrWhiteSpace(vi.FileVersion) && vi.FileVersion != "0.0.0.0")
                    version = vi.FileVersion!;
                Directory.Delete(tempDir, true);
            }
            catch (Exception ex)
            {
                Log.Warn("Не удалось прочитать метаданные DLL: " + ex.Message);
                title = Path.GetFileNameWithoutExtension(dlls[0].Name);
            }
            result.SuggestedTitle = CleanTitle(title);
            result.SuggestedVersion = CleanVersion(version);
            return result;
        }

        // A ZIP with missions exported from the game's editor. Only JSON that really
        // parses as a DummyWar mission is accepted; arbitrary JSON is not a mission.
        var jsonEntries = entries.Where(e => e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).ToList();
        if (jsonEntries.Count > 0)
        {
            var found = new List<MissionInfo>();
            var failures = new List<string>();
            foreach (var je in jsonEntries)
            {
                if (je.Length > MissionFile.MaxBytes) { failures.Add(je.Name + ": слишком большой"); continue; }
                try
                {
                    var bytes = SafeZip.ReadBytes(archivePath, je.Name, MissionFile.MaxBytes);
                    if (MissionFile.TryParse(bytes, Path.GetFileNameWithoutExtension(je.Name), out var mission, out var missionError) && mission != null)
                    {
                        found.Add(new MissionInfo
                        {
                            Title = mission.Title, Map = mission.Map, Briefing = mission.Briefing, Objective = mission.Objective,
                            Weather = mission.Weather, Soldiers = mission.Soldiers, Vehicles = mission.Vehicles, Objects = mission.Objects,
                            SourceEntry = je.Name, SizeBytes = bytes.Length
                        });
                    }
                    else failures.Add(je.Name + ": " + missionError);
                }
                catch (Exception ex) { failures.Add(je.Name + ": " + ex.Message); }
            }
            if (found.Count > 0)
            {
                FillMission(result, found);
                if (failures.Count > 0) result.Reason += " Пропущены не-миссии: " + string.Join("; ", failures.Take(3)) + ".";
                return result;
            }
            result.Kind = ContentKind.Unknown;
            result.Reason = "В архиве есть JSON, но это не миссии DummyWar: " + string.Join("; ", failures.Take(3));
            return result;
        }

        result.Kind = ContentKind.Unknown;
        result.Reason = "В архиве нет .dwm, DLL, файлов игры или миссий.";
        return result;
    }

    private static void FillMission(ArchiveInspection result, List<MissionInfo> missions)
    {
        result.Kind = ContentKind.Mission;
        result.Missions = missions;
        result.ExtractedDwmPath = null;
        var first = missions[0];
        result.SuggestedVersion = "";
        result.PackageId = "";
        result.Author = "";
        result.GameVersion = "0.0.6 / 0.0.5";
        result.Reason = missions.Count == 1
            ? $"{first.Summary}."
            : $"Миссий в архиве: {missions.Count}. " + string.Join(" ", missions.Take(4).Select(m => $"«{m.Title}» — {m.Summary}."));
        var incompatible = missions.Where(m => !MissionMaps.IsModernCompatible(m.Map)).Select(m => m.Map).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (incompatible.Count > 0)
        {
            result.Reason += " В DummyWar 0.0.6 не появится: карта " + string.Join(", ", incompatible) +
                             " отсутствует в 0.0.6 (доступна только SummerSteppe — Fields of Sorrow).";
        }
        result.SuggestedTitle = missions.Count == 1
            ? first.Title
            : $"{first.Title} (+ ещё {missions.Count - 1})";
    }

    private static void FillModern(ArchiveInspection result, DwmValidationResult v, string archive, string? extracted)
    {
        result.Kind = ContentKind.ModernPackage;
        result.Manifest = v.Manifest;
        result.PackageId = v.Manifest?.Id ?? "";
        result.SuggestedTitle = v.Manifest?.Name ?? Path.GetFileNameWithoutExtension(archive);
        result.SuggestedVersion = v.Manifest?.Version ?? "";
        result.Author = v.Manifest?.Author ?? "";
        result.GameVersion = v.Manifest?.GameVersionRange ?? "";
        result.ExtractedDwmPath = extracted;
        result.Reason = v.Ok
            ? "Пакет .dwm проверен: " + (v.Files.Count) + " файл(ов), digest " + v.Digest[..Math.Min(12, v.Digest.Length)] + "…"
            : "Пакет .dwm не прошёл проверку: " + string.Join("; ", v.Errors.Take(4));
        if (v.Ok && v.Warnings.Count > 0)
            result.Reason += " | " + string.Join("; ", v.Warnings.Take(3));
    }

    private static string CleanTitle(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length > 80) s = s[..80];
        return string.IsNullOrWhiteSpace(s) ? "mod" : s;
    }

    private static string CleanVersion(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length > 40) s = s[..40];
        return s;
    }

    public static void Cleanup(ArchiveInspection inspection)
    {
        if (inspection.TempDir == null) return;
        try { Directory.Delete(inspection.TempDir, true); } catch { }
        inspection.TempDir = null;
    }
}
