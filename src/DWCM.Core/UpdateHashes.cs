using System;
using System.IO;
using System.Security.Cryptography;

namespace DWCM.Core;

/// <summary>Разбор и проверка SHA-256 для файлов обновления.</summary>
public static class UpdateHashes
{
    private const string Sha256Prefix = "sha256:";

    public static string? NormalizeSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var text = value.Trim();
        if (text.StartsWith(Sha256Prefix, StringComparison.OrdinalIgnoreCase))
            text = text.Substring(Sha256Prefix.Length).Trim();

        if (text.Length != 64) return null;
        foreach (var c in text)
        {
            if (!Uri.IsHexDigit(c)) return null;
        }

        return text.ToUpperInvariant();
    }

    public static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// Ищет хеш файла в SHA256SUMS.txt. Поддерживает формат «hash  name»
    /// и «hash *name»; имя сравнивается без пути.
    /// </summary>
    public static string? FindChecksum(string checksumsText, string fileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(fileName))
            return null;

        string? found = null;
        foreach (var raw in checksumsText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length < 66 || line.StartsWith("#", StringComparison.Ordinal)) continue;

            var hash = NormalizeSha256(line.Substring(0, 64));
            if (hash == null) continue;

            var rest = line.Substring(64).TrimStart();
            if (rest.StartsWith("*", StringComparison.Ordinal))
                rest = rest.Substring(1).TrimStart();
            if (rest.Length == 0) continue;

            var listed = rest.Trim();
            var slash = listed.LastIndexOfAny(new[] { '/', '\\' });
            if (slash >= 0) listed = listed.Substring(slash + 1);
            if (!string.Equals(listed, fileName, StringComparison.OrdinalIgnoreCase)) continue;

            if (found != null && !string.Equals(found, hash, StringComparison.Ordinal))
                return null;
            found = hash;
        }

        return found;
    }

    public static void VerifyFile(string path, string expectedSha256)
    {
        var expected = NormalizeSha256(expectedSha256);
        if (expected == null)
            throw new UpdateException("hash", "Некорректная контрольная сумма обновления.");

        var actual = ComputeFileSha256(path);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new UpdateException("hash", "Контрольная сумма обновления не совпадает.");
    }
}
