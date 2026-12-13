using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DWCM.Core;

namespace DWCM.SelfTest;

/// <summary>
/// Offline tests for update asset selection, verified download, safe extraction
/// and generated self-update helper. The real helper is never executed.
/// </summary>
public static class UpdateInstallTests
{
    private const string BaseUrl =
        "https://github.com/hegoleg/dummywar-content-manager/releases/download/v1.4.0/";

    private static readonly Version Current = new(1, 3, 1, 0);
    private static readonly Version Latest = new(1, 4, 0, 0);

    public static void Run(Action<string, bool, string?> report)
    {
        if (report == null) throw new ArgumentNullException(nameof(report));

        var root = Path.Combine(Path.GetTempPath(), "dwcm-update-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            TestBuildMarker(report, root);
            TestAssetSelection(report);
            TestUrlValidation(report);
            TestHashes(report, root);
            TestExtractValidation(report, root);
            TestZipSlip(report, root);
            TestInstallWritable(report, root);
            TestPrepareWithDigest(report, root);
            TestPrepareWithChecksums(report, root);
            TestPrepareWrongHash(report, root);
            TestPrepareUnexpectedUrl(report, root);
            TestPrepareMissingHash(report, root);
            TestHelperScript(report, root);
            TestStartupError(report, root);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ------------------------------------------------------------ build marker

    private static void TestBuildMarker(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates build marker", () =>
        {
            var dir = Path.Combine(root, "marker");
            Directory.CreateDirectory(dir);

            File.WriteAllText(Path.Combine(dir, UpdateBuildInfo.MarkerFileName), "self-contained\n");
            Check(UpdateBuildInfo.Detect(dir, 1) == UpdateBuildVariant.SelfContained,
                "marker self-contained was ignored");

            File.WriteAllText(Path.Combine(dir, UpdateBuildInfo.MarkerFileName), "framework-dependent\n");
            Check(UpdateBuildInfo.Detect(dir, 100L * 1024 * 1024) == UpdateBuildVariant.FrameworkDependent,
                "marker framework-dependent was ignored");

            File.WriteAllText(Path.Combine(dir, UpdateBuildInfo.MarkerFileName), "unknown-build\n");
            Check(UpdateBuildInfo.Detect(dir, 100L * 1024 * 1024) == UpdateBuildVariant.SelfContained,
                "invalid marker did not fall back to size");

            File.Delete(Path.Combine(dir, UpdateBuildInfo.MarkerFileName));
            Check(UpdateBuildInfo.Detect(dir, 1L * 1024 * 1024) == UpdateBuildVariant.FrameworkDependent,
                "small exe fallback is wrong");
            Check(UpdateBuildInfo.Detect(dir, 100L * 1024 * 1024) == UpdateBuildVariant.SelfContained,
                "large exe fallback is wrong");
        });
    }

    // --------------------------------------------------------- asset selection

    private static void TestAssetSelection(Action<string, bool, string?> report)
    {
        RunTest(report, "updates asset selection", () =>
        {
            var frameworkName = "DummyWarContentManager-1.4.0.zip";
            var selfName = "DummyWarContentManager-1.4.0-selfcontained.zip";
            var framework = Asset(frameworkName, BaseUrl + frameworkName, 1000);
            var self = Asset(selfName, BaseUrl + selfName, 2000);

            var check = CheckWithAssets(new List<UpdateReleaseAsset> { self, framework });
            var f = UpdateAssetSelector.Select(check, UpdateBuildVariant.FrameworkDependent);
            Check(f.IsSuccess, "framework selection failed: " + f.Error);
            Check(f.Asset!.Name == frameworkName, "framework asset=" + f.Asset.Name);

            var s = UpdateAssetSelector.Select(check, UpdateBuildVariant.SelfContained);
            Check(s.IsSuccess, "self-contained selection failed: " + s.Error);
            Check(s.Asset!.Name == selfName, "self-contained asset=" + s.Asset.Name);

            var missing = UpdateAssetSelector.Select(CheckWithAssets(new List<UpdateReleaseAsset> { framework }),
                UpdateBuildVariant.SelfContained);
            Check(!missing.IsSuccess, "missing self-contained asset was accepted");
            Check(missing.Error!.Contains(selfName, StringComparison.Ordinal), "unexpected error: " + missing.Error);

            var revisionCheck = new UpdateCheckResult
            {
                CurrentVersion = Current,
                LatestVersion = new Version(1, 4, 0, 1),
                ReleaseUrl = "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0.1",
                IsUpdateAvailable = true,
                Assets = new List<UpdateReleaseAsset>
                {
                    Asset("DummyWarContentManager-1.4.0.1.zip",
                        BaseUrl + "DummyWarContentManager-1.4.0.1.zip", 10)
                }
            };
            var revision = UpdateAssetSelector.Select(revisionCheck, UpdateBuildVariant.FrameworkDependent);
            Check(revision.IsSuccess, "four-part version asset was not selected: " + revision.Error);
            Check(UpdateAssetSelector.FormatVersion(revisionCheck.LatestVersion!) == "1.4.0.1",
                "four-part version formatting is wrong");
        });
    }

    private static void TestUrlValidation(Action<string, bool, string?> report)
    {
        RunTest(report, "updates URL allowlist", () =>
        {
            Check(UpdateAssetSelector.IsAllowedAssetUrl(BaseUrl + "DummyWarContentManager-1.4.0.zip"),
                "valid asset URL rejected");
            Check(!UpdateAssetSelector.IsAllowedAssetUrl("http://github.com/hegoleg/dummywar-content-manager/releases/download/v1.4.0/a.zip"),
                "http asset URL accepted");
            Check(!UpdateAssetSelector.IsAllowedAssetUrl("https://evil.example/hegoleg/dummywar-content-manager/releases/download/a.zip"),
                "foreign host accepted");
            Check(!UpdateAssetSelector.IsAllowedAssetUrl("https://github.com/other/dummywar-content-manager/releases/download/a.zip"),
                "foreign repo accepted");
            Check(!UpdateAssetSelector.IsAllowedAssetUrl(BaseUrl + "a.zip?download=1"),
                "query string accepted");
            Check(!UpdateAssetSelector.IsAllowedAssetUrl(BaseUrl + "a.zip#fragment"),
                "fragment accepted");

            Check(UpdateAssetSelector.IsAllowedReleasePageUrl(
                "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0"),
                "valid release page rejected");
            Check(!UpdateAssetSelector.IsAllowedReleasePageUrl("https://evil.example/releases/tag/v1.4.0"),
                "foreign release page accepted");
        });
    }

    // ----------------------------------------------------------------- hashes

    private static void TestHashes(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates SHA-256 parsing", () =>
        {
            const string helloHash = "2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824";
            Check(UpdateHashes.NormalizeSha256("sha256:" + helloHash.ToLowerInvariant()) == helloHash,
                "sha256: prefix was not normalized");
            Check(UpdateHashes.NormalizeSha256("SHA256:" + helloHash) == helloHash,
                "uppercase prefix was not accepted");
            Check(UpdateHashes.NormalizeSha256("abc") == null, "short hash accepted");
            Check(UpdateHashes.NormalizeSha256(new string('Z', 64)) == null, "non-hex hash accepted");
            Check(UpdateHashes.NormalizeSha256(null) == null, "null hash accepted");

            var file = Path.Combine(root, "hello.txt");
            File.WriteAllText(file, "hello", new UTF8Encoding(false));
            Check(UpdateHashes.ComputeFileSha256(file) == helloHash, "file hash mismatch");
            UpdateHashes.VerifyFile(file, helloHash);
            Check(ThrowsUpdate("hash", () => UpdateHashes.VerifyFile(file, new string('0', 64))),
                "wrong file hash was accepted");

            const string otherHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
            var checksums = helloHash + "  DummyWarContentManager-1.4.0.zip\n" +
                            otherHash + " *folder/other.zip\n";
            Check(UpdateHashes.FindChecksum(checksums, "DummyWarContentManager-1.4.0.zip") == helloHash,
                "checksum without path was not parsed");
            Check(UpdateHashes.FindChecksum(checksums, "other.zip") == otherHash,
                "checksum with path/asterisk was not parsed");
            Check(UpdateHashes.FindChecksum(checksums, "missing.zip") == null,
                "missing checksum was found");
            Check(UpdateHashes.FindChecksum("# comment\nbroken\n", "missing.zip") == null,
                "malformed checksums produced a hash");
        });
    }

    // -------------------------------------------------------- extraction/zip

    private static void TestExtractValidation(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates extract and validate", () =>
        {
            var valid = BuildValidZip("framework-dependent");
            var dest = Path.Combine(root, "extract-valid");
            var zip = Path.Combine(root, "valid.zip");
            File.WriteAllBytes(zip, valid);
            UpdateInstaller.ExtractAndValidate(zip, dest, UpdateBuildVariant.FrameworkDependent);
            Check(File.Exists(Path.Combine(dest, UpdateHelper.ExecutableName)), "exe was not extracted");
            Check(Directory.Exists(Path.Combine(dest, "assets")), "assets were not extracted");

            var selfZip = Path.Combine(root, "valid-selfcontained.zip");
            var selfDest = Path.Combine(root, "extract-valid-selfcontained");
            File.WriteAllBytes(selfZip, BuildValidZip("self-contained"));
            UpdateInstaller.ExtractAndValidate(selfZip, selfDest, UpdateBuildVariant.SelfContained);
            Check(File.Exists(Path.Combine(selfDest, UpdateHelper.ExecutableName)),
                "self-contained exe was not extracted");

            var nestedZip = BuildZip(
                ("DummyWarContentManager-1.4.0/" + UpdateHelper.ExecutableName, "fake-exe"),
                ("DummyWarContentManager-1.4.0/assets/DWMP.BepInExShim.dll", "fake-asset"),
                ("DummyWarContentManager-1.4.0/build-variant.txt", "framework-dependent"));
            var nestedPath = Path.Combine(root, "nested.zip");
            var nestedDest = Path.Combine(root, "extract-nested");
            File.WriteAllBytes(nestedPath, nestedZip);
            UpdateInstaller.ExtractAndValidate(nestedPath, nestedDest, UpdateBuildVariant.FrameworkDependent);
            Check(File.Exists(Path.Combine(nestedDest, UpdateHelper.ExecutableName)), "nested root was not stripped");

            var noExe = Path.Combine(root, "no-exe.zip");
            File.WriteAllBytes(noExe, BuildZip(("assets/file.dll", "x")));
            Check(ThrowsUpdate("layout", () =>
                UpdateInstaller.ExtractAndValidate(noExe, Path.Combine(root, "extract-no-exe"),
                    UpdateBuildVariant.FrameworkDependent)), "missing exe was accepted");

            var noAssets = Path.Combine(root, "no-assets.zip");
            File.WriteAllBytes(noAssets, BuildZip((UpdateHelper.ExecutableName, "fake-exe")));
            Check(ThrowsUpdate("layout", () =>
                UpdateInstaller.ExtractAndValidate(noAssets, Path.Combine(root, "extract-no-assets"),
                    UpdateBuildVariant.FrameworkDependent)), "missing assets were accepted");

            var markerMismatch = Path.Combine(root, "marker-mismatch.zip");
            File.WriteAllBytes(markerMismatch, BuildValidZip("self-contained"));
            Check(ThrowsUpdate("variant", () =>
                UpdateInstaller.ExtractAndValidate(markerMismatch, Path.Combine(root, "extract-marker"),
                    UpdateBuildVariant.FrameworkDependent)), "variant mismatch was accepted");
        });
    }

    private static void TestZipSlip(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates zip-slip refused", () =>
        {
            var bytes = BuildZip(
                (UpdateHelper.ExecutableName, "fake-exe"),
                ("assets/file.dll", "x"),
                ("../evil.txt", "evil"));
            var zip = Path.Combine(root, "slip.zip");
            var dest = Path.Combine(root, "slip-dest");
            File.WriteAllBytes(zip, bytes);
            Check(ThrowsUpdate("zip", () =>
                UpdateInstaller.ExtractAndValidate(zip, dest, UpdateBuildVariant.FrameworkDependent)),
                "zip-slip was accepted");
            Check(!File.Exists(Path.Combine(root, "evil.txt")), "zip-slip wrote outside destination");
        });
    }

    // ----------------------------------------------------------- permissions

    private static void TestInstallWritable(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates install permission", () =>
        {
            var install = CreateInstallDir(root, "writable-install");
            UpdateInstaller.EnsureInstallWritable(install);

            var exe = Path.Combine(install, UpdateHelper.ExecutableName);
            File.SetAttributes(exe, FileAttributes.ReadOnly);
            try
            {
                Check(ThrowsUpdate("access_denied", () => UpdateInstaller.EnsureInstallWritable(install)),
                    "read-only exe was accepted");
            }
            finally
            {
                File.SetAttributes(exe, FileAttributes.Normal);
            }

            var empty = Path.Combine(root, "empty-install");
            Directory.CreateDirectory(empty);
            Check(ThrowsUpdate("install", () => UpdateInstaller.EnsureInstallWritable(empty)),
                "missing exe was accepted");
        });
    }

    // ------------------------------------------------------------- prepare

    private static void TestPrepareWithDigest(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates prepare with digest", () =>
        {
            var zip = BuildValidZip("framework-dependent");
            var hash = Sha256(zip);
            var name = "DummyWarContentManager-1.4.0.zip";
            var asset = Asset(name, BaseUrl + name, zip.Length, "sha256:" + hash.ToLowerInvariant());
            var check = CheckWithAssets(new List<UpdateReleaseAsset> { asset });
            var install = CreateInstallDir(root, "prepare-digest-install");
            var handler = new StubHandler(req =>
            {
                if (req.RequestUri?.ToString() != asset.DownloadUrl)
                    throw new InvalidOperationException("unexpected download URL: " + req.RequestUri);
                return ZipResponse(zip);
            });
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var installer = new UpdateInstaller(http, TimeSpan.FromSeconds(10));

            var prepared = installer.PrepareAsync(check, UpdateBuildVariant.FrameworkDependent, install)
                .GetAwaiter().GetResult();
            try
            {
                Check(prepared.AssetName == name, "asset=" + prepared.AssetName);
                Check(prepared.ExpectedSha256 == hash, "hash=" + prepared.ExpectedSha256);
                Check(File.Exists(Path.Combine(prepared.PayloadDir, UpdateHelper.ExecutableName)),
                    "payload exe missing");
                Check(Directory.Exists(Path.Combine(prepared.PayloadDir, "assets")), "payload assets missing");
                Check(!File.Exists(Path.Combine(prepared.TempRoot, "update.zip")), "zip was not removed");
                Check(handler.Uris.Count == 1, "expected one GET, got " + handler.Uris.Count);
                Check(handler.Uris[0] == asset.DownloadUrl, "url=" + handler.Uris[0]);
                Check(handler.UserAgents.All(ua => ua == "DummyWarContentManager/updater"),
                    "user-agent=" + string.Join(",", handler.UserAgents));
            }
            finally
            {
                try { Directory.Delete(prepared.TempRoot, true); } catch { }
            }
        });
    }

    private static void TestPrepareWithChecksums(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates prepare with SHA256SUMS", () =>
        {
            var zip = BuildValidZip("framework-dependent");
            var hash = Sha256(zip);
            var name = "DummyWarContentManager-1.4.0.zip";
            var zipAsset = Asset(name, BaseUrl + name, zip.Length);
            var sumsText = hash + "  " + name + "\r\n";
            var sumsBytes = Encoding.UTF8.GetBytes(sumsText);
            var sumsAsset = Asset(UpdateAssetSelector.ChecksumsAssetName,
                BaseUrl + UpdateAssetSelector.ChecksumsAssetName, sumsBytes.Length, "sha256:" + Sha256(sumsBytes));
            var check = CheckWithAssets(new List<UpdateReleaseAsset> { zipAsset, sumsAsset });
            var install = CreateInstallDir(root, "prepare-sums-install");
            var handler = new StubHandler(req =>
            {
                var url = req.RequestUri?.ToString();
                if (url == zipAsset.DownloadUrl) return ZipResponse(zip);
                if (url == sumsAsset.DownloadUrl) return TextResponse(sumsText);
                throw new InvalidOperationException("unexpected download URL: " + url);
            });
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var installer = new UpdateInstaller(http, TimeSpan.FromSeconds(10));

            var prepared = installer.PrepareAsync(check, UpdateBuildVariant.FrameworkDependent, install)
                .GetAwaiter().GetResult();
            try
            {
                Check(prepared.ExpectedSha256 == hash, "hash=" + prepared.ExpectedSha256);
                Check(handler.Uris.Count == 2, "expected sums + zip GET, got " + handler.Uris.Count);
                Check(handler.Uris[0] == sumsAsset.DownloadUrl, "sums was not downloaded first");
            }
            finally
            {
                try { Directory.Delete(prepared.TempRoot, true); } catch { }
            }
        });
    }

    private static void TestPrepareWrongHash(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates reject wrong hash", () =>
        {
            var zip = BuildValidZip("framework-dependent");
            var name = "DummyWarContentManager-1.4.0.zip";
            var asset = Asset(name, BaseUrl + name, zip.Length, "sha256:" + new string('0', 64));
            var check = CheckWithAssets(new List<UpdateReleaseAsset> { asset });
            var install = CreateInstallDir(root, "prepare-bad-hash-install");
            var handler = new StubHandler(_ => ZipResponse(zip));
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var installer = new UpdateInstaller(http, TimeSpan.FromSeconds(10));

            Check(ThrowsUpdate("hash", () => installer.PrepareAsync(check, UpdateBuildVariant.FrameworkDependent,
                install).GetAwaiter().GetResult()), "wrong hash was accepted");
        });
    }

    private static void TestPrepareUnexpectedUrl(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates reject unexpected URL", () =>
        {
            var name = "DummyWarContentManager-1.4.0.zip";
            var asset = Asset(name, "https://evil.example/" + name, 10, "sha256:" + new string('A', 64));
            var check = CheckWithAssets(new List<UpdateReleaseAsset> { asset });
            var install = CreateInstallDir(root, "prepare-url-install");
            var hit = false;
            var handler = new StubHandler(_ => { hit = true; throw new InvalidOperationException("must not download"); });
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var installer = new UpdateInstaller(http, TimeSpan.FromSeconds(10));

            Check(ThrowsUpdate("asset", () => installer.PrepareAsync(check, UpdateBuildVariant.FrameworkDependent,
                install).GetAwaiter().GetResult()), "unexpected URL was accepted");
            Check(!hit, "unexpected URL was requested");

            var zipNoDigest = Asset(name, BaseUrl + name, 10);
            var evilSums = Asset(UpdateAssetSelector.ChecksumsAssetName,
                "https://evil.example/" + UpdateAssetSelector.ChecksumsAssetName, 10);
            var sumsCheck = CheckWithAssets(new List<UpdateReleaseAsset> { zipNoDigest, evilSums });
            Check(ThrowsUpdate("url", () => installer.PrepareAsync(sumsCheck, UpdateBuildVariant.FrameworkDependent,
                install).GetAwaiter().GetResult()), "unexpected SHA256SUMS URL was accepted");
            Check(!hit, "unexpected SHA256SUMS URL was requested");
        });
    }

    private static void TestPrepareMissingHash(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates reject missing hash", () =>
        {
            var name = "DummyWarContentManager-1.4.0.zip";
            var asset = Asset(name, BaseUrl + name, 10);
            var check = CheckWithAssets(new List<UpdateReleaseAsset> { asset });
            var install = CreateInstallDir(root, "prepare-no-hash-install");
            var handler = new StubHandler(_ => throw new InvalidOperationException("must not download"));
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var installer = new UpdateInstaller(http, TimeSpan.FromSeconds(10));

            Check(ThrowsUpdate("hash", () => installer.PrepareAsync(check, UpdateBuildVariant.FrameworkDependent,
                install).GetAwaiter().GetResult()), "missing hash was accepted");

            var sumsText = Sha256(Encoding.UTF8.GetBytes("other")) + "  other.zip\r\n";
            var sumsBytes = Encoding.UTF8.GetBytes(sumsText);
            var sumsAsset = Asset(UpdateAssetSelector.ChecksumsAssetName,
                BaseUrl + UpdateAssetSelector.ChecksumsAssetName, sumsBytes.Length, "sha256:" + Sha256(sumsBytes));
            var checkWithSums = CheckWithAssets(new List<UpdateReleaseAsset> { asset, sumsAsset });
            var sumsHandler = new StubHandler(req =>
            {
                var url = req.RequestUri?.ToString();
                if (url == sumsAsset.DownloadUrl) return TextResponse(sumsText);
                throw new InvalidOperationException("zip must not be downloaded: " + url);
            });
            using var sumsHttp = new HttpClient(sumsHandler) { Timeout = Timeout.InfiniteTimeSpan };
            var sumsInstaller = new UpdateInstaller(sumsHttp, TimeSpan.FromSeconds(10));
            Check(ThrowsUpdate("hash", () => sumsInstaller.PrepareAsync(checkWithSums,
                UpdateBuildVariant.FrameworkDependent, install).GetAwaiter().GetResult()),
                "missing SHA256SUMS entry was accepted");
        });
    }

    // ---------------------------------------------------------------- helper

    private static void TestHelperScript(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates helper script generation", () =>
        {
            var install = Path.Combine(root, "Program Files", "DummyWar Content Manager");
            var temp = Path.Combine(root, "Temp Folder", "dwcm-update-test");
            var payload = Path.Combine(temp, "payload");
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(payload);
            var prepared = new PreparedUpdate
            {
                InstallDir = install,
                TempRoot = temp,
                PayloadDir = payload,
                AssetName = "DummyWarContentManager-1.4.0.zip",
                Variant = UpdateBuildVariant.FrameworkDependent,
                ReleaseUrl = "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0"
            };

            var plan = UpdateHelper.CreatePlan(prepared, Current, 1234);
            Check(plan.HelperPath == Path.Combine(temp, UpdateHelper.HelperFileName),
                "helper path=" + plan.HelperPath);
            Check(plan.BackupExePath.EndsWith("DummyWarContentManager.exe.bak-1.3.1", StringComparison.Ordinal),
                "backup path=" + plan.BackupExePath);
            Check(plan.Script.Contains("$installDir = '" + install + "'", StringComparison.Ordinal),
                "install path is not quoted");
            Check(plan.Script.Contains("$stageDir = '" + payload + "'", StringComparison.Ordinal),
                "stage path is not quoted");
            Check(plan.Script.Contains("$backupExe = '" + plan.BackupExePath + "'", StringComparison.Ordinal),
                "backup path is not quoted");
            Check(plan.Script.Contains("$releaseUrl = '" + prepared.ReleaseUrl + "'", StringComparison.Ordinal),
                "release URL is missing from helper script");
            Check(plan.Script.Contains("$waitPid = 1234", StringComparison.Ordinal), "PID is missing");
            Check(plan.Script.Contains("Start-Process", StringComparison.Ordinal), "restart is missing");
            Check(plan.Script.Contains("robocopy", StringComparison.OrdinalIgnoreCase), "copy step is missing");

            var scriptPath = UpdateHelper.WriteScript(plan);
            Check(File.Exists(scriptPath), "helper script was not written");
            var bytes = File.ReadAllBytes(scriptPath);
            Check(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "helper script is not UTF-8 with BOM");

            var startInfo = UpdateHelper.CreateStartInfo(plan);
            Check(!startInfo.UseShellExecute, "helper must not use shell execute");
            Check(startInfo.CreateNoWindow, "helper window must be hidden");
            Check(startInfo.ArgumentList.Contains("-File"), "helper command lacks -File");
            Check(startInfo.ArgumentList.Contains(plan.HelperPath), "helper path with spaces is not preserved");
            Check(startInfo.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase) ||
                  startInfo.FileName == "powershell.exe", "unexpected powershell path: " + startInfo.FileName);

            Check(!UpdateHelper.WaitUntilStartedAsync(plan, TimeSpan.FromMilliseconds(150))
                    .GetAwaiter().GetResult(),
                "helper start was detected before the log existed");
            File.WriteAllText(plan.LogPath, "started");
            Check(UpdateHelper.WaitUntilStartedAsync(plan, TimeSpan.FromSeconds(1))
                    .GetAwaiter().GetResult(),
                "helper start was not detected from the log");

            var quoteInstall = Path.Combine(root, "O'Brien Install");
            var quoteTemp = Path.Combine(root, "O'Brien Temp");
            var quotePayload = Path.Combine(quoteTemp, "payload");
            Directory.CreateDirectory(quoteInstall);
            Directory.CreateDirectory(quotePayload);
            var quoted = UpdateHelper.CreatePlan(new PreparedUpdate
            {
                InstallDir = quoteInstall,
                TempRoot = quoteTemp,
                PayloadDir = quotePayload
            }, Current, 4321);
            Check(quoted.Script.Contains("'C:\\O''Brien Install'", StringComparison.Ordinal) ||
                  quoted.Script.Contains("O''Brien Install", StringComparison.Ordinal),
                "single quotes are not escaped in helper script");

            var cyrInstall = Path.Combine(root, "Игры", "DummyWar Менеджер");
            var cyrTemp = Path.Combine(root, "Временная папка");
            var cyrPayload = Path.Combine(cyrTemp, "payload");
            Directory.CreateDirectory(cyrInstall);
            Directory.CreateDirectory(cyrPayload);
            var cyrPlan = UpdateHelper.CreatePlan(new PreparedUpdate
            {
                InstallDir = cyrInstall,
                TempRoot = cyrTemp,
                PayloadDir = cyrPayload
            }, Current, 5678);
            UpdateHelper.WriteScript(cyrPlan);
            var cyrText = File.ReadAllText(cyrPlan.HelperPath);
            Check(cyrText.Contains("'" + cyrInstall + "'", StringComparison.Ordinal),
                "Cyrillic install path was not preserved in helper script");
        });
    }

    private static void TestStartupError(Action<string, bool, string?> report, string root)
    {
        RunTest(report, "updates startup error report", () =>
        {
            var install = Path.Combine(root, "error-install");
            Directory.CreateDirectory(install);
            var path = Path.Combine(install, UpdateHelper.ErrorFileName);
            File.WriteAllText(path,
                "code=copy_failed\nlog=C:\\Temp\\DWCM update.log\nrelease=https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0\nmessage=test failure\n",
                new UTF8Encoding(true));

            var error = UpdateHelper.TakeStartupError(install);
            Check(error != null, "error report was not read");
            Check(error!.Code == "copy_failed", "code=" + error.Code);
            Check(error.LogPath == "C:\\Temp\\DWCM update.log", "log=" + error.LogPath);
            Check(error.ReleaseUrl == "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0",
                "release=" + error.ReleaseUrl);
            Check(!File.Exists(path), "error report was not deleted");
            Check(UpdateHelper.TakeStartupError(install) == null, "missing error report was not null");
        });
    }

    // ---------------------------------------------------------------- helpers

    private static UpdateReleaseAsset Asset(string name, string url, long size, string digest = "") =>
        new() { Name = name, DownloadUrl = url, Size = size, Digest = digest };

    private static UpdateCheckResult CheckWithAssets(List<UpdateReleaseAsset> assets) => new()
    {
        CurrentVersion = Current,
        LatestVersion = Latest,
        ReleaseUrl = "https://github.com/hegoleg/dummywar-content-manager/releases/tag/v1.4.0",
        IsUpdateAvailable = true,
        Assets = assets
    };

    private static string CreateInstallDir(string root, string name)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, UpdateHelper.ExecutableName), "old-exe");
        return dir;
    }

    private static byte[] BuildValidZip(string marker) => BuildZip(
        (UpdateHelper.ExecutableName, "fake-exe"),
        ("assets/DWMP.BepInExShim.dll", "fake-asset"),
        ("build-variant.txt", marker),
        ("README_RU.md", "readme"));

    private static byte[] BuildZip(params (string Name, string Text)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (name, text) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool ThrowsUpdate(string code, Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (UpdateException ex)
        {
            return string.Equals(ex.Code, code, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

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

    private static HttpResponseMessage ZipResponse(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage TextResponse(string text)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(text, Encoding.UTF8, "text/plain")
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public List<string> Uris { get; } = new();
        public List<string> UserAgents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uris.Add(request.RequestUri?.ToString() ?? "");
            UserAgents.Add(request.Headers.TryGetValues("User-Agent", out var values)
                ? string.Join(" ", values)
                : "");
            return Task.FromResult(_handler(request));
        }
    }
}
