using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DWCM.Core;

/// <summary>Файл, приложенный к релизу GitHub.</summary>
public sealed class UpdateReleaseAsset
{
    public string Name { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string Digest { get; init; } = "";
    public long Size { get; init; }
}

/// <summary>Результат проверки обновлений DummyWar Content Manager.</summary>
public sealed class UpdateCheckResult
{
    public Version CurrentVersion { get; init; } = new(0, 0, 0);
    public Version? LatestVersion { get; init; }
    public string ReleaseUrl { get; init; } = "";
    public string ReleaseName { get; init; } = "";
    public bool IsUpdateAvailable { get; init; }
    public List<UpdateReleaseAsset> Assets { get; init; } = new();

    /// <summary>Причина, по которой проверка не удалась. null — проверка прошла успешно.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// Проверяет последний релиз DWCM на GitHub. Сетевые ошибки и некорректные
/// ответы не выбрасывают исключения, а возвращаются в <see cref="UpdateCheckResult.Error"/>.
/// </summary>
public sealed class UpdateChecker
{
    public const string ReleasesApi = "https://api.github.com/repos/hegoleg/dummywar-content-manager/releases/latest";

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private static readonly char[] VersionSuffixChars = { '-', '+' };
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    public UpdateChecker(HttpClient? http = null, TimeSpan? timeout = null)
    {
        _http = http ?? SharedHttp;
        _timeout = timeout is { } t && t > TimeSpan.Zero ? t : RequestTimeout;
    }

    public async Task<UpdateCheckResult> CheckAsync(Version currentVersion, CancellationToken ct = default)
    {
        if (currentVersion == null) throw new ArgumentNullException(nameof(currentVersion));
        currentVersion = NormalizeVersion(currentVersion);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
            request.Headers.TryAddWithoutValidation("User-Agent", "DummyWarContentManager/" + currentVersion.ToString(3));
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Failure(currentVersion,
                    $"GitHub API вернул HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
            }

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParseLatestRelease(currentVersion, json);
        }
        catch (OperationCanceledException ex)
        {
            return Failure(currentVersion,
                ct.IsCancellationRequested
                    ? "Проверка обновлений отменена."
                    : $"GitHub не ответил за {_timeout.TotalSeconds:0.#} с.", ex);
        }
        catch (Exception ex)
        {
            return Failure(currentVersion, "Не удалось проверить обновления на GitHub.", ex);
        }
    }

    /// <summary>Разбирает ответ GitHub releases/latest без сетевого запроса.</summary>
    public static UpdateCheckResult ParseLatestRelease(Version currentVersion, string json)
    {
        if (currentVersion == null) throw new ArgumentNullException(nameof(currentVersion));
        currentVersion = NormalizeVersion(currentVersion);

        if (string.IsNullOrWhiteSpace(json))
            return Failure(currentVersion, "GitHub вернул пустой ответ.");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Failure(currentVersion, "GitHub вернул неожиданный JSON.");

            var tag = ReadText(root, "tag_name");
            if (string.IsNullOrWhiteSpace(tag))
                return Failure(currentVersion, "В ответе GitHub нет tag_name.");

            var latest = ParseVersionTag(tag);
            if (latest == null)
                return Failure(currentVersion, "Не удалось разобрать тег релиза: " + tag);

            var url = ReadText(root, "html_url");
            if (string.IsNullOrWhiteSpace(url) || !IsWebUrl(url))
                return Failure(currentVersion, "В ответе GitHub нет корректного html_url.");

            return new UpdateCheckResult
            {
                CurrentVersion = currentVersion,
                LatestVersion = latest,
                ReleaseUrl = url,
                ReleaseName = ReadText(root, "name"),
                Assets = ReadAssets(root),
                IsUpdateAvailable = latest.CompareTo(currentVersion) > 0
            };
        }
        catch (JsonException ex)
        {
            return Failure(currentVersion, "Некорректный JSON от GitHub.", ex);
        }
    }

    /// <summary>
    /// Разбирает тег релиза: допускает ведущую «v», отбрасывает суффикс
    /// prerelease/build и дополняет версию нулями до четырёх компонентов.
    /// </summary>
    public static Version? ParseVersionTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;

        var text = tag.Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            text = text.Substring(1).Trim();
        if (text.Length == 0) return null;

        var cut = text.IndexOfAny(VersionSuffixChars);
        if (cut >= 0) text = text.Substring(0, cut).Trim();

        if (!Version.TryParse(text, out var version)) return null;
        return NormalizeVersion(version);
    }

    public static Version NormalizeVersion(Version version)
    {
        if (version == null) throw new ArgumentNullException(nameof(version));
        var build = version.Build < 0 ? 0 : version.Build;
        var revision = version.Revision < 0 ? 0 : version.Revision;
        return new Version(version.Major, version.Minor, build, revision);
    }

    private static List<UpdateReleaseAsset> ReadAssets(JsonElement root)
    {
        var assets = new List<UpdateReleaseAsset>();
        if (!TryGet(root, out var array, "assets") || array.ValueKind != JsonValueKind.Array)
            return assets;

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = ReadText(item, "name").Trim();
            if (name.Length == 0) continue;

            assets.Add(new UpdateReleaseAsset
            {
                Name = name,
                DownloadUrl = ReadText(item, "browser_download_url").Trim(),
                Digest = ReadText(item, "digest").Trim(),
                Size = ReadLong(item, "size")
            });
        }

        return assets;
    }

    private static string ReadText(JsonElement root, string name)
    {
        if (!TryGet(root, out var value, name) || value.ValueKind != JsonValueKind.String)
            return "";
        return value.GetString() ?? "";
    }

    private static long ReadLong(JsonElement root, string name)
    {
        if (!TryGet(root, out var value, name)) return 0;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;

        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        return 0;
    }

    private static bool TryGet(JsonElement root, out JsonElement value, params string[] names)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out value)) return true;
        }

        foreach (var prop in root.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool IsWebUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static UpdateCheckResult Failure(Version currentVersion, string error, Exception? ex = null)
    {
        Log.Warn(ex == null
            ? "Обновления: " + error
            : "Обновления: " + error + " (" + ex.GetType().Name + ": " + ex.Message + ")");
        return new UpdateCheckResult { CurrentVersion = currentVersion, Error = error };
    }
}
