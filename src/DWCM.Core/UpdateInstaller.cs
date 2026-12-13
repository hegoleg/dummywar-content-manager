using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DWCM.Core;

/// <summary>Ошибка подготовки или установки обновления.</summary>
public sealed class UpdateException : Exception
{
    public string Code { get; }

    public UpdateException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = string.IsNullOrWhiteSpace(code) ? "update" : code;
    }
}

/// <summary>Проверенный и распакованный пакет обновления, готовый к установке.</summary>
public sealed class PreparedUpdate
{
    public string InstallDir { get; init; } = "";
    public string TempRoot { get; init; } = "";
    public string PayloadDir { get; init; } = "";
    public string AssetName { get; init; } = "";
    public UpdateBuildVariant Variant { get; init; }
    public string ExpectedSha256 { get; init; } = "";
    public long Size { get; init; }
    public string ReleaseUrl { get; init; } = "";
}

/// <summary>
/// Скачивает zip обновления, проверяет SHA-256 и безопасно распаковывает его.
/// Сам ничего не устанавливает и не запускает — установкой занимается UpdateHelper.
/// </summary>
public sealed class UpdateInstaller
{
    public const long MaxUpdateBytes = 300L * 1024 * 1024;
    public const long MaxChecksumBytes = 2L * 1024 * 1024;
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(20);

    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _http;
    private readonly TimeSpan _downloadTimeout;

    public UpdateInstaller(HttpClient? http = null, TimeSpan? downloadTimeout = null)
    {
        _http = http ?? SharedHttp;
        _downloadTimeout = downloadTimeout is { } t && t > TimeSpan.Zero ? t : DownloadTimeout;
    }

    public async Task<PreparedUpdate> PrepareAsync(UpdateCheckResult check, UpdateBuildVariant variant,
        string installDir, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (check == null) throw new ArgumentNullException(nameof(check));
        if (string.IsNullOrWhiteSpace(installDir))
            throw new UpdateException("install", "Не указана папка установки.");

        var latest = check.LatestVersion;
        if (!check.IsUpdateAvailable || latest == null)
            throw new UpdateException("no_update", "Обновление не требуется.");

        var selection = UpdateAssetSelector.Select(check, variant);
        if (!selection.IsSuccess || selection.Asset == null)
            throw new UpdateException("asset", selection.Error ?? "Не удалось выбрать файл обновления.");

        var asset = selection.Asset;
        var fullInstallDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        EnsureInstallWritable(fullInstallDir);
        Log.Info("Обновления: выбран файл " + asset.Name + " (" + variant + ").");

        var tempRoot = Path.Combine(Path.GetTempPath(), "dwcm-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRoot);
            var expected = await ResolveExpectedShaAsync(check, asset, tempRoot, progress, ct)
                .ConfigureAwait(false);

            var zipPath = Path.Combine(tempRoot, "update.zip");
            progress?.Report("Скачивание обновления…");
            var actual = await DownloadAsync(asset, zipPath, progress, ct).ConfigureAwait(false);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("hash", "Контрольная сумма обновления не совпадает.");

            var payloadDir = Path.Combine(tempRoot, "payload");
            progress?.Report("Проверка и распаковка обновления…");
            ExtractAndValidate(zipPath, payloadDir, variant);
            TryDeleteFile(zipPath);

            return new PreparedUpdate
            {
                InstallDir = fullInstallDir,
                TempRoot = tempRoot,
                PayloadDir = payloadDir,
                AssetName = asset.Name,
                Variant = variant,
                ExpectedSha256 = expected,
                Size = asset.Size,
                ReleaseUrl = check.ReleaseUrl
            };
        }
        catch (UpdateException)
        {
            CleanupTemp(tempRoot);
            throw;
        }
        catch (Exception ex)
        {
            CleanupTemp(tempRoot);
            throw new UpdateException("update", "Не удалось подготовить обновление: " + ex.Message, ex);
        }
    }

    private async Task<string> ResolveExpectedShaAsync(UpdateCheckResult check, UpdateReleaseAsset asset,
        string tempRoot, IProgress<string>? progress, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(asset.Digest))
        {
            var digest = UpdateHashes.NormalizeSha256(asset.Digest);
            if (digest == null)
                throw new UpdateException("hash", "GitHub вернул некорректную контрольную сумму файла обновления.");
            Log.Info("Обновления: используется SHA-256 из GitHub API.");
            return digest;
        }

        var sums = UpdateAssetSelector.FindChecksumsAsset(check);
        if (sums == null)
            throw new UpdateException("hash", "В релизе нет ни digest файла, ни SHA256SUMS.txt.");

        if (!UpdateAssetSelector.IsAllowedAssetUrl(sums.DownloadUrl))
            throw new UpdateException("url", "SHA256SUMS.txt имеет недопустимый URL.");

        progress?.Report("Загрузка SHA256SUMS.txt…");
        var sumsPath = Path.Combine(tempRoot, "SHA256SUMS.txt");
        var actual = await DownloadAsync(sums, sumsPath, progress, ct, MaxChecksumBytes).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(sums.Digest))
        {
            var expected = UpdateHashes.NormalizeSha256(sums.Digest);
            if (expected == null || !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("hash", "Контрольная сумма SHA256SUMS.txt не совпадает.");
        }

        var text = File.ReadAllText(sumsPath);
        var hash = UpdateHashes.FindChecksum(text, asset.Name);
        if (hash == null)
            throw new UpdateException("hash", "В SHA256SUMS.txt нет хеша для " + asset.Name + ".");

        Log.Info("Обновления: используется SHA-256 из SHA256SUMS.txt.");
        return hash;
    }

    public async Task<string> DownloadAsync(UpdateReleaseAsset asset, string destPath,
        IProgress<string>? progress = null, CancellationToken ct = default, long maxBytes = MaxUpdateBytes)
    {
        if (asset == null) throw new ArgumentNullException(nameof(asset));
        if (string.IsNullOrWhiteSpace(destPath))
            throw new UpdateException("download", "Не указан путь для скачивания обновления.");
        if (maxBytes <= 0) throw new UpdateException("download", "Некорректный лимит размера обновления.");
        if (!UpdateAssetSelector.IsAllowedAssetUrl(asset.DownloadUrl))
            throw new UpdateException("url", "Файл обновления имеет недопустимый URL.");
        if (asset.Size > maxBytes)
            throw new UpdateException("size", "Файл обновления слишком большой.");

        var fullDest = Path.GetFullPath(destPath);
        var dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var request = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", "DummyWarContentManager/updater");
        request.Headers.TryAddWithoutValidation("Accept", "application/zip, application/octet-stream, */*");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_downloadTimeout);

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new UpdateException("network",
                    $"GitHub вернул HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) при скачивании обновления.");

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is > 0 && contentLength > maxBytes)
                throw new UpdateException("size", "Файл обновления слишком большой.");

            var total = contentLength ?? asset.Size;
            long done = 0;
            var lastReport = DateTime.UtcNow;
            var lastPercent = -1;

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            await using (var target = new FileStream(fullDest, FileMode.Create, FileAccess.Write, FileShare.None,
                             81920, useAsync: true))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token)
                        .ConfigureAwait(false);
                    if (read <= 0) break;

                    done += read;
                    if (done > maxBytes)
                        throw new UpdateException("size", "Файл обновления слишком большой.");

                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);

                    if (DateTime.UtcNow - lastReport >= TimeSpan.FromMilliseconds(250))
                    {
                        var percent = total > 0 ? (int)(done * 100 / total) : -1;
                        if (percent != lastPercent)
                        {
                            ReportProgress(progress, done, total);
                            lastPercent = percent;
                        }
                        lastReport = DateTime.UtcNow;
                    }
                }
            }

            if (done == 0)
                throw new UpdateException("empty", "GitHub вернул пустой файл обновления.");
            if (contentLength is > 0 && done != contentLength)
                throw new UpdateException("network", "Загрузка обновления оборвалась.");
            if (asset.Size > 0 && done != asset.Size)
                throw new UpdateException("size", "Размер скачанного файла не совпадает с размером из GitHub.");

            ReportProgress(progress, done, total > 0 ? total : done);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            TryDeleteFile(fullDest);
            throw new UpdateException("timeout",
                $"Загрузка обновления не завершилась за {_downloadTimeout.TotalMinutes:0} минут.", ex);
        }
        catch (UpdateException)
        {
            TryDeleteFile(fullDest);
            throw;
        }
        catch (HttpRequestException ex)
        {
            TryDeleteFile(fullDest);
            throw new UpdateException("network", "Не удалось скачать обновление: " + ex.Message, ex);
        }
        catch (IOException ex)
        {
            TryDeleteFile(fullDest);
            throw new UpdateException("network", "Ошибка записи файла обновления: " + ex.Message, ex);
        }
        catch (Exception ex)
        {
            TryDeleteFile(fullDest);
            throw new UpdateException("download", "Не удалось скачать обновление: " + ex.Message, ex);
        }
    }

    public static void ExtractAndValidate(string zipPath, string destDir, UpdateBuildVariant variant)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            throw new UpdateException("zip", "Файл обновления не найден.");
        if (string.IsNullOrWhiteSpace(destDir))
            throw new UpdateException("zip", "Не указана папка для распаковки обновления.");

        try
        {
            var entries = SafeZip.ReadEntries(zipPath);
            var stripRoot = ResolveStripRoot(entries);
            SafeZip.ExtractToDirectory(zipPath, destDir, stripRoot, overwrite: true);

            var exe = Path.Combine(destDir, UpdateHelper.ExecutableName);
            if (!File.Exists(exe) || new FileInfo(exe).Length == 0)
                throw new UpdateException("layout", "В обновлении нет DummyWarContentManager.exe.");

            var assets = Path.Combine(destDir, "assets");
            if (!Directory.Exists(assets))
                throw new UpdateException("layout", "В обновлении нет папки assets.");

            var marker = UpdateBuildInfo.TryReadMarker(destDir);
            if (marker.HasValue && marker.Value != variant)
            {
                throw new UpdateException("variant",
                    "В архиве обновления находится другая сборка (" +
                    (marker.Value == UpdateBuildVariant.SelfContained ? "self-contained" : "framework-dependent") +
                    ").");
            }
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateException("zip", "Не удалось безопасно распаковать обновление: " + ex.Message, ex);
        }
    }

    private static string? ResolveStripRoot(System.Collections.Generic.List<SafeZipEntry> entries)
    {
        var names = entries.ConvertAll(e => e.Name);
        foreach (var name in names)
        {
            if (string.Equals(name, UpdateHelper.ExecutableName, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        var root = SafeZip.CommonRoot(names);
        if (string.IsNullOrEmpty(root)) return null;

        var nestedExe = root + "/" + UpdateHelper.ExecutableName;
        foreach (var name in names)
        {
            if (string.Equals(name, nestedExe, StringComparison.OrdinalIgnoreCase))
                return root;
        }

        return null;
    }

    public static void EnsureInstallWritable(string installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir))
            throw new UpdateException("install", "Не указана папка установки.");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        var exe = Path.Combine(full, UpdateHelper.ExecutableName);
        if (!File.Exists(exe))
            throw new UpdateException("install", "В папке установки нет DummyWarContentManager.exe.");

        string? probe = null;
        try
        {
            var attributes = File.GetAttributes(exe);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                throw new UpdateException("access_denied",
                    "Файл DummyWarContentManager.exe защищён от записи. Снимите атрибут «только чтение» или скачайте обновление вручную.");
            }

            probe = Path.Combine(full, ".dwcm-write-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }
            File.Delete(probe);
            probe = null;
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateException("access_denied",
                "Нет прав на запись в папку установки:\n" + full +
                "\n\nЗапустите менеджер от имени администратора или скачайте обновление вручную.", ex);
        }
        finally
        {
            if (probe != null) TryDeleteFile(probe);
        }
    }

    private static void ReportProgress(IProgress<string>? progress, long done, long total)
    {
        if (progress == null) return;

        var doneMb = (done / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture);
        if (total <= 0)
        {
            progress.Report("Скачивание обновления: " + doneMb + " МБ");
            return;
        }

        var totalMb = (total / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture);
        var percent = (int)(done * 100 / total);
        progress.Report($"Скачивание обновления: {doneMb} из {totalMb} МБ ({percent}%)");
    }

    private static void CleanupTemp(string tempRoot)
    {
        try
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
        catch (Exception ex)
        {
            Log.Warn("Обновления: не удалось удалить временную папку: " + ex.Message);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
