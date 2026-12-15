using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DWCM.Core;

/// <summary>
/// Missions live in the game's own folder: Documents\DummyWar\Missions (*.json).
/// The game scans it recursively, so files placed here show up in its mission list.
/// </summary>
public sealed class MissionStore
{
    private readonly AppPaths _paths;
    public MissionStore(AppPaths paths) { _paths = paths; }

    public string Directory => _paths.MissionsDir;

    public List<MissionInfo> All()
    {
        var result = new List<MissionInfo>();
        var dir = _paths.MissionsDir;
        try
        {
            if (!System.IO.Directory.Exists(dir)) return result;
            foreach (var file in System.IO.Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
            {
                var mission = MissionFile.FromDisk(file, out var error);
                if (mission != null) result.Add(mission);
                else Log.Warn("missions: пропущен " + file + ": " + error);
            }
        }
        catch (Exception ex) { Log.Warn("missions: " + ex.Message); }
        return result
            .OrderByDescending(m => m.ModifiedAt)
            .ThenBy(m => m.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public bool TryReadSource(string sourceArchive, MissionInfo mission, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        error = "";
        try
        {
            if (!string.IsNullOrEmpty(mission.SourceEntry))
            {
                bytes = SafeZip.ReadBytes(sourceArchive, mission.SourceEntry, MissionFile.MaxBytes);
            }
            else
            {
                var info = new FileInfo(sourceArchive);
                if (!info.Exists) { error = "файл не найден"; return false; }
                if (info.Length > MissionFile.MaxBytes) { error = "файл слишком большой для миссии"; return false; }
                bytes = File.ReadAllBytes(sourceArchive);
            }
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    /// <summary>
    /// Installs every mission from the inspected source (a loose .json or entries of a ZIP).
    /// A mission with the same title is replaced in place (with a backup); the game never sees duplicates.
    /// </summary>
    public List<MissionInfo> Install(string sourceArchive, IReadOnlyList<MissionInfo> missions, Action<string>? log = null, string? remapMap = null)
    {
        if (missions == null || missions.Count == 0) throw new InvalidDataException("В источнике нет миссий DummyWar.");
        System.IO.Directory.CreateDirectory(_paths.MissionsDir);
        var existing = All();
        var installed = new List<MissionInfo>();
        var canonicalTarget = string.IsNullOrWhiteSpace(remapMap) ? null : MissionMaps.Canonical(remapMap);
        foreach (var source in missions)
        {
            if (!TryReadSource(sourceArchive, source, out var bytes, out var readError))
                throw new InvalidDataException($"Миссия «{source.Title}»: {readError}");
            if (!MissionFile.TryParse(bytes, source.Title, out var parsed, out var parseError) || parsed == null)
                throw new InvalidDataException($"Миссия «{source.Title}»: {parseError}");

            if (canonicalTarget != null && !string.Equals(parsed.Map, canonicalTarget, StringComparison.Ordinal))
            {
                if (!MissionFile.RemapMap(bytes, canonicalTarget, out var remapped, out var remapError))
                    throw new InvalidDataException($"Миссия «{source.Title}»: {remapError}");
                bytes = remapped;
                if (!MissionFile.TryParse(bytes, source.Title, out parsed, out parseError) || parsed == null)
                    throw new InvalidDataException($"Миссия «{source.Title}»: {parseError}");
                log?.Invoke("Миссия «" + parsed.Title + "» адаптирована для карты " + MissionMaps.Describe(parsed.Map) + "…");
            }

            var same = existing.FirstOrDefault(m => string.Equals(m.Title, parsed.Title, StringComparison.OrdinalIgnoreCase));
            var target = same?.FilePath ?? Path.Combine(_paths.MissionsDir, MissionFile.SafeFileName(parsed.Title) + ".json");
            var targetFull = Path.GetFullPath(target);
            var dirFull = Path.GetFullPath(_paths.MissionsDir);
            if (!IsInside(dirFull, targetFull)) throw new InvalidDataException("Путь миссии вне папки миссий.");

            var alreadyHere = !string.IsNullOrEmpty(source.FilePath) &&
                              string.Equals(Path.GetFullPath(source.FilePath), targetFull, StringComparison.OrdinalIgnoreCase);
            if (!alreadyHere)
            {
                log?.Invoke("Установка миссии «" + parsed.Title + "»…");
                if (File.Exists(targetFull))
                {
                    try
                    {
                        var backupDir = Path.Combine(_paths.BackupsDir, "missions", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                        System.IO.Directory.CreateDirectory(backupDir);
                        File.Copy(targetFull, Path.Combine(backupDir, Path.GetFileName(targetFull)), true);
                    }
                    catch (Exception ex) { Log.Warn("missions backup: " + ex.Message); }
                }
                var tmp = targetFull + ".dwcm-part";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(targetFull)) File.Delete(targetFull);
                File.Move(tmp, targetFull);
                Log.Info($"Установлена миссия «{parsed.Title}» → {targetFull}");
            }

            var fileInfo = new FileInfo(targetFull);
            var final = new MissionInfo
            {
                Title = parsed.Title, Map = parsed.Map, Briefing = parsed.Briefing, Objective = parsed.Objective,
                Weather = parsed.Weather, Soldiers = parsed.Soldiers, Vehicles = parsed.Vehicles, Objects = parsed.Objects,
                FilePath = targetFull, ModifiedAt = fileInfo.Exists ? fileInfo.LastWriteTime : DateTime.Now,
                SizeBytes = bytes.Length
            };
            installed.Add(final);
            var idx = existing.FindIndex(m => string.Equals(m.FilePath, targetFull, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) existing[idx] = final; else existing.Add(final);
        }
        return installed;
    }

    /// <summary>
    /// Adapts an already installed mission to another map (SummerSteppe for DummyWar 0.0.6):
    /// only the top-level "Map" field changes, the old file is backed up first.
    /// </summary>
    public MissionInfo AdaptMap(MissionInfo mission, string mapKey = MissionMaps.ModernMap)
    {
        if (mission == null || string.IsNullOrWhiteSpace(mission.FilePath)) throw new InvalidOperationException("Не указан файл миссии.");
        var dirFull = Path.GetFullPath(_paths.MissionsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fileFull = Path.GetFullPath(mission.FilePath);
        if (!IsInside(dirFull, fileFull)) throw new InvalidOperationException("Файл находится вне папки миссий игры — изменение отменено.");
        if (!File.Exists(fileFull)) throw new FileNotFoundException("Файл миссии не найден.", fileFull);
        var info = new FileInfo(fileFull);
        if (info.Length > MissionFile.MaxBytes) throw new InvalidDataException("Файл слишком большой для миссии.");
        var bytes = File.ReadAllBytes(fileFull);
        if (!MissionFile.TryParse(bytes, mission.Title, out var parsed, out var parseError) || parsed == null)
            throw new InvalidDataException("Не удалось прочитать миссию: " + parseError);

        var target = MissionMaps.Canonical(mapKey);
        if (target.Length == 0) throw new InvalidOperationException("Не указана карта для адаптации.");
        if (string.Equals(parsed.Map, target, StringComparison.Ordinal))
            return new MissionInfo
            {
                Title = parsed.Title, Map = parsed.Map, Briefing = parsed.Briefing, Objective = parsed.Objective, Weather = parsed.Weather,
                Soldiers = parsed.Soldiers, Vehicles = parsed.Vehicles, Objects = parsed.Objects,
                FilePath = fileFull, ModifiedAt = info.LastWriteTime, SizeBytes = bytes.Length
            };

        if (!MissionFile.RemapMap(bytes, target, out var remapped, out var remapError))
            throw new InvalidDataException(remapError);
        if (!MissionFile.TryParse(remapped, mission.Title, out var adapted, out var adaptedError) || adapted == null)
            throw new InvalidDataException("После адаптации миссия не читается: " + adaptedError);

        try
        {
            var backupDir = Path.Combine(_paths.BackupsDir, "missions", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            System.IO.Directory.CreateDirectory(backupDir);
            File.Copy(fileFull, Path.Combine(backupDir, Path.GetFileName(fileFull)), true);
        }
        catch (Exception ex) { Log.Warn("missions backup: " + ex.Message); }

        var tmp = fileFull + ".dwcm-part";
        File.WriteAllBytes(tmp, remapped);
        if (File.Exists(fileFull)) File.Delete(fileFull);
        File.Move(tmp, fileFull);
        Log.Info($"Миссия «{adapted.Title}» адаптирована: {parsed.Map} → {adapted.Map} ({fileFull})");
        var fileInfo = new FileInfo(fileFull);
        return new MissionInfo
        {
            Title = adapted.Title, Map = adapted.Map, Briefing = adapted.Briefing, Objective = adapted.Objective, Weather = adapted.Weather,
            Soldiers = adapted.Soldiers, Vehicles = adapted.Vehicles, Objects = adapted.Objects,
            FilePath = fileFull, ModifiedAt = fileInfo.LastWriteTime, SizeBytes = remapped.Length
        };
    }

    public void Remove(MissionInfo mission)
    {
        if (mission == null || string.IsNullOrWhiteSpace(mission.FilePath)) throw new InvalidOperationException("Не указан файл миссии.");
        var dirFull = Path.GetFullPath(_paths.MissionsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fileFull = Path.GetFullPath(mission.FilePath);
        if (!IsInside(dirFull, fileFull))
            throw new InvalidOperationException("Файл находится вне папки миссий игры — удаление отменено.");
        if (File.Exists(fileFull))
        {
            File.Delete(fileFull);
            Log.Info("Удалена миссия «" + mission.Title + "»: " + fileFull);
        }
    }

    private static bool IsInside(string dirFull, string fileFull)
    {
        var root = dirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fileFull.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}
