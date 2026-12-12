using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DWCM.Core;

/// <summary>Ошибка каталога DummyWar. Code — короткий машинный код причины.</summary>
public sealed class CatalogException : Exception
{
    public string Code { get; }

    public CatalogException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = string.IsNullOrWhiteSpace(code) ? "catalog" : code;
    }
}

/// <summary>Клиент официального каталога сообщества DummyWar.</summary>
public sealed class CatalogClient
{
    public const string ApiBase = "https://www.dummywar.dev/api/community";
    public const string DownloadBase = "https://www.dummywar.dev/community-download";
    public const string UserAgent = "DummyWarContentManager/1.0 (+https://www.dummywar.dev/mods)";
    public const int PageSize = 100;
    public const long MaxDownloadBytes = 210L * 1024 * 1024;

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private const int MaxPages = 1000;

    private static readonly Encoding Utf8Strict = new UTF8Encoding(false, true);
    private static readonly Encoding Cp1251 = CreateEncoding(1251);
    private static readonly Encoding Cp1251Loose = CreateLooseEncoding(1251);
    private static readonly Encoding Cp1252 = CreateEncoding(1252);

    private static readonly string[] ZipMediaTypes =
    {
        "application/zip",
        "application/x-zip",
        "application/x-zip-compressed",
        "application/x-compressed",
        "multipart/x-zip"
    };

    // Символы, которые получаются при чтении UTF-8 как Windows-1251.
    private const string CyrillicMojibakeChars =
        "ЂЃ‚ѓ„…†‡€‰Љ‹ЊЌЋЏђ‘’“”•–—™љ›њќћџ\u00A0ЎўЈ¤Ґ¦§Ё©Є«¬\u00AD®Ї°±Ііґµ¶·ё№є»јЅѕї";

    private readonly AppPaths _paths;
    private readonly HttpClient _http;

    public CatalogClient(AppPaths paths, HttpClient? http = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    // ---------------------------------------------------------------- API

    public async Task<List<CatalogItem>> FetchAllAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var result = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offset = 0;
        var total = -1;
        var pages = 0;

        while (pages < MaxPages)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(total > 0
                ? $"Каталог: {result.Count} из {total}…"
                : "Загрузка каталога…");

            string? json;
            try
            {
                json = await GetJsonAsync($"{ApiBase}/mods?limit={PageSize}&offset={offset}", ct, allowNotFound: false)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (pages > 0 && IsPageFailure(ex, ct))
            {
                Log.Warn($"Каталог: страница offset={offset} не загрузилась: {ex.Message}");
                break;
            }

            if (json == null) throw new CatalogException("not_found", "Каталог не найден.");

            List<CatalogItem> page;
            try
            {
                page = ParsePage(json, out var pageTotal);
                if (pageTotal > 0) total = pageTotal;
            }
            catch (Exception ex) when (pages > 0 && IsPageFailure(ex, ct))
            {
                Log.Warn($"Каталог: страница offset={offset} не разобралась: {ex.Message}");
                break;
            }

            pages++;
            foreach (var item in page)
            {
                var id = item.Id.Trim();
                if (id.Length == 0) continue;
                if (seen.Add(id)) result.Add(item);
            }

            offset += page.Count;
            if (page.Count == 0) break;
            if (total > 0 && offset >= total) break;
            if (total <= 0 && page.Count < PageSize) break;
        }

        SaveCache(result);
        progress?.Report($"Каталог: {result.Count} мод(ов).");
        return result;
    }

    public async Task<CatalogItem?> GetAsync(string id, CancellationToken ct = default)
    {
        var key = NormalizeId(id);
        var json = await GetJsonAsync($"{ApiBase}/mods/{Uri.EscapeDataString(key)}", ct, allowNotFound: true)
            .ConfigureAwait(false);
        if (json == null) return null;
        return ParseDetails(json).Item;
    }

    /// <summary>Cover/avatar image bytes from the public community media endpoint.</summary>
    public async Task<byte[]?> FetchCoverAsync(string coverId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(coverId)) return null;
        try
        {
            var url = "https://www.dummywar.dev/community-media/" + Uri.EscapeDataString(coverId);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "image/webp,image/png,image/jpeg,image/*");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RequestTimeout);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength is > 20 * 1024 * 1024) return null;
            return await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> DownloadAsync(string id, string destZip,
        IProgress<(long done, long total)>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destZip))
            throw new CatalogException("invalid_dest", "Не указан путь для сохранения файла.");

        var key = NormalizeId(id);
        var json = await GetJsonAsync($"{ApiBase}/mods/{Uri.EscapeDataString(key)}", ct, allowNotFound: true)
            .ConfigureAwait(false);
        if (json == null)
            throw new CatalogException("not_found", $"Мод «{key}» не найден в каталоге.");

        var details = ParseDetails(json);
        if (details.Item == null)
            throw new CatalogException("parse", $"Не удалось разобрать данные мода «{key}».");

        var item = details.Item;
        if (item.External)
        {
            var where = string.IsNullOrWhiteSpace(item.DownloadUrl) ? "" : ": " + item.DownloadUrl;
            throw new CatalogException("external",
                $"Мод «{item.Title}» размещён автором на внешнем сайте{where}. Скачайте его вручную.");
        }

        if (string.IsNullOrWhiteSpace(details.FileId))
            throw new CatalogException("no_file", $"У мода «{item.Title}» нет файла для скачивания.");

        var url = $"{DownloadBase}/{Uri.EscapeDataString(key)}";
        var dir = Path.GetDirectoryName(Path.GetFullPath(destZip));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var part = destZip + ".part";
        try { if (File.Exists(part)) File.Delete(part); } catch { }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await DownloadBodyAsync(url, part, attempt > 0, progress, ct).ConfigureAwait(false);
                File.Move(part, destZip, overwrite: true);
                return Path.GetFullPath(destZip);
            }
            catch (CatalogException ex) when (attempt == 0 && (ex.Code == "network" || ex.Code == "timeout"))
            {
                Log.Warn("Каталог: повтор загрузки после ошибки: " + ex.Message);
            }
            catch
            {
                try { File.Delete(part); } catch { }
                throw;
            }
        }

        try { File.Delete(part); } catch { }
        throw new CatalogException("network", "Не удалось скачать файл мода.");
    }

    private async Task DownloadBodyAsync(string url, string part, bool resume,
        IProgress<(long done, long total)>? progress, CancellationToken ct)
    {
        var existing = resume && File.Exists(part) ? new FileInfo(part).Length : 0;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/zip, application/octet-stream, */*");
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(RequestTimeout);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw TimeoutError(ex);
        }
        catch (HttpRequestException ex)
        {
            throw new CatalogException("network", "Не удалось скачать файл мода: " + ex.Message, ex);
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
            {
                try { File.Delete(part); } catch { }
                throw new CatalogException("network", "Сервер отклонил продолжение загрузки.");
            }
            if (!resp.IsSuccessStatusCode) throw StatusError(resp);

            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (!IsZipMediaType(mediaType) && !IsGenericBinaryMediaType(mediaType))
            {
                throw new CatalogException("content_type",
                    $"Сервер вернул не ZIP-файл (Content-Type: {mediaType ?? "не указан"}).");
            }

            var isPartial = resp.StatusCode == HttpStatusCode.PartialContent && existing > 0;
            var offset = isPartial ? existing : 0;
            var contentLength = resp.Content.Headers.ContentLength;
            var total = isPartial
                ? resp.Content.Headers.ContentRange?.Length
                  ?? (contentLength is long partialLength ? offset + partialLength : 0)
                : contentLength ?? 0;

            if (total > MaxDownloadBytes)
            {
                throw new CatalogException("too_large",
                    $"Файл слишком большой: {total} байт (предел {MaxDownloadBytes}).");
            }

            headerCts.CancelAfter(Timeout.Infinite);

            using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bodyCts.CancelAfter(StallTimeout);

            var done = offset;
            progress?.Report((done, total));

            try
            {
                await using (var src = await resp.Content.ReadAsStreamAsync(bodyCts.Token).ConfigureAwait(false))
                await using (var dst = new FileStream(part, isPartial ? FileMode.Append : FileMode.Create,
                                 FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];

                    while (true)
                    {
                        var read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), bodyCts.Token)
                            .ConfigureAwait(false);
                        if (read <= 0) break;

                        done += read;
                        if (done > MaxDownloadBytes)
                        {
                            throw new CatalogException("too_large",
                                $"Файл больше предела {MaxDownloadBytes} байт.");
                        }

                        await dst.WriteAsync(buffer.AsMemory(0, read), bodyCts.Token).ConfigureAwait(false);
                        bodyCts.CancelAfter(StallTimeout);
                        progress?.Report((done, total));
                    }
                }
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new CatalogException("timeout",
                    $"Загрузка прервана: сервер не передавал данные {StallTimeout.TotalSeconds:0} секунд.", ex);
            }
            catch (HttpRequestException ex)
            {
                throw new CatalogException("network", "Ошибка загрузки файла мода: " + ex.Message, ex);
            }
            catch (IOException ex)
            {
                throw new CatalogException("network", "Ошибка загрузки файла мода: " + ex.Message, ex);
            }

            if (done == 0)
                throw new CatalogException("empty", "Сервер вернул пустой файл.");
            if (total > 0 && done < total)
                throw new CatalogException("network",
                    $"Загрузка оборвалась: получено {done} из {total} байт.");

            using (var check = File.OpenRead(part))
            {
                var header = new byte[2];
                var n = check.Read(header, 0, 2);
                if (n < 2 || header[0] != (byte)'P' || header[1] != (byte)'K')
                    throw new CatalogException("content_type", "Сервер вернул не ZIP-файл.");
            }
        }
    }

    // -------------------------------------------------------------- cache

    public List<CatalogItem> LoadCache()
    {
        var list = Json.Read<List<CatalogItem>>(_paths.CatalogCacheFile);
        if (list == null) return new List<CatalogItem>();

        var result = new List<CatalogItem>();
        foreach (var item in list)
        {
            if (item == null) continue;
            if (item.Tags == null) item.Tags = new List<string>();
            result.Add(item);
        }
        return result;
    }

    public void SaveCache(IEnumerable<CatalogItem> items)
    {
        var list = new List<CatalogItem>();
        foreach (var item in items)
        {
            if (item == null) continue;
            list.Add(item);
        }
        Json.Write(_paths.CatalogCacheFile, list);
    }

    // ------------------------------------------------------------- parsing

    public static List<CatalogItem> ParseList(string json)
    {
        var list = new List<CatalogItem>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        using var doc = ParseDocument(json);
        ParseListInto(doc.RootElement, list);
        return list;
    }

    public static CatalogItem? ParseOne(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = ParseDocument(json);
        var root = Unwrap(doc.RootElement);
        return root.ValueKind == JsonValueKind.Object ? ParseItem(root) : null;
    }

    private static List<CatalogItem> ParsePage(string json, out int total)
    {
        using var doc = ParseDocument(json);
        total = ReadTotal(doc.RootElement);
        var list = new List<CatalogItem>();
        ParseListInto(doc.RootElement, list);
        return list;
    }

    private static void ParseListInto(JsonElement root, List<CatalogItem> list)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in root.EnumerateArray())
            {
                var item = ParseItem(el);
                if (item != null) list.Add(item);
            }
            return;
        }

        if (root.ValueKind != JsonValueKind.Object) return;

        if (TryGet(root, out var items, "items", "mods", "data", "result", "results"))
        {
            if (items.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in items.EnumerateArray())
                {
                    var item = ParseItem(el);
                    if (item != null) list.Add(item);
                }
                return;
            }
            if (items.ValueKind == JsonValueKind.Object)
            {
                ParseListInto(items, list);
                return;
            }
        }

        if (list.Count == 0)
        {
            var single = ParseItem(root);
            if (single != null) list.Add(single);
        }
    }

    private static CatalogItem? ParseItem(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;

        var item = new CatalogItem
        {
            Id = Text(e, "id", "modId", "mod_id", "slug").Trim(),
            Title = Text(e, "title", "name").Trim(),
            Summary = Text(e, "summary", "description", "excerpt").Trim(),
            Version = Text(e, "version", "gameVersion", "game_version").Trim(),
            ModVersion = Text(e, "modVersion", "mod_version", "contentVersion", "content_version").Trim(),
            Author = ParseAuthor(e).Trim(),
            Verified = Bool(e, "verified", "isVerified", "is_verified"),
            External = Bool(e, "external", "isExternal", "is_external"),
            DownloadUrl = RawText(e, "downloadUrl", "download_url", "fileUrl", "file_url").Trim(),
            CoverId = ParseCover(e).Trim(),
            Tags = ParseTags(e),
            Downloads = Int(e, "downloads", "downloadCount", "download_count"),
            Likes = Int(e, "likes", "likeCount", "like_count"),
            UpdatedAt = UnixTime(e, "updatedAt", "updated_at", "updated", "lastUpdated", "last_updated")
        };

        if (item.Id.Length == 0 && item.Title.Length == 0) return null;
        return item;
    }

    private static (CatalogItem? Item, string FileId) ParseDetails(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, "");

        using var doc = ParseDocument(json);
        var root = doc.RootElement;
        var el = Unwrap(root);
        var item = el.ValueKind == JsonValueKind.Object ? ParseItem(el) : null;
        var fileId = RawText(el, "fileId", "file_id", "fileID");
        if (fileId.Length == 0) fileId = RawText(root, "fileId", "file_id", "fileID");
        return (item, fileId.Trim());
    }

    private static JsonElement Unwrap(JsonElement root)
    {
        var current = root;
        for (var i = 0; i < 4 && current.ValueKind == JsonValueKind.Object; i++)
        {
            if (TryGet(current, out _, "id", "modId", "mod_id")) break;
            if (!TryGet(current, out var inner, "item", "mod", "data", "result", "details") ||
                inner.ValueKind != JsonValueKind.Object)
            {
                break;
            }
            current = inner;
        }
        return current;
    }

    private static JsonDocument ParseDocument(string json)
    {
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            throw new CatalogException("parse", "Некорректный JSON каталога: " + ex.Message, ex);
        }
    }

    private static bool TryGet(JsonElement e, out JsonElement value, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        foreach (var name in names)
        {
            if (e.TryGetProperty(name, out value)) return true;
        }

        foreach (var prop in e.EnumerateObject())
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

    private static string Text(JsonElement e, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object || !TryGet(e, out var value, names)) return "";
        return ValueText(value);
    }

    private static string ValueText(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return FixText(value.GetString() ?? "");
            case JsonValueKind.Number:
                return value.GetRawText();
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            case JsonValueKind.Object:
                return Text(value, "name", "title", "displayName", "display_name", "value");
            case JsonValueKind.Array:
                foreach (var el in value.EnumerateArray())
                {
                    var s = ValueText(el);
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
                return "";
            default:
                return "";
        }
    }

    private static string RawText(JsonElement e, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object || !TryGet(e, out var value, names)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        };
    }

    private static string ParseAuthor(JsonElement e)
    {
        if (!TryGet(e, out var author, "author", "authors", "authorName", "author_name")) return "";

        if (author.ValueKind == JsonValueKind.Object)
            return Text(author, "name", "displayName", "display_name", "username", "login");

        if (author.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in author.EnumerateArray())
            {
                var name = el.ValueKind == JsonValueKind.Object
                    ? Text(el, "name", "displayName", "display_name", "username", "login")
                    : ValueText(el);
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            return "";
        }

        return ValueText(author);
    }

    private static string ParseCover(JsonElement e)
    {
        if (!TryGet(e, out var cover, "cover", "coverId", "cover_id", "coverUrl", "cover_url", "image"))
            return "";

        if (cover.ValueKind == JsonValueKind.Object)
            return Text(cover, "id", "url", "name", "fileId", "file_id");

        return ValueText(cover);
    }

    private static List<string> ParseTags(JsonElement e)
    {
        var tags = new List<string>();
        if (!TryGet(e, out var el, "tags", "categories")) return tags;

        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var tag in el.EnumerateArray())
            {
                var text = tag.ValueKind switch
                {
                    JsonValueKind.String => FixText(tag.GetString() ?? ""),
                    JsonValueKind.Object => Text(tag, "name", "title", "slug", "id"),
                    JsonValueKind.Number => tag.GetRawText(),
                    _ => ""
                };
                text = text.Trim();
                if (text.Length == 0) continue;
                var exists = false;
                foreach (var known in tags)
                {
                    if (string.Equals(known, text, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists) tags.Add(text);
            }
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            foreach (var part in (el.GetString() ?? "").Split(','))
            {
                var text = FixText(part.Trim());
                if (text.Length > 0) tags.Add(text);
            }
        }

        return tags;
    }

    private static bool Bool(JsonElement e, params string[] names)
    {
        if (!TryGet(e, out var value, names)) return false;

        switch (value.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                return value.TryGetInt64(out var n) && n != 0;
            case JsonValueKind.String:
                var s = (value.GetString() ?? "").Trim();
                return s.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                       s.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                       s.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                       s == "1";
            case JsonValueKind.Object:
                return Bool(value, "value", "enabled");
            default:
                return false;
        }
    }

    private static int Int(JsonElement e, params string[] names)
    {
        var n = Long(e, names);
        if (n > int.MaxValue) return int.MaxValue;
        if (n < int.MinValue) return int.MinValue;
        return (int)n;
    }

    private static long Long(JsonElement e, params string[] names)
    {
        if (!TryGet(e, out var value, names)) return 0;

        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var l)) return l;
                if (value.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) return (long)d;
                return 0;
            case JsonValueKind.String:
                var s = (value.GetString() ?? "").Trim();
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    return parsed;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dd) &&
                    !double.IsNaN(dd) && !double.IsInfinity(dd))
                {
                    return (long)dd;
                }
                return 0;
            default:
                return 0;
        }
    }

    private static long UnixTime(JsonElement e, params string[] names)
    {
        if (!TryGet(e, out var value, names)) return 0;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n))
            return NormalizeEpoch(n);

        if (value.ValueKind == JsonValueKind.String)
        {
            var s = (value.GetString() ?? "").Trim();
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return NormalizeEpoch(parsed);

            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            {
                return dto.ToUnixTimeSeconds();
            }

            if (DateTime.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            {
                return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)).ToUnixTimeSeconds();
            }
        }

        return 0;
    }

    private static long NormalizeEpoch(long n)
    {
        if (n <= 0) return 0;
        if (n > 100_000_000_000_000L) return n / 1_000_000L;
        if (n > 100_000_000_000L) return n / 1_000L;
        return n;
    }

    private static int ReadTotal(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return -1;

        if (TryGet(root, out var value, "total", "totalCount", "total_count"))
        {
            long n = ValueLong(value);
            if (n >= 0) return n > int.MaxValue ? int.MaxValue : (int)n;
        }

        if (TryGet(root, out var data, "data") && data.ValueKind == JsonValueKind.Object)
            return ReadTotal(data);

        return -1;
    }

    private static long ValueLong(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n)) return n;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse((value.GetString() ?? "").Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return -1;
    }

    // ------------------------------------------------------ text / encodings

    private static string DecodeText(byte[] bytes, string? charset)
    {
        var offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            offset = 3;

        try
        {
            return Utf8Strict.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            if (!string.IsNullOrWhiteSpace(charset))
            {
                var name = charset.Trim().Trim('"', '\'');
                if (!name.Equals("utf-8", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("utf8", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                        return Encoding.GetEncoding(name).GetString(bytes, offset, bytes.Length - offset);
                    }
                    catch
                    {
                        // неизвестная кодировка — ниже пробуем Windows-1251
                    }
                }
            }
            return Cp1251Loose.GetString(bytes, offset, bytes.Length - offset);
        }
    }

    private static string FixText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        for (var pass = 0; pass < 2; pass++)
        {
            var repaired = TryRepairMojibake(text);
            if (string.IsNullOrEmpty(repaired) || repaired == text) break;
            text = repaired;
        }
        return text;
    }

    private static string? TryRepairMojibake(string text)
    {
        var bestScore = MojibakeScore(text);
        if (bestScore <= 0) return null;

        string? best = null;

        var cp1251 = TryDecodeUtf8(Cp1251, text);
        if (cp1251 != null)
        {
            var score = MojibakeScore(cp1251);
            if (score < bestScore)
            {
                best = cp1251;
                bestScore = score;
            }
        }

        var cp1252 = TryDecodeUtf8(Cp1252, text);
        if (cp1252 != null)
        {
            var score = MojibakeScore(cp1252);
            if (score < bestScore)
            {
                best = cp1252;
                bestScore = score;
            }
        }

        var latin1 = TryLatin1(text);
        if (latin1 != null && MojibakeScore(latin1) < bestScore)
            best = latin1;

        return best;
    }

    private static string? TryDecodeUtf8(Encoding encoding, string text)
    {
        try
        {
            return Utf8Strict.GetString(encoding.GetBytes(text));
        }
        catch
        {
            return null;
        }
    }

    private static string? TryLatin1(string text)
    {
        var bytes = new byte[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] > '\u00FF') return null;
            bytes[i] = (byte)text[i];
        }

        try
        {
            return Utf8Strict.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static int MojibakeScore(string text)
    {
        var score = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\uFFFD')
            {
                score += 10;
                continue;
            }
            if (i + 1 >= text.Length) continue;

            var next = text[i + 1];
            if (c is 'Ð' or 'Ñ' or 'Ã' or 'Â')
            {
                if (IsLatinMojibakeContinuation(next)) score += 2;
            }
            else if (c is 'Р' or 'С')
            {
                if (CyrillicMojibakeChars.IndexOf(next) >= 0) score += 2;
            }
            else if (c == 'в' && next == 'Ђ')
            {
                score += 2;
            }
        }
        return score;
    }

    private static bool IsLatinMojibakeContinuation(char c)
    {
        if (c >= '\u0080' && c <= '\u00BF') return true;
        return c is '\u0152' or '\u0153' or '\u0160' or '\u0161' or '\u0178' or '\u017D' or '\u017E' or
            '\u0192' or '\u02C6' or '\u02DC' or '\u2013' or '\u2014' or '\u2018' or '\u2019' or
            '\u201A' or '\u201C' or '\u201D' or '\u201E' or '\u2020' or '\u2021' or '\u2022' or
            '\u2026' or '\u2030' or '\u2039' or '\u203A' or '\u20AC' or '\u2122';
    }

    private static Encoding CreateEncoding(int codePage)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch
        {
            return Encoding.Latin1;
        }
    }

    private static Encoding CreateLooseEncoding(int codePage)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(codePage);
        }
        catch
        {
            return Encoding.Latin1;
        }
    }

    // ------------------------------------------------------------- HTTP util

    private async Task<string?> GetJsonAsync(string url, CancellationToken ct, bool allowNotFound)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw TimeoutError(ex);
        }
        catch (HttpRequestException ex)
        {
            throw new CatalogException("network", "Не удалось загрузить каталог: " + ex.Message, ex);
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.NotFound && allowNotFound) return null;
            if (!resp.IsSuccessStatusCode) throw StatusError(resp);

            try
            {
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (bytes.Length == 0)
                    throw new CatalogException("empty", "Каталог вернул пустой ответ.");
                return DecodeText(bytes, resp.Content.Headers.ContentType?.CharSet);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw TimeoutError(ex);
            }
            catch (HttpRequestException ex)
            {
                throw new CatalogException("network", "Ошибка чтения ответа каталога: " + ex.Message, ex);
            }
            catch (IOException ex)
            {
                throw new CatalogException("network", "Ошибка чтения ответа каталога: " + ex.Message, ex);
            }
        }
    }

    private static CatalogException TimeoutError(Exception inner) =>
        new("timeout", $"Каталог не ответил за {RequestTimeout.TotalSeconds:0} секунд.", inner);

    private static CatalogException StatusError(HttpResponseMessage resp)
    {
        var code = resp.StatusCode switch
        {
            HttpStatusCode.NotFound => "not_found",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "access_denied",
            HttpStatusCode.TooManyRequests => "rate_limited",
            _ => "http"
        };
        return new CatalogException(code,
            $"Каталог вернул HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
    }

    private static bool IsZipMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return false;
        foreach (var known in ZipMediaTypes)
        {
            if (string.Equals(known, mediaType, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsGenericBinaryMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return true;
        return mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("binary/octet-stream", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/force-download", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/download", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/zip-download", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new CatalogException("invalid_id", "Не указан идентификатор мода.");
        return id.Trim();
    }

    private static bool IsPageFailure(Exception ex, CancellationToken ct)
    {
        if (ex is CatalogException or HttpRequestException or IOException) return true;
        return ex is OperationCanceledException && !ct.IsCancellationRequested;
    }
}
