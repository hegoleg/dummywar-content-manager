using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DWCM.Core;

namespace DWCM.SelfTest;

/// <summary>
/// Offline tests for the GitHub release / update checker.
/// No live network calls are made.
/// </summary>
public static class UpdateTests
{
    private static readonly Version Current = new(1, 3, 1);

    private const string NewerJson = """
        {
          "tag_name": "v1.4.0",
          "name": "DummyWar Content Manager 1.4.0",
          "html_url": "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0",
          "draft": false,
          "prerelease": false
        }
        """;

    private const string SameJson = """
        {
          "tag_name": "v1.3.1",
          "name": "DummyWar Content Manager 1.3.1",
          "html_url": "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.3.1"
        }
        """;

    public static void Run(Action<string, bool, string?> report)
    {
        if (report == null) throw new ArgumentNullException(nameof(report));

        TestNewer(report);
        TestAssets(report);
        TestSame(report);
        TestOlder(report);
        TestVersionTag(report);
        TestMalformedTag(report);
        TestMissingFields(report);
        TestBadJson(report);
        TestHttpFailure(report);
        TestHttpStatus(report);
        TestTimeout(report);
        TestRequest(report);
    }

    private static void TestNewer(Action<string, bool, string?> report)
    {
        RunTest(report, "updates newer release", () =>
        {
            var result = UpdateChecker.ParseLatestRelease(Current, NewerJson);
            Check(result.IsUpdateAvailable, "update was not detected");
            Check(result.Error == null, "unexpected error: " + result.Error);
            Check(result.LatestVersion?.ToString() == "1.4.0.0", "latest=" + result.LatestVersion);
            Check(result.CurrentVersion.ToString() == "1.3.1.0", "current=" + result.CurrentVersion);
            Check(result.ReleaseUrl == "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0",
                "url=" + result.ReleaseUrl);
            Check(result.ReleaseName == "DummyWar Content Manager 1.4.0", "name=" + result.ReleaseName);
        });
    }

    private static void TestAssets(Action<string, bool, string?> report)
    {
        RunTest(report, "updates parse assets", () =>
        {
            const string json = """
                {
                  "tag_name": "v1.4.0",
                  "name": "DummyWar Content Manager 1.4.0",
                  "html_url": "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0",
                  "assets": [
                    {
                      "name": "DummyWarContentManager-1.4.0.zip",
                      "browser_download_url": "https://github.com/hegoleg/dummywar-content-manager/releases/download/v1.4.0/DummyWarContentManager-1.4.0.zip",
                      "digest": "sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                      "size": 12345
                    },
                    {
                      "name": "SHA256SUMS.txt",
                      "browser_download_url": "https://github.com/hegoleg/dummywar-content-manager/releases/download/v1.4.0/SHA256SUMS.txt",
                      "digest": "",
                      "size": "64"
                    }
                  ]
                }
                """;

            var result = UpdateChecker.ParseLatestRelease(Current, json);
            Check(result.IsUpdateAvailable, "update was not detected");
            Check(result.Assets.Count == 2, "expected 2 assets, got " + result.Assets.Count);
            Check(result.Assets[0].Name == "DummyWarContentManager-1.4.0.zip", "name=" + result.Assets[0].Name);
            Check(result.Assets[0].Size == 12345, "size=" + result.Assets[0].Size);
            Check(result.Assets[0].Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase),
                "digest=" + result.Assets[0].Digest);
            Check(result.Assets[1].Size == 64, "string size=" + result.Assets[1].Size);
        });
    }

    private static void TestSame(Action<string, bool, string?> report)
    {
        RunTest(report, "updates same version", () =>
        {
            var result = UpdateChecker.ParseLatestRelease(Current, SameJson);
            Check(!result.IsUpdateAvailable, "same version was treated as an update");
            Check(result.Error == null, "unexpected error: " + result.Error);
            Check(result.LatestVersion?.CompareTo(UpdateChecker.NormalizeVersion(Current)) == 0,
                "latest=" + result.LatestVersion);
        });
    }

    private static void TestOlder(Action<string, bool, string?> report)
    {
        RunTest(report, "updates older release", () =>
        {
            const string json = """
                {
                  "tag_name": "v1.2.9",
                  "html_url": "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.2.9"
                }
                """;
            var result = UpdateChecker.ParseLatestRelease(Current, json);
            Check(!result.IsUpdateAvailable, "older version was treated as an update");
            Check(result.Error == null, "unexpected error: " + result.Error);
        });
    }

    private static void TestVersionTag(Action<string, bool, string?> report)
    {
        RunTest(report, "updates v-prefix and suffixes", () =>
        {
            Check(UpdateChecker.ParseVersionTag("1.3.1")?.ToString() == "1.3.1.0", "plain tag");
            Check(UpdateChecker.ParseVersionTag("v1.3.1")?.ToString() == "1.3.1.0", "lowercase v");
            Check(UpdateChecker.ParseVersionTag("V1.3.1")?.ToString() == "1.3.1.0", "uppercase V");
            Check(UpdateChecker.ParseVersionTag(" v1.4 ")?.ToString() == "1.4.0.0", "short tag");
            Check(UpdateChecker.ParseVersionTag("v1.4.0-beta.1")?.ToString() == "1.4.0.0", "prerelease tag");
            Check(UpdateChecker.ParseVersionTag("v1.4.0+build.5")?.ToString() == "1.4.0.0", "build metadata");

            const string beta = """
                {
                  "tag_name": "v1.4.0-beta.1",
                  "html_url": "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0-beta.1"
                }
                """;
            var result = UpdateChecker.ParseLatestRelease(Current, beta);
            Check(result.IsUpdateAvailable, "prerelease suffix blocked comparison");
            Check(result.LatestVersion?.ToString() == "1.4.0.0", "latest=" + result.LatestVersion);

            const string sameWithV = """
                {
                  "tag_name": "v1.3.1+build",
                  "html_url": "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.3.1"
                }
                """;
            Check(!UpdateChecker.ParseLatestRelease(Current, sameWithV).IsUpdateAvailable,
                "no-op tag suffix was treated as an update");
        });
    }

    private static void TestMalformedTag(Action<string, bool, string?> report)
    {
        RunTest(report, "updates malformed tag", () =>
        {
            Check(UpdateChecker.ParseVersionTag(null) == null, "null tag parsed");
            Check(UpdateChecker.ParseVersionTag("") == null, "empty tag parsed");
            Check(UpdateChecker.ParseVersionTag("v") == null, "bare v parsed");
            Check(UpdateChecker.ParseVersionTag("release-1.4.0") == null, "non-version tag parsed");
            Check(UpdateChecker.ParseVersionTag("1.x.0") == null, "invalid number parsed");

            const string json = """
                {
                  "tag_name": "banana",
                  "html_url": "https://github.com/hegoleg/dummywar-content-manager/releases/tag/banana"
                }
                """;
            var result = UpdateChecker.ParseLatestRelease(Current, json);
            Check(!result.IsUpdateAvailable, "malformed tag produced an update");
            Check(result.Error != null && result.Error.Length > 0, "malformed tag did not produce an error");
            Check(result.LatestVersion == null, "malformed tag produced a version");
        });
    }

    private static void TestMissingFields(Action<string, bool, string?> report)
    {
        RunTest(report, "updates missing fields", () =>
        {
            var withoutTag = UpdateChecker.ParseLatestRelease(Current,
                "{\"html_url\":\"https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0\"}");
            Check(!withoutTag.IsUpdateAvailable, "missing tag_name produced an update");
            Check(withoutTag.Error != null && withoutTag.Error.Length > 0, "missing tag_name did not produce an error");

            var emptyTag = UpdateChecker.ParseLatestRelease(Current, "{\"tag_name\":\"\"}");
            Check(!emptyTag.IsUpdateAvailable, "empty tag_name produced an update");
            Check(emptyTag.Error != null && emptyTag.Error.Length > 0, "empty tag_name did not produce an error");

            var withoutUrl = UpdateChecker.ParseLatestRelease(Current, "{\"tag_name\":\"v1.4.0\"}");
            Check(!withoutUrl.IsUpdateAvailable, "missing html_url produced an update");
            Check(withoutUrl.Error != null && withoutUrl.Error.Length > 0, "missing html_url did not produce an error");

            var badUrl = UpdateChecker.ParseLatestRelease(Current,
                "{\"tag_name\":\"v1.4.0\",\"html_url\":\"javascript:alert(1)\"}");
            Check(!badUrl.IsUpdateAvailable, "non-HTTP html_url produced an update");
            Check(badUrl.Error != null && badUrl.Error.Length > 0, "non-HTTP html_url did not produce an error");
        });
    }

    private static void TestBadJson(Action<string, bool, string?> report)
    {
        RunTest(report, "updates invalid JSON", () =>
        {
            var broken = UpdateChecker.ParseLatestRelease(Current, "{ broken");
            Check(!broken.IsUpdateAvailable, "invalid JSON produced an update");
            Check(broken.Error != null && broken.Error.Length > 0, "invalid JSON did not produce an error");

            var empty = UpdateChecker.ParseLatestRelease(Current, "");
            Check(!empty.IsUpdateAvailable, "empty JSON produced an update");
            Check(empty.Error != null && empty.Error.Length > 0, "empty JSON did not produce an error");

            var array = UpdateChecker.ParseLatestRelease(Current, "[]");
            Check(!array.IsUpdateAvailable, "JSON array produced an update");
            Check(array.Error != null && array.Error.Length > 0, "JSON array did not produce an error");
        });
    }

    private static void TestHttpFailure(Action<string, bool, string?> report)
    {
        RunTest(report, "updates HTTP failure", () =>
        {
            using var http = new HttpClient(new StubHandler(_ =>
                throw new HttpRequestException("offline")))
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            var checker = new UpdateChecker(http);
            var result = checker.CheckAsync(Current).GetAwaiter().GetResult();
            Check(!result.IsUpdateAvailable, "network failure produced an update");
            Check(result.Error != null && result.Error.Length > 0, "network failure did not produce an error");
        });
    }

    private static void TestHttpStatus(Action<string, bool, string?> report)
    {
        RunTest(report, "updates HTTP error status", () =>
        {
            using var http = new HttpClient(new StubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.Forbidden)))
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            var checker = new UpdateChecker(http);
            var result = checker.CheckAsync(Current).GetAwaiter().GetResult();
            Check(!result.IsUpdateAvailable, "HTTP 403 produced an update");
            Check(result.Error != null && result.Error.Length > 0, "HTTP 403 did not produce an error");
        });
    }

    private static void TestTimeout(Action<string, bool, string?> report)
    {
        RunTest(report, "updates timeout", () =>
        {
            using var http = new HttpClient(new HangingHandler())
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            var checker = new UpdateChecker(http, TimeSpan.FromMilliseconds(100));
            var result = checker.CheckAsync(Current).GetAwaiter().GetResult();
            Check(!result.IsUpdateAvailable, "timeout produced an update");
            Check(result.Error != null && result.Error.Contains("не ответил"), "timeout error=" + result.Error);
        });
    }

    private static void TestRequest(Action<string, bool, string?> report)
    {
        RunTest(report, "updates request headers", () =>
        {
            var handler = new StubHandler(_ => Json(NewerJson));
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var checker = new UpdateChecker(http);

            var result = checker.CheckAsync(Current).GetAwaiter().GetResult();
            Check(result.IsUpdateAvailable, "update was not detected");
            Check(handler.Uris.Count == 1, "expected one request, got " + handler.Uris.Count);
            Check(handler.Uris[0] == UpdateChecker.ReleasesApi, "url=" + handler.Uris[0]);
            Check(handler.UserAgents.Count == 1 && handler.UserAgents[0] == "DummyWarContentManager/1.3.1",
                "user-agent=" + string.Join(",", handler.UserAgents));
            Check(handler.Accepts.Any(a => a.Contains("application/vnd.github+json", StringComparison.OrdinalIgnoreCase)),
                "missing GitHub Accept header");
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
            report(name, false, ex.GetType().Name + ": " + ex.Message);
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

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public List<string> UserAgents { get; } = new();
        public List<string> Accepts { get; } = new();
        public List<string> Uris { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Uris.Add(request.RequestUri?.ToString() ?? "");
            UserAgents.Add(request.Headers.TryGetValues("User-Agent", out var values)
                ? string.Join(" ", values)
                : "");
            Accepts.Add(request.Headers.TryGetValues("Accept", out var accept)
                ? string.Join(" ", accept)
                : "");

            return Task.FromResult(_handler(request));
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
