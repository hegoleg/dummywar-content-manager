using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DWCM.Core;

/// <summary>
/// Downloads and unpacks BepInEx 5.4.23.6 (win x64) on demand.
/// The archive is cached, size- and SHA-256-checked and extracted with
/// zip-slip protection into <see cref="AppPaths.BepInExDir"/>.
/// </summary>
public sealed class BepInExInstaller
{
    private const long ExpectedSize = 642076;
    private const string ExpectedSha256 = "6C57A714A892EFB4E9E1FEF63D608A3391F30EC984031C465404E4EE381A0755";
    private const int CopyBufferSize = 81920;

    private static readonly HttpClient Client = CreateClient();

    private readonly AppPaths _paths;

    public BepInExInstaller(AppPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public bool IsInstalled =>
        File.Exists(Path.Combine(_paths.BepInExDir, "BepInEx", "core", "BepInEx.Preloader.dll"));

    public async Task EnsureAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (IsInstalled)
        {
            progress?.Report("BepInEx уже установлен.");
            return;
        }

        Directory.CreateDirectory(_paths.CacheDir);
        var zipPath = Path.Combine(_paths.CacheDir, $"BepInEx_win_x64_{Known.BepInExVersion}.zip");

        if (!File.Exists(zipPath) || !IsArchiveValid(zipPath))
        {
            TryDeleteFile(zipPath);
            await DownloadAsync(zipPath, progress, ct).ConfigureAwait(false);
        }

        if (!IsArchiveValid(zipPath))
        {
            TryDeleteFile(zipPath);
            throw new InvalidDataException(
                $"Архив BepInEx повреждён: ожидался размер {ExpectedSize} байт и SHA-256 {ExpectedSha256}.");
        }

        progress?.Report("Распаковка BepInEx...");
        ExtractToTools(zipPath, progress, ct);

        if (!IsInstalled)
            throw new InvalidDataException("В архиве BepInEx нет файла BepInEx\\core\\BepInEx.Preloader.dll.");

        progress?.Report("BepInEx установлен.");
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DummyWarContentManager/1.0");
        return client;
    }

    private static async Task DownloadAsync(string zipPath, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report($"Скачивание BepInEx {Known.BepInExVersion} (win x64)...");
        var partPath = zipPath + ".part";
        TryDeleteFile(partPath);

        try
        {
            using var response = await Client
                .GetAsync(Known.BepInExZipUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? ExpectedSize;
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(
                partPath, FileMode.Create, FileAccess.Write, FileShare.None,
                CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

            var buffer = new byte[CopyBufferSize];
            long received = 0;
            var lastPercent = -1;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;
                var percent = total > 0 ? (int)Math.Min(100, received * 100 / total) : 0;
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report($"Скачивание BepInEx: {percent}% ({received} из {total} байт)");
                }
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
            output.Close();

            File.Move(partPath, zipPath, true);
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    private void ExtractToTools(string zipPath, IProgress<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(_paths.ToolsDir);
        var tempDir = Path.Combine(_paths.ToolsDir, ".bepinex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            ExtractZipSafely(zipPath, tempDir, progress, ct);

            if (Directory.Exists(_paths.BepInExDir))
                DeleteDirectory(_paths.BepInExDir);

            Directory.Move(tempDir, _paths.BepInExDir);
        }
        catch
        {
            try
            {
                if (Directory.Exists(tempDir)) DeleteDirectory(tempDir);
            }
            catch { }
            throw;
        }
    }

    private static void ExtractZipSafely(
        string zipPath,
        string destinationRoot,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationRoot));
        var rootPrefix = root + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries;
        for (var i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            var name = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (name.Length == 0) continue;

            string target;
            try
            {
                target = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidDataException("Небезопасный путь в архиве BepInEx: " + entry.FullName, ex);
            }

            if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Небезопасный путь в архиве BepInEx: " + entry.FullName);

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }

            if (i == entries.Count - 1 || i % 10 == 0)
                progress?.Report($"Распаковка BepInEx: {i + 1}/{entries.Count}");
        }
    }

    private static bool IsArchiveValid(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != ExpectedSize) return false;

            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            return string.Equals(hash, ExpectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;

        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path, false);
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(entry, false);
                else
                    DeleteDirectory(entry);
            }
            else
            {
                try { File.SetAttributes(entry, FileAttributes.Normal); } catch { }
                File.Delete(entry);
            }
        }

        Directory.Delete(path, false);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
