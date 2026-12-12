using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using DWCM.Core;

namespace DWCM.SelfTest;

/// <summary>
/// Offline smoke tests for the DummyWar community catalogue client.
/// Run via CatalogTests.Run((name, ok, detail) => ...).
/// No live network calls are made.
/// </summary>
public static class CatalogTests
{
    private const string ExternalDetailsJson = """
        {
          "id": "ext-mod",
          "title": "External Mod",
          "summary": "Hosted elsewhere",
          "version": "0.0.6",
          "modVersion": "2.0.0",
          "verified": false,
          "external": true,
          "downloadUrl": "https://example.invalid/external-mod",
          "fileId": null,
          "author": { "name": "External Author" }
        }
        """;

    private const string ZipDetailsJson = """
        {
          "id": "zip-mod",
          "title": "Zip Mod",
          "summary": "A normal catalogue file",
          "version": "0.0.6",
          "modVersion": "1.0.0",
          "verified": true,
          "external": false,
          "downloadUrl": "https://www.dummywar.dev/community-download/zip-mod",
          "fileId": "file-42",
          "author": { "name": "Zip Author" }
        }
        """;

    public static void Run(Action<string, bool, string?> report)
    {
        if (report == null) throw new ArgumentNullException(nameof(report));

        var root = Path.Combine(Path.GetTempPath(), "dwcm-catalog-" + Guid.NewGuid().ToString("N"));
        try
        {
            TestParseList(report);
            TestParseOne(report);
            TestExternal(report);
            TestMojibake(report);
            TestSparse(report);
            TestCache(report, root);
            TestFetchAll(report, root);
            TestDownloadExternal(report, root);
            TestDownloadZip(report, root);
            TestDownloadContentType(report, root);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void TestParseList(Action<string, bool, string?> report)
    {
        const string json = """
            {
              "items": [
                {
                  "id": "modern-mod",
                  "title": "Modern Mod",
                  "summary": "A 0.0.6 mod",
                  "version": "0.0.6",
                  "modVersion": "1.2.3",
                  "verified": true,
                  "external": false,
                  "cover": "cover-1",
                  "tags": ["gameplay", "qol"],
                  "downloads": 1234,
                  "likes": 56,
                  "updatedAt": 1700000000,
                  "author": { "name": "Author One" }
                },
                {
                  "id": "legacy-mod",
                  "title": "Legacy Mod",
                  "summary": "A 0.0.5 mod",
                  "version": "0.0.5",
                  "modVersion": "0.9",
                  "verified": false,
                  "external": true,
                  "cover": null,
                  "tags": ["legacy"],
                  "downloads": "42",
                  "likes": "7",
                  "updatedAt": "2023-11-14T22:13:20Z",
                  "author": "Author Two"
                }
              ],
              "total": 2,
              "offset": 0
            }
            """;

        RunTest(report, "catalog ParseList", () =>
        {
            var list = CatalogClient.ParseList(json);
            Check(list.Count == 2, "expected 2 items, got " + list.Count);

            var first = list[0];
            Check(first.Id == "modern-mod", "id=" + first.Id);
            Check(first.Title == "Modern Mod", "title=" + first.Title);
            Check(first.Summary == "A 0.0.6 mod", "summary=" + first.Summary);
            Check(first.Version == "0.0.6", "version=" + first.Version);
            Check(first.ModVersion == "1.2.3", "modVersion=" + first.ModVersion);
            Check(first.Author == "Author One", "author=" + first.Author);
            Check(first.Verified, "verified was false");
            Check(!first.External, "first item must not be external");
            Check(first.CoverId == "cover-1", "cover=" + first.CoverId);
            Check(first.Tags.SequenceEqual(new[] { "gameplay", "qol" }), "tags=" + string.Join(",", first.Tags));
            Check(first.Downloads == 1234, "downloads=" + first.Downloads);
            Check(first.Likes == 56, "likes=" + first.Likes);
            Check(first.UpdatedAt == 1700000000L, "updatedAt=" + first.UpdatedAt);
            Check(first.Category == "0.0.6", "category=" + first.Category);

            var second = list[1];
            Check(second.Id == "legacy-mod", "id=" + second.Id);
            Check(second.External, "legacy item must be external");
            Check(second.Author == "Author Two", "author=" + second.Author);
            Check(second.Downloads == 42, "string downloads=" + second.Downloads);
            Check(second.Likes == 7, "string likes=" + second.Likes);
            Check(second.UpdatedAt == 1700000000L, "iso updatedAt=" + second.UpdatedAt);
            Check(second.Category == "0.0.5", "category=" + second.Category);

            var empty = CatalogClient.ParseList("[]");
            Check(empty.Count == 0, "empty array produced items");
        });
    }

    private static void TestParseOne(Action<string, bool, string?> report)
    {
        const string json = """
            {
              "id": "modern-mod",
              "title": "Modern Mod",
              "summary": "A 0.0.6 mod",
              "version": "0.0.6",
              "modVersion": "1.2.3",
              "verified": true,
              "external": false,
              "cover": "cover-1",
              "tags": ["gameplay"],
              "downloads": 10,
              "likes": 2,
              "updatedAt": 1700000000000,
              "author": { "name": "Author One" },
              "downloadUrl": "https://example.invalid/mod.zip",
              "dependencies": ["core"],
              "body": "Full description",
              "fileId": "file-1"
            }
            """;

        RunTest(report, "catalog ParseOne", () =>
        {
            var item = CatalogClient.ParseOne(json);
            Check(item != null, "item was null");
            Check(item!.Id == "modern-mod", "id=" + item.Id);
            Check(item.Title == "Modern Mod", "title=" + item.Title);
            Check(item.Author == "Author One", "author=" + item.Author);
            Check(item.DownloadUrl == "https://example.invalid/mod.zip", "downloadUrl=" + item.DownloadUrl);
            Check(item.Verified, "verified was false");
            Check(item.UpdatedAt == 1700000000L, "ms updatedAt=" + item.UpdatedAt);
            Check(item.Category == "0.0.6", "category=" + item.Category);

            var wrapped = CatalogClient.ParseOne("{\"item\":" + json + "}");
            Check(wrapped != null && wrapped.Id == "modern-mod", "wrapped item was not parsed");
            Check(CatalogClient.ParseOne("null") == null, "JSON null must produce null");

            var parseFailed = false;
            try { CatalogClient.ParseOne("{ broken"); }
            catch (CatalogException ex) when (ex.Code == "parse") { parseFailed = true; }
            Check(parseFailed, "invalid JSON did not throw CatalogException(parse)");
        });
    }

    private static void TestExternal(Action<string, bool, string?> report)
    {
        RunTest(report, "catalog external detection", () =>
        {
            var item = CatalogClient.ParseOne(ExternalDetailsJson);
            Check(item != null, "item was null");
            Check(item!.External, "external=true was not detected");
            Check(string.IsNullOrEmpty(item.DownloadUrl) == false, "downloadUrl should be kept for display");
            Check(item.Author == "External Author", "author=" + item.Author);

            var stringFlag = CatalogClient.ParseOne(
                "{\"id\":\"ext2\",\"title\":\"Ext 2\",\"external\":\"true\",\"verified\":\"1\"}");
            Check(stringFlag != null && stringFlag.External, "string external=true was not detected");
            Check(stringFlag!.Verified, "string verified=1 was not detected");
        });
    }

    private static void TestMojibake(Action<string, bool, string?> report)
    {
        RunTest(report, "catalog mojibake repair", () =>
        {
            // "Привет" in UTF-8, interpreted as Windows-1251.
            const string mojibake =
                "\u0420\u045F\u0421\u0402\u0420\u0451\u0420\u0406\u0420\u00B5\u0421\u201A";
            var item = CatalogClient.ParseOne("{\"id\":\"mojibake\",\"title\":\"" + mojibake + "\"}");
            Check(item != null, "item was null");
            Check(item!.Title == "Привет", "title=" + item.Title);
        });
    }

    private static void TestSparse(Action<string, bool, string?> report)
    {
        RunTest(report, "catalog missing fields", () =>
        {
            var item = CatalogClient.ParseOne("{\"id\":\"sparse\",\"title\":\"Sparse\"}");
            Check(item != null, "item was null");
            Check(item!.Author == "", "author should be empty");
            Check(item.Tags != null && item.Tags.Count == 0, "tags should be empty");
            Check(item.Summary == "", "summary should be empty");
            Check(item.Version == "", "version should be empty");
            Check(!item.Verified && !item.External, "flags should default to false");
            Check(item.Downloads == 0 && item.Likes == 0, "counters should default to zero");
            Check(item.Category == "0.0.5", "empty version should use 0.0.5 category");
        });
    }

    private static void TestCache(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "catalog cache save/load", () =>
        {
            var paths = new AppPaths(Path.Combine(root, "cache-test"));
            using var http = new HttpClient(new StubHandler(_ =>
                throw new InvalidOperationException("network must not be used")));
            var client = new CatalogClient(paths, http);

            Check(client.LoadCache().Count == 0, "fresh cache should be empty");

            var items = new List<CatalogItem>
            {
                new()
                {
                    Id = "cache-1",
                    Title = "Cached Mod",
                    Summary = "summary",
                    Version = "0.0.6",
                    ModVersion = "1.0.0",
                    Author = "Cache Author",
                    Verified = true,
                    Tags = new List<string> { "one", "two" },
                    Downloads = 99,
                    UpdatedAt = 1700000000
                }
            };
            client.SaveCache(items);

            Check(File.Exists(paths.CatalogCacheFile), "cache file was not created");
            var loaded = client.LoadCache();
            Check(loaded.Count == 1, "expected 1 cached item, got " + loaded.Count);
            Check(loaded[0].Id == "cache-1", "id=" + loaded[0].Id);
            Check(loaded[0].Title == "Cached Mod", "title=" + loaded[0].Title);
            Check(loaded[0].Author == "Cache Author", "author=" + loaded[0].Author);
            Check(loaded[0].Verified, "verified was lost");
            Check(loaded[0].Tags.SequenceEqual(new[] { "one", "two" }), "tags were lost");
            Check(loaded[0].UpdatedAt == 1700000000L, "updatedAt was lost");
        });
    }

    private static void TestFetchAll(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "catalog FetchAll + cache", () =>
        {
            const string page = """
                {
                  "items": [
                    { "id": "a", "title": "A", "version": "0.0.6", "author": { "name": "N" } },
                    { "id": "b", "title": "B", "version": "0.0.5", "author": { "name": "N" } }
                  ],
                  "total": 2,
                  "offset": 0
                }
                """;

            var handler = new StubHandler(req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (path != "/api/community/mods")
                    throw new InvalidOperationException("unexpected path: " + path);
                return Json(page);
            });

            var paths = new AppPaths(Path.Combine(root, "fetch-test"));
            using var http = new HttpClient(handler);
            var client = new CatalogClient(paths, http);
            var progress = new SyncProgress<string>();

            var items = client.FetchAllAsync(progress).GetAwaiter().GetResult();
            Check(items.Count == 2, "expected 2 items, got " + items.Count);
            Check(items[0].Id == "a" && items[1].Id == "b", "unexpected ids");
            Check(File.Exists(paths.CatalogCacheFile), "FetchAll did not save cache");
            Check(client.LoadCache().Count == 2, "cache contains a different item count");
            Check(handler.UserAgents.Count == 1, "expected one page request");
            Check(handler.UserAgents.All(ua => ua == CatalogClient.UserAgent), "wrong User-Agent");
            Check(progress.Values.Count > 0, "no progress was reported");
        });
    }

    private static void TestDownloadExternal(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "catalog download rejects external", () =>
        {
            var downloadHit = false;
            var handler = new StubHandler(req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (path == "/api/community/mods/ext-mod") return Json(ExternalDetailsJson);
                downloadHit = true;
                return Zip(BuildZip());
            });

            var paths = new AppPaths(Path.Combine(root, "external-test"));
            using var http = new HttpClient(handler);
            var client = new CatalogClient(paths, http);
            var dest = Path.Combine(root, "external-test", "downloads", "ext-mod.zip");

            CatalogException? error = null;
            try { client.DownloadAsync("ext-mod", dest).GetAwaiter().GetResult(); }
            catch (CatalogException ex) { error = ex; }

            Check(error != null, "DownloadAsync did not throw CatalogException");
            Check(error!.Code == "external", "unexpected code: " + error.Code);
            Check(!downloadHit, "download endpoint must not be called for an external mod");
            Check(!File.Exists(dest), "destination file must not exist");
            Check(!File.Exists(dest + ".part"), "part file must not exist");
        });
    }

    private static void TestDownloadZip(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "catalog download writes zip atomically", () =>
        {
            var zip = BuildZip();
            var handler = new StubHandler(req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                return path switch
                {
                    "/api/community/mods/zip-mod" => Json(ZipDetailsJson),
                    "/community-download/zip-mod" => Zip(zip),
                    _ => throw new InvalidOperationException("unexpected path: " + path)
                };
            });

            var paths = new AppPaths(Path.Combine(root, "zip-test"));
            using var http = new HttpClient(handler);
            var client = new CatalogClient(paths, http);
            var dest = Path.Combine(root, "zip-test", "downloads", "zip-mod.zip");
            var progress = new SyncProgress<(long done, long total)>();

            var returned = client.DownloadAsync("zip-mod", dest, progress).GetAwaiter().GetResult();

            Check(returned == Path.GetFullPath(dest), "unexpected return path: " + returned);
            Check(File.Exists(dest), "destination file was not created");
            Check(File.ReadAllBytes(dest).SequenceEqual(zip), "downloaded bytes differ");
            Check(!File.Exists(dest + ".part"), "part file was not moved");
            Check(handler.UserAgents.Count == 2, "expected details + download requests");
            Check(handler.UserAgents.All(ua => ua == CatalogClient.UserAgent), "wrong User-Agent");
            Check(progress.Values.Count > 0, "no download progress was reported");
            Check(progress.Values[^1].done == zip.Length, "final progress size is wrong");
        });
    }

    private static void TestDownloadContentType(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "catalog download rejects non-zip", () =>
        {
            var handler = new StubHandler(req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (path == "/api/community/mods/zip-mod") return Json(ZipDetailsJson);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>not a zip</html>", Encoding.UTF8, "text/html")
                };
            });

            var paths = new AppPaths(Path.Combine(root, "mime-test"));
            using var http = new HttpClient(handler);
            var client = new CatalogClient(paths, http);
            var dest = Path.Combine(root, "mime-test", "downloads", "zip-mod.zip");

            CatalogException? error = null;
            try { client.DownloadAsync("zip-mod", dest).GetAwaiter().GetResult(); }
            catch (CatalogException ex) { error = ex; }

            Check(error != null, "DownloadAsync did not throw CatalogException");
            Check(error!.Code == "content_type", "unexpected code: " + error.Code);
            Check(!File.Exists(dest), "destination file must not exist");
            Check(!File.Exists(dest + ".part"), "part file must not exist");
        });
    }

    // ------------------------------------------------------------ helpers

    private static void RunTest(Action<string, bool, string?> report, string name, Action test)
    {
        try
        {
            test();
            report(name, true, null);
        }
        catch (Exception ex)
        {
            var detail = ex is CatalogException ce
                ? ce.Code + ": " + ce.Message
                : ex.GetType().Name + ": " + ex.Message;
            report(name, false, detail);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static HttpResponseMessage Json(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage Zip(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Headers.ContentLength = bytes.Length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static byte[] BuildZip()
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("readme.txt");
            using var stream = entry.Open();
            var text = Encoding.UTF8.GetBytes("dummywar catalogue self-test");
            stream.Write(text, 0, text.Length);
        }
        return ms.ToArray();
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public List<string> UserAgents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var userAgent = request.Headers.TryGetValues("User-Agent", out var values)
                ? string.Join(" ", values)
                : "";
            UserAgents.Add(userAgent);

            return Task.FromResult(_handler(request));
        }
    }

    private sealed class SyncProgress<T> : IProgress<T>
    {
        public List<T> Values { get; } = new();

        public void Report(T value) => Values.Add(value);
    }
}
