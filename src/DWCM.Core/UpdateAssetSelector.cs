using System;
using System.Linq;

namespace DWCM.Core;

/// <summary>Результат выбора файла обновления из релиза.</summary>
public sealed class UpdateAssetSelection
{
    public UpdateReleaseAsset? Asset { get; init; }
    public string ExpectedName { get; init; } = "";
    public UpdateBuildVariant Variant { get; init; }
    public string? Error { get; init; }
    public bool IsSuccess => Asset != null && Error == null;
}

/// <summary>Детерминированный выбор zip-файла обновления под текущую сборку.</summary>
public static class UpdateAssetSelector
{
    public const string RepoPathPrefix = "/hegoleg/dummywar-content-manager/releases/";
    public const string ChecksumsAssetName = "SHA256SUMS.txt";

    public static string FormatVersion(Version version)
    {
        if (version == null) throw new ArgumentNullException(nameof(version));
        return version.Revision > 0 ? version.ToString(4) : version.ToString(3);
    }

    public static string ExpectedAssetName(Version latestVersion, UpdateBuildVariant variant)
    {
        var version = FormatVersion(UpdateChecker.NormalizeVersion(latestVersion));
        return variant == UpdateBuildVariant.SelfContained
            ? "DummyWarContentManager-" + version + "-selfcontained.zip"
            : "DummyWarContentManager-" + version + ".zip";
    }

    public static UpdateAssetSelection Select(UpdateCheckResult check, UpdateBuildVariant variant)
    {
        if (check?.LatestVersion == null)
        {
            return new UpdateAssetSelection
            {
                Variant = variant,
                Error = "В ответе GitHub нет версии релиза."
            };
        }

        var expected = ExpectedAssetName(check.LatestVersion, variant);
        var selection = new UpdateAssetSelection { ExpectedName = expected, Variant = variant };
        var matches = check.Assets
            .Where(a => string.Equals(a.Name, expected, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            return new UpdateAssetSelection
            {
                ExpectedName = expected,
                Variant = variant,
                Error = "В релизе нет файла " + expected + "."
            };
        }

        // Точное совпадение имени важнее регистронезависимого fallback.
        var asset = matches.FirstOrDefault(a => string.Equals(a.Name, expected, StringComparison.Ordinal))
                    ?? matches[0];

        if (!IsAllowedAssetUrl(asset.DownloadUrl))
        {
            return new UpdateAssetSelection
            {
                ExpectedName = expected,
                Variant = variant,
                Error = "Файл обновления имеет недопустимый URL."
            };
        }

        if (asset.Size > UpdateInstaller.MaxUpdateBytes)
        {
            return new UpdateAssetSelection
            {
                ExpectedName = expected,
                Variant = variant,
                Error = "Файл обновления слишком большой."
            };
        }

        return new UpdateAssetSelection
        {
            Asset = asset,
            ExpectedName = expected,
            Variant = variant
        };
    }

    public static bool IsAllowedAssetUrl(string url)
    {
        if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.AbsolutePath.StartsWith(RepoPathPrefix, StringComparison.Ordinal)) return false;
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0) return false;
        return true;
    }

    public static bool IsAllowedReleasePageUrl(string url)
    {
        if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return false;
        return uri.AbsolutePath.StartsWith("/hegoleg/dummywar-content-manager/releases", StringComparison.Ordinal);
    }

    public static UpdateReleaseAsset? FindChecksumsAsset(UpdateCheckResult check)
    {
        return check.Assets.FirstOrDefault(a =>
            string.Equals(a.Name, ChecksumsAssetName, StringComparison.OrdinalIgnoreCase));
    }
}
