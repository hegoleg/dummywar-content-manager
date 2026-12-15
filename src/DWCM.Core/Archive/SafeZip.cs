using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace DWCM.Core;

public sealed class ZipLimits
{
    public int MaxEntries { get; init; } = 10000;
    public long MaxTotalUncompressed { get; init; } = 2L * 1024 * 1024 * 1024;
    public long MaxSingleFile { get; init; } = 1L * 1024 * 1024 * 1024;
    public int MaxCompressionRatio { get; init; } = 250;

    public static readonly ZipLimits Default = new();
}

public sealed class SafeZipEntry
{
    public string Name { get; init; } = "";
    public long Length { get; init; }
    public long CompressedLength { get; init; }
    public bool IsDirectory { get; init; }
}

public sealed class SafeZip
{
    public static string Normalize(string name) => (name ?? "").Replace('\\', '/').TrimStart('/');

    public static bool IsSafeRelativePath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = Normalize(name);
        if (n.Length == 0 || n.EndsWith("/", StringComparison.Ordinal)) return false;
        if (n.Contains('\0')) return false;
        if (n.StartsWith("/", StringComparison.Ordinal)) return false;
        if (n.Length >= 2 && n[1] == ':') return false;
        var invalid = Path.GetInvalidFileNameChars().Where(c => c != '/' && c != '\\').ToArray();
        var parts = n.Split('/');
        foreach (var p in parts)
        {
            if (p.Length == 0 || p == "." || p == "..") return false;
            if (p.IndexOfAny(invalid) >= 0) return false;
        }
        return true;
    }

    public static List<SafeZipEntry> ReadEntries(string zipPath, ZipLimits? limits = null)
    {
        limits ??= ZipLimits.Default;
        using var fs = File.OpenRead(zipPath);
        using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
        var result = new List<SafeZipEntry>();
        long total = 0;
        foreach (var e in za.Entries)
        {
            var name = Normalize(e.FullName);
            if (name.EndsWith("/", StringComparison.Ordinal) || name.Length == 0) continue;
            if (result.Count >= limits.MaxEntries)
                throw new InvalidDataException("В архиве слишком много файлов.");
            if (!IsSafeRelativePath(name))
                throw new InvalidDataException("Небезопасный путь в архиве: " + e.FullName);
            if (e.Length > limits.MaxSingleFile)
                throw new InvalidDataException("Файл слишком большой: " + name);
            total += e.Length;
            if (total > limits.MaxTotalUncompressed)
                throw new InvalidDataException("Архив распаковывается слишком сильно (лимит 2 ГиБ).");
            if (e.CompressedLength > 0 && e.Length > 1024 * 1024)
            {
                var ratio = e.Length / Math.Max(1, e.CompressedLength);
                if (ratio > limits.MaxCompressionRatio)
                    throw new InvalidDataException("Подозрительная степень сжатия: " + name);
            }
            result.Add(new SafeZipEntry
            {
                Name = name, Length = e.Length, CompressedLength = e.CompressedLength,
                IsDirectory = false
            });
        }
        return result;
    }

    public static string? CommonRoot(IEnumerable<string> names)
    {
        string? root = null;
        foreach (var raw in names)
        {
            var n = Normalize(raw);
            if (!n.Contains('/')) return null;
            var first = n[..n.IndexOf('/')];
            if (root == null) root = first;
            else if (!string.Equals(root, first, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return root;
    }

    public static int ExtractToDirectory(string zipPath, string destDir, string? stripRoot = null,
        bool overwrite = true, ZipLimits? limits = null, Action<string>? log = null)
    {
        limits ??= ZipLimits.Default;
        var entries = ReadEntries(zipPath, limits);
        Directory.CreateDirectory(destDir);
        var root = Path.GetFullPath(destDir);
        int count = 0;
        using var fs = File.OpenRead(zipPath);
        using var za = new ZipArchive(fs, ZipArchiveMode.Read);
        foreach (var e in za.Entries)
        {
            var name = Normalize(e.FullName);
            if (name.EndsWith("/", StringComparison.Ordinal) || name.Length == 0) continue;
            if (stripRoot != null)
            {
                if (!name.StartsWith(stripRoot + "/", StringComparison.OrdinalIgnoreCase)) continue;
                name = name[(stripRoot.Length + 1)..];
            }
            if (name.Length == 0) continue;
            var dest = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Выход за пределы папки: " + e.FullName);
            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (!overwrite && File.Exists(dest)) continue;
            e.ExtractToFile(dest, overwrite);
            count++;
            if (count % 250 == 0) log?.Invoke($"Распаковано файлов: {count}");
        }
        log?.Invoke($"Распаковано файлов: {count}");
        return count;
    }

    /// <summary>Reads one entry into memory, refusing anything larger than maxBytes.</summary>
    public static byte[] ReadBytes(string zipPath, string entryName, long maxBytes)
    {
        using var fs = File.OpenRead(zipPath);
        using var za = new ZipArchive(fs, ZipArchiveMode.Read);
        var e = za.Entries.FirstOrDefault(x =>
            string.Equals(Normalize(x.FullName), Normalize(entryName), StringComparison.OrdinalIgnoreCase));
        if (e == null) throw new FileNotFoundException("Нет файла в архиве: " + entryName);
        if (e.Length > maxBytes) throw new InvalidDataException("Файл в архиве слишком большой: " + entryName);
        using var s = e.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = s.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (ms.Length + read > maxBytes) throw new InvalidDataException("Файл в архиве слишком большой: " + entryName);
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    public static string ReadTextEntry(string zipPath, string entryName)
    {
        using var fs = File.OpenRead(zipPath);
        using var za = new ZipArchive(fs, ZipArchiveMode.Read);
        var e = za.Entries.FirstOrDefault(x =>
            string.Equals(Normalize(x.FullName), Normalize(entryName), StringComparison.OrdinalIgnoreCase));
        if (e == null) throw new FileNotFoundException("Нет файла в архиве: " + entryName);
        using var s = e.Open();
        using var r = new StreamReader(s, Encoding.UTF8, true);
        return r.ReadToEnd();
    }
}
