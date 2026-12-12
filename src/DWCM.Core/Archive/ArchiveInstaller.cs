using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DWCM.Core;

public sealed class ArchiveInstaller
{
    private readonly AppPaths _paths;
    private readonly ModStore _store;

    public ArchiveInstaller(AppPaths paths, ModStore store)
    {
        _paths = paths;
        _store = store;
    }

    public InstalledMod InstallModern(ArchiveInspection inspection, string? gameModsDir, string source = "local")
    {
        if (inspection.Kind != ContentKind.ModernPackage || inspection.Manifest == null)
            throw new InvalidOperationException("Это не пакет .dwm.");
        if (!string.IsNullOrEmpty(inspection.Reason) && inspection.Reason.Contains("не прошёл", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(inspection.Reason);

        var sourceDwm = inspection.ExtractedDwmPath;
        if (string.IsNullOrEmpty(sourceDwm) || !File.Exists(sourceDwm))
        {
            if (string.Equals(Path.GetExtension(inspection.ArchivePath), ".dwm", StringComparison.OrdinalIgnoreCase))
                sourceDwm = inspection.ArchivePath;
            else
                throw new FileNotFoundException("Не найден распакованный .dwm.");
        }

        var validation = DwmPackage.Validate(sourceDwm);
        if (!validation.Ok || validation.Manifest == null)
            throw new InvalidDataException("Пакет .dwm не прошёл проверку: " + string.Join("; ", validation.Errors));

        var m = validation.Manifest;
        var id = ModStore.SafeName(m.Id);
        var dir = Path.Combine(_paths.ModernLibraryDir, id);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var stored = Path.Combine(dir, id + ".dwm");
        File.Copy(sourceDwm, stored, true);

        var mod = new InstalledMod
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
            Version = m.Version ?? "",
            Kind = ContentKind.ModernPackage,
            Author = m.Author ?? "",
            GameVersion = m.GameVersionRange ?? "",
            Source = source,
            SourceArchive = inspection.ArchivePath,
            PackageId = m.Id,
            Digest = validation.Digest,
            StoragePath = dir,
            Files = validation.Files,
            InstalledAt = DateTimeOffset.Now
        };
        _store.Save(mod);

        if (!string.IsNullOrWhiteSpace(gameModsDir))
            CopyModernToGame(mod, gameModsDir);

        Log.Info($"Установлен .dwm: {mod.Title} {mod.Version} ({mod.PackageId})");
        return mod;
    }

    public void CopyModernToGame(InstalledMod mod, string gameModsDir)
    {
        if (!mod.IsModern) throw new InvalidOperationException("Не .dwm мод.");
        Directory.CreateDirectory(gameModsDir);
        var source = Path.Combine(mod.StoragePath, ModStore.SafeName(mod.Id) + ".dwm");
        if (!File.Exists(source))
        {
            var any = Directory.GetFiles(mod.StoragePath, "*.dwm").FirstOrDefault();
            if (any == null) throw new FileNotFoundException("Файл .dwm не найден в библиотеке.");
            source = any;
        }
        var target = Path.Combine(gameModsDir, mod.PackageId + ".dwm");
        if (File.Exists(target))
        {
            var backupDir = Path.Combine(_paths.BackupsDir, "modern", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(backupDir);
            File.Copy(target, Path.Combine(backupDir, Path.GetFileName(target)), true);
        }
        var tmp = target + ".dwcm-part";
        File.Copy(source, tmp, true);
        if (File.Exists(target)) File.Delete(target);
        File.Move(tmp, target);
        Log.Info($"Скопирован в игру: {target}");
    }

    public InstalledMod InstallLegacy(ArchiveInspection inspection, string source = "local")
    {
        if (inspection.Kind != ContentKind.LegacyPlugin && inspection.Kind != ContentKind.Overlay && inspection.Kind != ContentKind.Mission)
            throw new InvalidOperationException("Архив не является модом для 0.0.5.");

        var title = string.IsNullOrWhiteSpace(inspection.SuggestedTitle)
            ? Path.GetFileNameWithoutExtension(inspection.ArchivePath)
            : inspection.SuggestedTitle;
        var id = ModStore.Slug(title);
        var existing = _store.All().FirstOrDefault(m =>
            m.Kind == inspection.Kind && string.Equals(ModStore.Slug(m.Title), id, StringComparison.OrdinalIgnoreCase));
        if (existing != null) id = existing.Id;
        else id = id + "-" + Guid.NewGuid().ToString("N")[..6];

        var dir = Path.Combine(_paths.LegacyLibraryDir, id);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var payload = Path.Combine(dir, "payload");

        string? strip = null;
        if (inspection.Kind is ContentKind.LegacyPlugin or ContentKind.Overlay)
        {
            var names = inspection.Entries.Select(e => e.FullName).ToList();
            strip = SafeZip.CommonRoot(names);
            if (strip != null)
            {
                // Do not strip a meaningful top-level layout (a raw BepInEx tree).
                var lower = strip.ToLowerInvariant();
                if (lower is "bepinex" or "dummywar_data" or "monobleedingedge") strip = null;
            }
        }

        int count;
        try
        {
            count = SafeZip.ExtractToDirectory(inspection.ArchivePath, payload, strip, true, log: Log.Info);
        }
        catch
        {
            try { Directory.Delete(dir, true); } catch { }
            throw;
        }

        var mod = new InstalledMod
        {
            Id = id,
            Title = title,
            Version = inspection.SuggestedVersion,
            Kind = inspection.Kind,
            Author = inspection.Author,
            GameVersion = "0.0.5",
            Source = source,
            SourceArchive = inspection.ArchivePath,
            StoragePath = dir,
            Files = Directory.GetFiles(payload, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(payload, f)).ToList(),
            InstalledAt = DateTimeOffset.Now
        };
        _store.Save(mod);
        Log.Info($"Установлен {inspection.KindText}: {mod.Title} ({count} файлов)");
        return mod;
    }

    public void Remove(InstalledMod mod, string? gameModsDir)
    {
        if (mod.IsModern && !string.IsNullOrWhiteSpace(gameModsDir))
        {
            var target = Path.Combine(gameModsDir, mod.PackageId + ".dwm");
            if (File.Exists(target))
            {
                var backupDir = Path.Combine(_paths.BackupsDir, "modern", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(backupDir);
                try { File.Copy(target, Path.Combine(backupDir, Path.GetFileName(target)), true); } catch { }
                File.Delete(target);
            }
        }
        _store.Delete(mod);
        Log.Info("Удалён мод: " + mod.Title);
    }
}
