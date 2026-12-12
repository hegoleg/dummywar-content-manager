using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DWCM.Core;

/// <summary>
/// Subset of manifest.json from a DummyWar 0.0.6 .dwm package.
/// Unknown or oddly shaped fields are kept as raw JSON text where a simple
/// string/list/dictionary type cannot represent them, so validation stays tolerant.
/// </summary>
public sealed class DwmManifest
{
    public string Format { get; set; } = "";
    public int FormatVersion { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Version { get; set; } = "";
    public string SdkVersion { get; set; } = "";
    public int ApiVersion { get; set; }
    public string GameVersionRange { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> ContentTypes { get; set; } = new();
    public string ContentIndex { get; set; } = "";
    public Dictionary<string, string> Entrypoints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Dependencies { get; set; } = new();
    public List<string> OptionalDependencies { get; set; } = new();
    public List<string> Conflicts { get; set; } = new();
    public List<string> RequestedCapabilities { get; set; } = new();
    public string NetworkPolicy { get; set; } = "";
    public List<string> Bundles { get; set; } = new();
    public string License { get; set; } = "";
}

public sealed class DwmValidationResult
{
    public bool Ok { get; set; }
    public DwmManifest? Manifest { get; set; }
    public string Digest { get; set; } = "";
    public List<string> Files { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public long Size { get; set; }
}

/// <summary>
/// Validates and extracts .dwm packages (ZIP + root manifest.json/checksums.json).
/// Validation never throws: argument errors are the only exceptions.
/// </summary>
public static class DwmPackage
{
    private const long MaxPackageBytes = 1L << 30;       // 1 GiB
    private const long MaxUncompressedBytes = 2L << 30;  // 2 GiB
    private const long MaxMetadataBytes = 16L << 20;     // manifest/checksums sanity cap
    private const int MaxFiles = 4096;

    private static readonly Regex IdPattern = new(
        @"^[a-z0-9][a-z0-9_.-]{1,62}[a-z0-9]$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex HashPattern = new(
        @"^[0-9a-fA-F]{64}$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public static DwmValidationResult Validate(string dwmPath)
    {
        if (string.IsNullOrWhiteSpace(dwmPath))
            throw new ArgumentException("Path to the .dwm package is empty.", nameof(dwmPath));

        var result = new DwmValidationResult();
        try
        {
            var info = new FileInfo(dwmPath);
            if (!info.Exists)
            {
                result.Errors.Add("Package not found: " + dwmPath);
                return result;
            }

            result.Size = info.Length;
            if (info.Length == 0)
            {
                result.Errors.Add("Package is empty.");
                return result;
            }
            if (info.Length >= MaxPackageBytes)
            {
                result.Errors.Add("Package is 1 GiB or larger; the .dwm limit is 1 GiB.");
                return result;
            }

            using var stream = new FileStream(dwmPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.SequentialScan);
            ValidateArchive(stream, result);
            result.Ok = result.Errors.Count == 0;
        }
        catch (Exception ex)
        {
            result.Errors.Add("Cannot read package: " + ex.Message);
            result.Ok = false;
        }
        return result;
    }

    /// <summary>
    /// Validates a .dwm that is stored as an entry inside another ZIP (for example a
    /// downloaded mod archive). The entry is streamed to a temporary file first.
    /// </summary>
    public static DwmValidationResult ValidateZipEntry(string zipPath, string entryName)
    {
        if (string.IsNullOrWhiteSpace(zipPath))
            throw new ArgumentException("Path to the ZIP archive is empty.", nameof(zipPath));
        if (string.IsNullOrWhiteSpace(entryName))
            throw new ArgumentException("Entry name is empty.", nameof(entryName));

        var result = new DwmValidationResult();
        string? tempFile = null;
        try
        {
            if (!File.Exists(zipPath))
            {
                result.Errors.Add("ZIP archive not found: " + zipPath);
                return result;
            }

            using var outer = ZipFile.OpenRead(zipPath);
            var entry = FindEntry(outer, entryName);
            if (entry == null)
            {
                result.Errors.Add($"Entry '{entryName}' was not found in the ZIP archive.");
                return result;
            }

            result.Size = entry.Length;
            if (entry.Length >= MaxPackageBytes)
            {
                result.Errors.Add("The .dwm entry is 1 GiB or larger; the .dwm limit is 1 GiB.");
                return result;
            }

            tempFile = Path.Combine(Path.GetTempPath(), "dwcm-" + Guid.NewGuid().ToString("N") + ".dwm");
            if (!CopyEntryToFile(entry, tempFile, MaxPackageBytes, result))
                return result;

            var inner = Validate(tempFile);
            return inner;
        }
        catch (Exception ex)
        {
            result.Errors.Add("Cannot read package entry: " + ex.Message);
            return result;
        }
        finally
        {
            if (tempFile != null)
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
        }
    }

    /// <summary>
    /// Extracts one entry from a ZIP archive to destFile using a temporary file and
    /// an atomic replace. Throws on missing/invalid input.
    /// </summary>
    public static void ExtractZipEntry(string zipPath, string entryName, string destFile)
    {
        if (string.IsNullOrWhiteSpace(zipPath))
            throw new ArgumentException("Path to the ZIP archive is empty.", nameof(zipPath));
        if (string.IsNullOrWhiteSpace(entryName))
            throw new ArgumentException("Entry name is empty.", nameof(entryName));
        if (string.IsNullOrWhiteSpace(destFile))
            throw new ArgumentException("Destination path is empty.", nameof(destFile));

        using var zip = ZipFile.OpenRead(zipPath);
        var entry = FindEntry(zip, entryName)
            ?? throw new FileNotFoundException($"Entry '{entryName}' was not found in '{zipPath}'.", entryName);

        var fullDest = Path.GetFullPath(destFile);
        var dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = fullDest + ".tmp";
        try
        {
            using (var source = entry.Open())
            using (var target = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                       81920, FileOptions.SequentialScan))
            {
                source.CopyTo(target);
            }

            if (File.Exists(fullDest))
            {
                try { File.Replace(tmp, fullDest, null); return; } catch { }
            }
            File.Move(tmp, fullDest, true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static void ValidateArchive(Stream stream, DwmValidationResult result)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
        }
        catch (Exception ex)
        {
            result.Errors.Add("Not a valid ZIP/.dwm package: " + ex.Message);
            return;
        }

        using (zip)
        {
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<KeyValuePair<string, ZipArchiveEntry>>();
            var fileCount = 0;
            long declaredTotal = 0;
            var declaredLimitReported = false;

            foreach (var entry in zip.Entries)
            {
                var rawName = entry.FullName;
                var isDirectory = IsDirectoryEntry(entry);
                if (!isDirectory) fileCount++;

                var problem = CheckEntryPath(rawName);
                if (problem != null)
                {
                    result.Errors.Add($"Unsafe entry '{rawName}': {problem}.");
                    continue;
                }

                if (isDirectory) continue;

                var name = NormalizeEntryName(rawName);
                if (name.Length == 0)
                {
                    result.Errors.Add($"Unsafe entry '{rawName}': empty path after normalization.");
                    continue;
                }
                if (entries.ContainsKey(name))
                {
                    result.Errors.Add($"Duplicate entry '{name}'.");
                    continue;
                }

                entries[name] = entry;
                ordered.Add(new KeyValuePair<string, ZipArchiveEntry>(name, entry));

                declaredTotal += entry.Length;
                if (declaredTotal >= MaxUncompressedBytes && !declaredLimitReported)
                {
                    result.Errors.Add("Package declares 2 GiB or more of uncompressed data.");
                    declaredLimitReported = true;
                }
            }

            if (fileCount >= MaxFiles)
                result.Errors.Add($"Package contains {fileCount} files; the limit is {MaxFiles - 1}.");

            if (entries.ContainsKey("signature.json"))
                result.Warnings.Add("signature.json is present but digital signatures cannot be verified; treating the package as unsigned.");

            if (!entries.TryGetValue("manifest.json", out var manifestEntry))
            {
                result.Errors.Add("manifest.json is missing from the package root.");
            }
            else
            {
                var manifestBytes = ReadEntryBytes(manifestEntry, MaxMetadataBytes, "manifest.json", result);
                if (manifestBytes != null) result.Manifest = ParseManifest(manifestBytes, result);
            }

            var checksums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!entries.TryGetValue("checksums.json", out var checksumEntry))
            {
                result.Errors.Add("checksums.json is missing from the package root.");
            }
            else
            {
                var checksumBytes = ReadEntryBytes(checksumEntry, MaxMetadataBytes, "checksums.json", result);
                if (checksumBytes != null)
                {
                    result.Digest = ToHex(SHA256.HashData(checksumBytes));
                    checksums = ParseChecksums(checksumBytes, result);
                }
            }

            result.Files.AddRange(ordered
                .Select(kv => kv.Key)
                .Where(n => !IsChecksums(n) && !IsSignature(n))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

            long actualTotal = 0;
            foreach (var item in ordered)
            {
                var name = item.Key;
                if (IsChecksums(name) || IsSignature(name)) continue;

                if (!checksums.TryGetValue(name, out var expected))
                {
                    result.Errors.Add($"File '{name}' is not listed in checksums.json.");
                    continue;
                }

                if (actualTotal >= MaxUncompressedBytes) break;

                var actual = HashEntry(item.Value, ref actualTotal, name, result);
                if (actual == null) continue;
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                    result.Errors.Add($"Checksum mismatch for '{name}'.");
            }

            foreach (var listed in checksums.Keys)
            {
                if (IsChecksums(listed) || IsSignature(listed)) continue;
                if (!entries.ContainsKey(listed))
                    result.Errors.Add($"checksums.json lists '{listed}' but the package has no such file.");
            }
        }
    }

    private static DwmManifest? ParseManifest(byte[] bytes, DwmValidationResult result)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            result.Errors.Add("manifest.json is not valid JSON: " + ex.Message);
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                result.Errors.Add("manifest.json root must be a JSON object.");
                return null;
            }

            var manifest = new DwmManifest
            {
                Format = ReadString(root, "format"),
                FormatVersion = ReadInt(root, "formatVersion"),
                Id = ReadString(root, "id"),
                Name = ReadString(root, "name"),
                Author = ReadString(root, "author"),
                Version = ReadString(root, "version"),
                SdkVersion = ReadString(root, "sdkVersion"),
                ApiVersion = ReadInt(root, "apiVersion"),
                GameVersionRange = ReadString(root, "gameVersionRange"),
                UnityVersion = ReadString(root, "unityVersion"),
                Description = ReadString(root, "description"),
                ContentTypes = ReadStringList(root, "contentTypes"),
                ContentIndex = ReadString(root, "contentIndex"),
                Entrypoints = ReadStringMap(root, "entrypoints"),
                Dependencies = ReadStringList(root, "dependencies"),
                OptionalDependencies = ReadStringList(root, "optionalDependencies"),
                Conflicts = ReadStringList(root, "conflicts"),
                RequestedCapabilities = ReadStringList(root, "requestedCapabilities"),
                NetworkPolicy = ReadString(root, "networkPolicy"),
                Bundles = ReadStringList(root, "bundles"),
                License = ReadString(root, "license")
            };

            if (!string.Equals(manifest.Format, "dummywar.mod", StringComparison.Ordinal))
                result.Errors.Add($"manifest.format must be 'dummywar.mod' (found '{manifest.Format}').");
            if (manifest.FormatVersion != 1)
                result.Errors.Add($"manifest.formatVersion must be 1 (found {manifest.FormatVersion}).");
            if (string.IsNullOrWhiteSpace(manifest.Id))
                result.Errors.Add("manifest.id is missing.");
            else if (!IdPattern.IsMatch(manifest.Id))
                result.Errors.Add($"manifest.id '{manifest.Id}' is invalid; expected ^[a-z0-9][a-z0-9_.-]{{1,62}}[a-z0-9]$.");
            if (string.IsNullOrWhiteSpace(manifest.Version))
                result.Errors.Add("manifest.version is missing.");
            if (string.IsNullOrWhiteSpace(manifest.Name))
                result.Warnings.Add("manifest.name is empty.");

            return manifest;
        }
    }

    private static Dictionary<string, string> ParseChecksums(byte[] bytes, DwmValidationResult result)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            result.Errors.Add("checksums.json is not valid JSON: " + ex.Message);
            return map;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("files", out var wrapped) &&
                wrapped.ValueKind == JsonValueKind.Object)
            {
                root = wrapped;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                result.Errors.Add("checksums.json must be a JSON object mapping paths to SHA-256 hashes.");
                return map;
            }

            foreach (var property in root.EnumerateObject())
            {
                var rawName = property.Name;
                var problem = CheckEntryPath(rawName);
                if (problem != null)
                {
                    result.Errors.Add($"Unsafe checksum path '{rawName}': {problem}.");
                    continue;
                }

                var name = NormalizeEntryName(rawName);
                if (name.Length == 0)
                {
                    result.Errors.Add("checksums.json contains an empty path.");
                    continue;
                }
                if (IsChecksums(name) || IsSignature(name))
                {
                    result.Warnings.Add($"checksums.json contains an entry for '{name}'; it is ignored.");
                    continue;
                }
                if (map.ContainsKey(name))
                {
                    result.Errors.Add($"checksums.json contains a duplicate path '{name}'.");
                    continue;
                }
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    result.Errors.Add($"Checksum for '{name}' is not a string.");
                    continue;
                }

                var hash = (property.Value.GetString() ?? "").Trim();
                if (!HashPattern.IsMatch(hash))
                {
                    result.Errors.Add($"Checksum for '{name}' is not a SHA-256 hex digest.");
                    continue;
                }
                if (!string.Equals(hash, hash.ToLowerInvariant(), StringComparison.Ordinal))
                {
                    result.Warnings.Add($"Checksum for '{name}' is not lowercase; accepting it case-insensitively.");
                    hash = hash.ToLowerInvariant();
                }
                map[name] = hash;
            }
        }
        return map;
    }

    private static string? HashEntry(ZipArchiveEntry entry, ref long total, string name, DwmValidationResult result)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var stream = entry.Open();
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total >= MaxUncompressedBytes)
                {
                    result.Errors.Add("Uncompressed content is 2 GiB or larger; the limit is 2 GiB.");
                    return null;
                }
                hash.AppendData(buffer, 0, read);
            }
            return ToHex(hash.GetHashAndReset());
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Cannot read '{name}': {ex.Message}");
            return null;
        }
    }

    private static byte[]? ReadEntryBytes(ZipArchiveEntry entry, long maxBytes, string label, DwmValidationResult result)
    {
        try
        {
            if (entry.Length > maxBytes)
            {
                result.Errors.Add($"{label} is too large.");
                return null;
            }

            using var stream = entry.Open();
            using var memory = new MemoryStream();
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    result.Errors.Add($"{label} is too large.");
                    return null;
                }
                memory.Write(buffer, 0, read);
            }
            return memory.ToArray();
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Cannot read {label}: {ex.Message}");
            return null;
        }
    }

    private static bool CopyEntryToFile(ZipArchiveEntry entry, string destFile, long maxBytes, DwmValidationResult result)
    {
        try
        {
            using var source = entry.Open();
            using var target = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None,
                81920, FileOptions.SequentialScan);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total >= maxBytes)
                {
                    result.Errors.Add("The .dwm entry is 1 GiB or larger; the .dwm limit is 1 GiB.");
                    return false;
                }
                target.Write(buffer, 0, read);
            }
            return true;
        }
        catch (Exception ex)
        {
            result.Errors.Add("Cannot extract package entry: " + ex.Message);
            return false;
        }
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive zip, string entryName)
    {
        var normalized = NormalizeEntryName(entryName);
        var exact = zip.GetEntry(entryName) ?? zip.GetEntry(normalized);
        if (exact != null) return exact;

        foreach (var entry in zip.Entries)
        {
            if (NormalizeEntryName(entry.FullName).Equals(normalized, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry) =>
        entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
        entry.FullName.EndsWith("\\", StringComparison.Ordinal) ||
        entry.Name.Length == 0;

    private static bool IsChecksums(string name) =>
        string.Equals(name, "checksums.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsSignature(string name) =>
        string.Equals(name, "signature.json", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeEntryName(string name) =>
        string.Join("/", name.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => part != "."));

    private static string? CheckEntryPath(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "empty name";
        if (rawName.IndexOf('\0') >= 0) return "contains a NUL character";

        var name = rawName.Replace('\\', '/');
        if (name.StartsWith("/", StringComparison.Ordinal)) return "absolute path";
        if (name.Length >= 2 && char.IsLetter(name[0]) && name[1] == ':') return "drive-qualified path";
        if (name.IndexOf(':') >= 0) return "contains ':'";

        foreach (var part in name.Split('/'))
        {
            if (part.Length == 0) continue;
            if (part == ".") continue;

            // Windows strips trailing dots/spaces, so ".. " or "..." can become
            // a parent-directory component after path normalization.
            var probe = part.TrimEnd(' ', '.');
            if (probe == "..") return "parent-directory traversal";
            if (probe.Length == 0) return "invalid path component";
            if (!string.Equals(probe, part, StringComparison.Ordinal))
                return "path component ends with a dot or space";
        }
        return null;
    }

    private static string ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return "";
        return ScalarText(value).Trim();
    }

    private static int ReadInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            return number;
        return 0;
    }

    private static List<string> ReadStringList(JsonElement root, string name)
    {
        var list = new List<string>();
        if (!root.TryGetProperty(name, out var value)) return list;

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                var text = item.ValueKind == JsonValueKind.Object &&
                           item.TryGetProperty("id", out var id)
                    ? ScalarText(id)
                    : ScalarText(item);
                text = text.Trim();
                if (text.Length > 0) list.Add(text);
            }
        }
        else if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or
                 JsonValueKind.True or JsonValueKind.False)
        {
            var text = ScalarText(value).Trim();
            if (text.Length > 0) list.Add(text);
        }
        return list;
    }

    private static Dictionary<string, string> ReadStringMap(JsonElement root, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            return map;

        foreach (var property in value.EnumerateObject())
            map[property.Name] = ScalarText(property.Value);
        return map;
    }

    private static string ScalarText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Object or JsonValueKind.Array => value.GetRawText(),
        _ => ""
    };

    private static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
