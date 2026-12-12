using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DWCM.Core;

/// <summary>
/// 0.0.6 profile store. Profiles live next to the game as
/// &lt;profilesDir&gt;\&lt;slug&gt;.profile.json with the active name in active.txt.
/// Vanilla is virtual and never written; Default is always listed.
/// All operations are serialized by a lock and all writes are atomic.
/// </summary>
public sealed class ModernProfileStore
{
    public const int MaxNameLength = 32;
    public const int MaxEntries = 4096;
    public const string VanillaName = "Vanilla";
    public const string DefaultName = "Default";

    private const string ProfileExtension = ".profile.json";
    private const string ActiveFileName = "active.txt";
    private const int MaxSlugLength = 40;

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly string _dir;
    private readonly object _gate = new();

    public ModernProfileStore(string profilesDir)
    {
        if (string.IsNullOrWhiteSpace(profilesDir))
            throw new ArgumentException("Profiles directory is empty.", nameof(profilesDir));
        _dir = profilesDir;
    }

    public string Folder => _dir;

    /// <summary>Active profile name plus the selectable list (Vanilla first, Default second).</summary>
    public ModernProfileState State()
    {
        lock (_gate)
        {
            var slots = LoadAllLocked();
            var state = new ModernProfileState
            {
                Active = ReadActiveNameLocked(slots)
            };
            foreach (var slot in slots)
                state.List.Add(Summarize(slot.Profile));
            return state;
        }
    }

    /// <summary>All selectable profiles, including the virtual Vanilla entry.</summary>
    public List<ModernProfileSummary> All()
    {
        lock (_gate)
            return LoadAllLocked().Select(slot => Summarize(slot.Profile)).ToList();
    }

    /// <summary>
    /// Returns a copy of the profile. Unknown names yield a blank, non-persisted
    /// profile with that name (the API is intentionally total, like Vanilla).
    /// </summary>
    public ModernProfile Read(string name)
    {
        var requested = SanitizeName(name, DefaultName);
        lock (_gate)
        {
            var slot = LoadAllLocked().FirstOrDefault(s =>
                s.Profile.Name.Equals(requested, StringComparison.OrdinalIgnoreCase));
            return slot == null ? NewBlank(requested) : Clone(slot.Profile);
        }
    }

    /// <summary>Active profile name. Falls back to Default for a missing/corrupt active.txt.</summary>
    public string ActiveName()
    {
        lock (_gate)
            return ReadActiveNameLocked(LoadAllLocked());
    }

    public bool SetActive(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var wanted = name.Trim();
        lock (_gate)
        {
            var slot = LoadAllLocked().FirstOrDefault(s =>
                s.Profile.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (slot == null) return false;
            return WriteActiveLocked(slot.Profile.Name);
        }
    }

    /// <summary>
    /// Creates a profile, optionally cloning an existing one (including the virtual
    /// Default/Vanilla entries). Returns null for an invalid/duplicate name.
    /// </summary>
    public ModernProfile? Create(string name, string from)
    {
        var clean = CleanName(name);
        if (clean == null || IsVanilla(clean) || IsDefault(clean)) return null;

        lock (_gate)
        {
            var slots = LoadAllLocked();
            var existing = slots.FirstOrDefault(s =>
                s.Profile.Name.Equals(clean, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return null;

            ModernProfile profile;
            if (string.IsNullOrWhiteSpace(from))
            {
                profile = NewBlank(clean);
            }
            else
            {
                var source = slots.FirstOrDefault(s =>
                    s.Profile.Name.Equals(from.Trim(), StringComparison.OrdinalIgnoreCase));
                if (source == null) return null;
                if (IsVanilla(source.Profile.Name))
                {
                    profile = NewBlank(clean);
                }
                else
                {
                    profile = Clone(source.Profile);
                    profile.Name = clean;
                }
            }

            profile.SchemaVersion = 1;
            var path = NewUniquePathLocked(clean, null);
            if (!WriteProfileLocked(profile, path)) return null;
            return Clone(profile);
        }
    }

    public bool Rename(string oldName, string newName)
    {
        var oldClean = CleanName(oldName);
        var newClean = CleanName(newName);
        if (oldClean == null || newClean == null) return false;
        if (IsVanilla(oldClean) || IsVanilla(newClean)) return false;
        if (IsDefault(oldClean) || IsDefault(newClean)) return false;

        lock (_gate)
        {
            var slots = LoadAllLocked();
            var source = slots.FirstOrDefault(s =>
                s.Profile.Name.Equals(oldClean, StringComparison.OrdinalIgnoreCase));
            if (source == null) return false;
            if (string.Equals(source.Profile.Name, newClean, StringComparison.Ordinal))
                return true;

            var target = slots.FirstOrDefault(s =>
                s.Profile.Name.Equals(newClean, StringComparison.OrdinalIgnoreCase));
            if (target != null && !ReferenceEquals(target, source)) return false;

            var profile = Clone(source.Profile);
            profile.Name = newClean;
            profile.SchemaVersion = 1;

            string path;
            var desired = Path.Combine(_dir, Slug(newClean) + ProfileExtension);
            if (source.FilePath != null &&
                desired.Equals(source.FilePath, StringComparison.OrdinalIgnoreCase))
                path = source.FilePath;
            else
                path = NewUniquePathLocked(newClean, source.FilePath);

            if (!WriteProfileLocked(profile, path)) return false;

            if (source.FilePath != null &&
                !path.Equals(source.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(source.FilePath); }
                catch (Exception ex) { Log.Warn("profile rename delete: " + ex.Message); }
            }

            var active = ReadActiveNameLocked(slots);
            if (active.Equals(source.Profile.Name, StringComparison.OrdinalIgnoreCase))
                WriteActiveLocked(newClean);
            return true;
        }
    }

    /// <summary>Removes a file-backed profile. Default and Vanilla are protected.</summary>
    public bool Remove(string name)
    {
        var clean = CleanName(name);
        if (clean == null || IsVanilla(clean) || IsDefault(clean)) return false;

        lock (_gate)
        {
            var slots = LoadAllLocked();
            var slot = slots.FirstOrDefault(s =>
                s.Profile.Name.Equals(clean, StringComparison.OrdinalIgnoreCase));
            if (slot == null || slot.FilePath == null) return false;

            try { File.Delete(slot.FilePath); }
            catch (Exception ex)
            {
                Log.Warn("profile remove: " + ex.Message);
                return false;
            }

            var active = ReadActiveNameLocked(slots);
            if (active.Equals(slot.Profile.Name, StringComparison.OrdinalIgnoreCase))
                WriteActiveLocked(DefaultName);
            return true;
        }
    }

    /// <summary>
    /// Adds a mod to a profile or changes its enabled state. When the entry already
    /// exists and a different version is supplied, the old digest is cleared.
    /// </summary>
    public bool SetMod(string profileName, string modId, bool on, string version = "")
    {
        var clean = CleanName(profileName);
        var id = (modId ?? "").Trim();
        if (clean == null || id.Length == 0 || IsVanilla(clean)) return false;
        version = (version ?? "").Trim();

        lock (_gate)
        {
            var slots = LoadAllLocked();
            var slot = slots.FirstOrDefault(s =>
                s.Profile.Name.Equals(clean, StringComparison.OrdinalIgnoreCase));
            if (slot == null) return false;

            var profile = Clone(slot.Profile);
            var entry = profile.Mods.FirstOrDefault(m =>
                m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                if (profile.Mods.Count >= MaxEntries) return false;
                entry = new ModernModEntry
                {
                    Id = id,
                    Version = version,
                    Digest = "",
                    Enabled = on
                };
                profile.Mods.Add(entry);
                if (!profile.Order.Any(x => x.Equals(id, StringComparison.OrdinalIgnoreCase)))
                {
                    if (profile.Order.Count >= MaxEntries) return false;
                    profile.Order.Add(id);
                }
            }
            else
            {
                entry.Enabled = on;
                if (version.Length > 0 &&
                    !string.Equals(entry.Version, version, StringComparison.Ordinal))
                {
                    entry.Version = version;
                    entry.Digest = "";
                }
            }

            var path = slot.FilePath ?? NewUniquePathLocked(profile.Name, null);
            return WriteProfileLocked(profile, path);
        }
    }

    /// <summary>
    /// Removes a mod version from every profile (all versions when version is empty).
    /// The order entry is removed once no version of the mod remains.
    /// </summary>
    public void Unpin(string modId, string version = "")
    {
        var id = (modId ?? "").Trim();
        if (id.Length == 0) return;
        var wantedVersion = (version ?? "").Trim();

        lock (_gate)
        {
            foreach (var slot in LoadAllLocked())
            {
                if (slot.FilePath == null) continue;
                var profile = Clone(slot.Profile);
                var removed = profile.Mods.RemoveAll(m =>
                    m.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                    (wantedVersion.Length == 0 ||
                     m.Version.Equals(wantedVersion, StringComparison.OrdinalIgnoreCase)));
                if (removed == 0) continue;

                if (!profile.Mods.Any(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                    profile.Order.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));

                WriteProfileLocked(profile, slot.FilePath);
            }
        }
    }

    /// <summary>Removes every trace of a mod id from every profile.</summary>
    public void Forget(string modId)
    {
        var id = (modId ?? "").Trim();
        if (id.Length == 0) return;

        lock (_gate)
        {
            foreach (var slot in LoadAllLocked())
            {
                if (slot.FilePath == null) continue;
                var profile = Clone(slot.Profile);
                var modsRemoved = profile.Mods.RemoveAll(m =>
                    m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                var orderRemoved = profile.Order.RemoveAll(x =>
                    x.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (modsRemoved + orderRemoved > 0)
                    WriteProfileLocked(profile, slot.FilePath);
            }
        }
    }

    /// <summary>
    /// Creates a blank Default profile when it does not exist yet and makes sure
    /// active.txt contains an existing profile name (Default when in doubt).
    /// </summary>
    public void EnsureDefaultAndActive()
    {
        lock (_gate)
        {
            try { Directory.CreateDirectory(_dir); }
            catch (Exception ex)
            {
                Log.Warn("profiles dir: " + ex.Message);
                return;
            }

            var slots = LoadAllLocked();
            var def = slots.FirstOrDefault(s => IsDefault(s.Profile.Name));
            if (def != null && def.FilePath == null)
            {
                var path = NewUniquePathLocked(DefaultName, null);
                if (WriteProfileLocked(NewBlank(DefaultName), path))
                    slots = LoadAllLocked();
            }

            WriteActiveLocked(ReadActiveNameLocked(slots));
        }
    }

    /// <summary>Slug used for profile file names.</summary>
    public static string Slug(string name)
    {
        var builder = new StringBuilder((name ?? "").Length);
        foreach (var ch in (name ?? "").ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                builder.Append(ch);
            else
                builder.Append('-');
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > MaxSlugLength)
            slug = slug[..MaxSlugLength].Trim('-');
        return slug.Length == 0 ? "profile" : slug;
    }

    private List<ProfileSlot> LoadAllLocked()
    {
        var map = ScanLocked();
        var result = new List<ProfileSlot>(map.Count + 2)
        {
            new(NewBlank(VanillaName), null)
        };

        if (map.TryGetValue(DefaultName, out var def))
            result.Add(def);
        else
            result.Add(new ProfileSlot(NewBlank(DefaultName), null));

        var rest = map.Values
            .Where(slot => !IsDefault(slot.Profile.Name))
            .OrderBy(slot => slot.Profile.Name, StringComparer.CurrentCultureIgnoreCase);

        foreach (var slot in rest)
        {
            if (result.Count >= MaxEntries) break;
            result.Add(slot);
        }
        return result;
    }

    private Dictionary<string, ProfileSlot> ScanLocked()
    {
        var map = new Dictionary<string, ProfileSlot>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_dir)) return map;

        string[] files;
        try
        {
            files = Directory.GetFiles(_dir, "*" + ProfileExtension, SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warn("profiles scan: " + ex.Message);
            return map;
        }

        foreach (var file in files)
        {
            if (map.Count >= MaxEntries) break;
            if (!Path.GetFileName(file).EndsWith(ProfileExtension, StringComparison.OrdinalIgnoreCase))
                continue;

            var profile = Json.Read<ModernProfile>(file);
            if (profile == null) continue; // corrupt file: ignored, never fatal

            SanitizeProfile(profile, NameFromFile(file));
            if (IsVanilla(profile.Name)) continue;
            if (IsDefault(profile.Name)) profile.Name = DefaultName;
            if (map.ContainsKey(profile.Name)) continue; // duplicate content name

            map[profile.Name] = new ProfileSlot(profile, file);
        }
        return map;
    }

    private static void SanitizeProfile(ModernProfile profile, string fallbackName)
    {
        profile.SchemaVersion = 1;
        profile.Name = SanitizeName(profile.Name, fallbackName);
        profile.Platform ??= "";
        profile.GameVersion ??= "";
        profile.Mods ??= new List<ModernModEntry>();
        profile.Order ??= new List<string>();

        var mods = new List<ModernModEntry>();
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in profile.Mods)
        {
            if (mod == null) continue;
            var id = (mod.Id ?? "").Trim();
            if (id.Length == 0 || ids.ContainsKey(id)) continue;
            if (mods.Count >= MaxEntries) break;

            mod.Id = id;
            mod.Version ??= "";
            mod.Digest ??= "";
            ids[id] = mods.Count;
            mods.Add(mod);
        }
        profile.Mods = mods;

        var order = new List<string>(mods.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in profile.Order)
        {
            var id = (raw ?? "").Trim();
            if (id.Length == 0) continue;
            if (!ids.TryGetValue(id, out var index)) continue;
            if (order.Count >= MaxEntries) break;

            var canonical = mods[index].Id;
            if (seen.Add(canonical)) order.Add(canonical);
        }
        foreach (var mod in mods)
        {
            if (order.Count >= MaxEntries) break;
            if (seen.Add(mod.Id)) order.Add(mod.Id);
        }
        profile.Order = order;
    }

    private static string SanitizeName(string? name, string fallback)
    {
        var value = (name ?? "").Trim();
        if (value.Length == 0) value = (fallback ?? "").Trim();
        if (value.Length > MaxNameLength) value = value[..MaxNameLength].Trim();
        return value.Length == 0 ? "profile" : value;
    }

    private static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var value = name.Trim();
        return value.Length is > 0 and <= MaxNameLength ? value : null;
    }

    private static string NameFromFile(string file)
    {
        var name = Path.GetFileName(file);
        if (name.EndsWith(ProfileExtension, StringComparison.OrdinalIgnoreCase))
            name = name[..^ProfileExtension.Length];
        return name;
    }

    private string NewUniquePathLocked(string name, string? ignorePath)
    {
        var slug = Slug(name);
        var path = Path.Combine(_dir, slug + ProfileExtension);
        if (CanUse(path, ignorePath)) return path;

        for (var i = 2; i < 10000; i++)
        {
            var candidate = Path.Combine(_dir,
                slug + "-" + i.ToString(CultureInfo.InvariantCulture) + ProfileExtension);
            if (CanUse(candidate, ignorePath)) return candidate;
        }

        return Path.Combine(_dir,
            slug + "-" + Guid.NewGuid().ToString("N")[..8] + ProfileExtension);
    }

    private static bool CanUse(string path, string? ignorePath)
    {
        if (!File.Exists(path)) return true;
        return ignorePath != null &&
               path.Equals(ignorePath, StringComparison.OrdinalIgnoreCase);
    }

    private bool WriteProfileLocked(ModernProfile profile, string path)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            SanitizeProfile(profile, profile.Name);
            profile.SchemaVersion = 1;
            Json.Write(path, profile); // writes .tmp then File.Replace/Move (UTF-8, no BOM)
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("profile write: " + ex.Message);
            return false;
        }
    }

    private string ReadActiveNameLocked(List<ProfileSlot> slots)
    {
        var raw = ReadActiveTextLocked();
        if (raw.Length > 0)
        {
            var match = slots.FirstOrDefault(s =>
                s.Profile.Name.Equals(raw, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.Profile.Name;
        }
        return DefaultName;
    }

    private string ReadActiveTextLocked()
    {
        try
        {
            var path = Path.Combine(_dir, ActiveFileName);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 4096) return "";
            return File.ReadAllText(path).Trim();
        }
        catch
        {
            return "";
        }
    }

    private bool WriteActiveLocked(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            Directory.CreateDirectory(_dir);
            WriteAtomicText(Path.Combine(_dir, ActiveFileName), name.Trim());
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("active.txt write: " + ex.Message);
            return false;
        }
    }

    private static void WriteAtomicText(string path, string text)
    {
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, text, Utf8NoBom);
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); return; } catch { }
            }
            File.Move(tmp, path, true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static ModernProfile NewBlank(string name) => new()
    {
        SchemaVersion = 1,
        Name = name,
        Platform = "",
        GameVersion = "",
        Mods = new List<ModernModEntry>(),
        Order = new List<string>()
    };

    private static ModernProfile Clone(ModernProfile source) => new()
    {
        SchemaVersion = 1,
        Name = source.Name,
        Platform = source.Platform ?? "",
        GameVersion = source.GameVersion ?? "",
        Mods = (source.Mods ?? new List<ModernModEntry>())
            .Where(m => m != null)
            .Select(m => new ModernModEntry
            {
                Id = m.Id ?? "",
                Version = m.Version ?? "",
                Digest = m.Digest ?? "",
                Enabled = m.Enabled
            })
            .ToList(),
        Order = (source.Order ?? new List<string>()).ToList()
    };

    private static ModernProfileSummary Summarize(ModernProfile profile)
    {
        var enabled = new HashSet<string>(
            profile.Mods.Where(m => m.Enabled).Select(m => m.Id),
            StringComparer.OrdinalIgnoreCase);
        var on = new List<string>(enabled.Count);
        foreach (var id in profile.Order)
        {
            if (enabled.Remove(id)) on.Add(id);
        }
        foreach (var mod in profile.Mods)
        {
            if (enabled.Remove(mod.Id)) on.Add(mod.Id);
        }

        return new ModernProfileSummary { Name = profile.Name, On = on };
    }

    private static bool IsVanilla(string name) =>
        name.Equals(VanillaName, StringComparison.OrdinalIgnoreCase);

    private static bool IsDefault(string name) =>
        name.Equals(DefaultName, StringComparison.OrdinalIgnoreCase);

    private sealed class ProfileSlot
    {
        public ProfileSlot(ModernProfile profile, string? filePath)
        {
            Profile = profile;
            FilePath = filePath;
        }

        public ModernProfile Profile { get; }
        public string? FilePath { get; }
    }
}
