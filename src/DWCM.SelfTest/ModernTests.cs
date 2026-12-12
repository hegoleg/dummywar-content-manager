using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DWCM.Core;

/// <summary>
/// Dependency-free smoke tests for the 0.0.6 package validator and profile store.
/// Run via ModernTests.Run((name, ok, detail) => ...).
/// </summary>
public static class ModernTests
{
    private const string ManifestJson = """
        {
          "format": "dummywar.mod",
          "formatVersion": 1,
          "id": "selftest.sample-mod",
          "name": "Selftest Sample",
          "author": "DWCM",
          "version": "1.2.3",
          "sdkVersion": "0.0.6",
          "apiVersion": 1,
          "gameVersionRange": ">=0.0.6",
          "unityVersion": "2022.3.62f1",
          "description": "Self test package",
          "contentTypes": ["content"],
          "contentIndex": "content/index.json",
          "entrypoints": { "client": "content/index.json" },
          "dependencies": [],
          "optionalDependencies": [],
          "conflicts": [],
          "requestedCapabilities": [],
          "networkPolicy": "none",
          "bundles": [],
          "license": "MIT"
        }
        """;

    private static readonly UTF8Encoding Utf8 = new(false);

    public static void Run(Action<string, bool, string?> report)
    {
        if (report == null) throw new ArgumentNullException(nameof(report));

        var root = Path.Combine(Path.GetTempPath(), "dwcm-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
        }
        catch (Exception ex)
        {
            report("selftest setup", false, ex.Message);
            return;
        }

        try
        {
            RunTest(report, "dwm validate", () => TestDwmValid(root));
            RunTest(report, "dwm nested entry", () => TestDwmNested(root));
            RunTest(report, "dwm tamper", () => TestDwmTamper(root));
            RunTest(report, "dwm traversal", () => TestDwmTraversal(root));
            RunTest(report, "profile store", () => TestProfileStore(root));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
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
            report(name, false, ex.Message);
        }
    }

    private static void TestDwmValid(string root)
    {
        var path = Path.Combine(root, "valid.dwm");
        WriteDwm(path, tamperContent: false, traversal: false, withSignature: true);

        var result = DwmPackage.Validate(path);
        Check(result.Ok, "Validate failed: " + Join(result.Errors));
        Check(result.Manifest != null, "Manifest was not parsed.");
        Check(result.Manifest!.Format == "dummywar.mod", "Wrong manifest format.");
        Check(result.Manifest.FormatVersion == 1, "Wrong manifest formatVersion.");
        Check(result.Manifest.Id == "selftest.sample-mod", "Wrong manifest id.");
        Check(result.Manifest.Name == "Selftest Sample", "Wrong manifest name.");
        Check(result.Manifest.Version == "1.2.3", "Wrong manifest version.");
        Check(result.Digest.Length == 64, "Package digest is not 64 hex chars.");
        Check(result.Digest.All(IsLowerHex), "Package digest is not lowercase hex.");
        Check(result.Files.Contains("manifest.json", StringComparer.OrdinalIgnoreCase),
            "manifest.json missing from Files.");
        Check(result.Files.Contains("content/readme.txt", StringComparer.OrdinalIgnoreCase),
            "content/readme.txt missing from Files.");
        Check(!result.Files.Contains("checksums.json", StringComparer.OrdinalIgnoreCase),
            "checksums.json should not be part of Files.");
        Check(result.Size > 0, "Package size was not reported.");
        Check(result.Warnings.Count > 0, "signature.json should produce a warning.");
    }

    private static void TestDwmNested(string root)
    {
        var inner = Path.Combine(root, "nested-inner.dwm");
        WriteDwm(inner, tamperContent: false, traversal: false, withSignature: false);

        var outer = Path.Combine(root, "workshop.zip");
        using (var file = new FileStream(outer, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("mods/sample.dwm", CompressionLevel.Fastest);
            using var target = entry.Open();
            using var source = File.OpenRead(inner);
            source.CopyTo(target);
        }

        var nested = DwmPackage.ValidateZipEntry(outer, "mods/sample.dwm");
        Check(nested.Ok, "ValidateZipEntry failed: " + Join(nested.Errors));
        Check(nested.Manifest != null, "Nested manifest was not parsed.");

        var dest = Path.Combine(root, "extracted.dwm");
        DwmPackage.ExtractZipEntry(outer, "mods/sample.dwm", dest);
        Check(File.Exists(dest), "ExtractZipEntry did not create the file.");
        var extracted = DwmPackage.Validate(dest);
        Check(extracted.Ok, "Extracted .dwm failed validation: " + Join(extracted.Errors));
        Check(extracted.Digest == nested.Digest, "Extracted and nested digests differ.");
    }

    private static void TestDwmTamper(string root)
    {
        var path = Path.Combine(root, "tampered.dwm");
        WriteDwm(path, tamperContent: true, traversal: false, withSignature: false);

        var result = DwmPackage.Validate(path);
        Check(!result.Ok, "Tampered package was accepted.");
        Check(result.Errors.Any(e => e.Contains("mismatch", StringComparison.OrdinalIgnoreCase)),
            "Tamper was not reported as a checksum mismatch: " + Join(result.Errors));
        Check(result.Digest.Length == 64, "Digest should still be computed for a tampered package.");
    }

    private static void TestDwmTraversal(string root)
    {
        var path = Path.Combine(root, "traversal.dwm");
        WriteDwm(path, tamperContent: false, traversal: true, withSignature: false);

        var result = DwmPackage.Validate(path);
        Check(!result.Ok, "Traversal package was accepted.");
        Check(result.Errors.Any(e => e.Contains("unsafe", StringComparison.OrdinalIgnoreCase)),
            "Traversal was not rejected as unsafe: " + Join(result.Errors));
    }

    private static void TestProfileStore(string root)
    {
        var dir = Path.Combine(root, "profiles");
        var store = new ModernProfileStore(dir);
        store.EnsureDefaultAndActive();

        var state = store.State();
        Check(state.Active == ModernProfileStore.DefaultName, "Active profile should start as Default.");
        Check(state.List.Count >= 2, "State list is missing Vanilla/Default.");
        Check(state.List[0].Name == ModernProfileStore.VanillaName, "Vanilla must be listed first.");
        Check(state.List.Any(s => s.Name == ModernProfileStore.DefaultName), "Default must be listed.");
        Check(store.Read(ModernProfileStore.VanillaName) != null, "Virtual Vanilla is not readable.");
        Check(store.SetActive(ModernProfileStore.VanillaName), "Could not activate Vanilla.");
        Check(store.ActiveName() == ModernProfileStore.VanillaName, "Vanilla did not become active.");
        Check(!store.SetActive("missing-profile"), "Unknown profile was activated.");
        Check(store.SetActive(ModernProfileStore.DefaultName), "Could not re-activate Default.");

        var created = store.Create("Self Test", ModernProfileStore.DefaultName);
        Check(created != null, "Profile creation failed.");
        Check(created!.Name == "Self Test", "Created profile has the wrong name.");
        Check(store.Create("self test", "") == null, "Duplicate profile name was accepted.");
        Check(store.Create(ModernProfileStore.VanillaName, "") == null, "Virtual Vanilla was created.");
        Check(store.Create(ModernProfileStore.DefaultName, "") == null, "Reserved Default was created.");
        Check(store.Create(new string('x', ModernProfileStore.MaxNameLength + 1), "") == null,
            "Over-long profile name was accepted.");

        Check(store.SetMod("Self Test", "author.mod-a", true, "1.2.3"), "SetMod(add, on) failed.");
        Check(store.SetMod("Self Test", "author.mod-b", false, "0.9.0"), "SetMod(add, off) failed.");
        var profile = store.Read("Self Test");
        Check(profile.Mods.Count == 2, "Expected two profile mod entries.");
        Check(profile.Mods.Any(m =>
                m.Id == "author.mod-a" && m.Enabled && m.Version == "1.2.3"),
            "Stored mod entry is wrong.");
        Check(store.SetMod("Self Test", "author.mod-a", false), "SetMod(toggle off) failed.");
        Check(!store.Read("Self Test").Mods.Single(m => m.Id == "author.mod-a").Enabled,
            "Toggle off was not persisted.");

        Check(store.SetActive("Self Test"), "Could not activate the created profile.");
        Check(File.Exists(Path.Combine(dir, "active.txt")), "active.txt was not written.");
        Check(File.ReadAllText(Path.Combine(dir, "active.txt")).Trim() == "Self Test",
            "active.txt has the wrong content.");
        CheckNoBom(Path.Combine(dir, "active.txt"));
        CheckNoBom(Path.Combine(dir, ModernProfileStore.Slug("Self Test") + ".profile.json"));

        var reopened = new ModernProfileStore(dir);
        Check(reopened.ActiveName() == "Self Test", "Active profile did not survive reopen.");
        var persisted = reopened.Read("Self Test");
        Check(persisted.Mods.Single(m => m.Id == "author.mod-a").Version == "1.2.3",
            "Mod version did not survive reopen.");

        Check(reopened.Rename("Self Test", "Renamed"), "Profile rename failed.");
        Check(reopened.Read("Renamed").Mods.Count == 2, "Renamed profile is missing its mods.");
        Check(!reopened.All().Any(s => s.Name == "Self Test"), "Old profile name is still listed.");
        Check(reopened.ActiveName() == "Renamed", "Active name did not follow rename.");
        Check(!reopened.Rename("Renamed", ModernProfileStore.DefaultName), "Cannot rename to Default.");
        Check(!reopened.Rename(ModernProfileStore.DefaultName, "Nope"), "Default must not be renamed.");
        CheckNoBom(Path.Combine(dir, ModernProfileStore.Slug("Renamed") + ".profile.json"));

        Check(reopened.Remove("Renamed"), "Profile removal failed.");
        Check(!reopened.All().Any(s => s.Name == "Renamed"), "Removed profile is still listed.");
        Check(reopened.Read("Renamed").Mods.Count == 0, "Removed profile still has mods.");
        Check(reopened.ActiveName() == ModernProfileStore.DefaultName,
            "Active profile should fall back to Default after removal.");
        Check(!reopened.Remove(ModernProfileStore.DefaultName), "Default must not be removable.");

        var phantom = reopened.Read("Never Created");
        Check(phantom.Name == "Never Created" && phantom.Mods.Count == 0,
            "Read of an unknown profile should return a blank profile.");
        Check(!File.Exists(Path.Combine(dir, ModernProfileStore.Slug("Never Created") + ".profile.json")),
            "Read must not write a profile file.");

        var corrupt = Path.Combine(dir, ModernProfileStore.Slug("Broken") + ".profile.json");
        File.WriteAllText(corrupt, "{ this is not json", Utf8);
        var tolerated = reopened.State();
        Check(tolerated.List.Any(s => s.Name == ModernProfileStore.DefaultName),
            "State broke after a corrupt profile file.");
        Check(tolerated.List.Any(s => s.Name == ModernProfileStore.VanillaName),
            "Vanilla disappeared after a corrupt profile file.");
    }

    private static void WriteDwm(string path, bool tamperContent, bool traversal, bool withSignature)
    {
        var manifestBytes = Utf8.GetBytes(ManifestJson);
        var indexBytes = Utf8.GetBytes("{\"entries\":[]}");
        var expectedReadme = Utf8.GetBytes("hello dummywar");
        var storedReadme = tamperContent ? Utf8.GetBytes("tampered payload") : expectedReadme;
        var traversalBytes = Utf8.GetBytes("evil");

        var checksums = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["manifest.json"] = Sha256(manifestBytes),
            ["content/index.json"] = Sha256(indexBytes),
            ["content/readme.txt"] = Sha256(expectedReadme)
        };
        if (traversal)
            checksums["../evil.txt"] = Sha256(traversalBytes);

        var checksumBytes = Utf8.GetBytes(Json.ToJson(checksums));

        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);

        Add("manifest.json", manifestBytes);
        Add("content/index.json", indexBytes);
        Add("content/readme.txt", storedReadme);
        Add("checksums.json", checksumBytes);
        if (withSignature) Add("signature.json", Utf8.GetBytes("{}"));
        if (traversal) Add("../evil.txt", traversalBytes);

        void Add(string name, byte[] data)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
            using var stream = entry.Open();
            stream.Write(data, 0, data.Length);
        }
    }

    private static void CheckNoBom(string path)
    {
        Check(File.Exists(path), "Expected file is missing: " + path);
        var bytes = File.ReadAllBytes(path);
        Check(!(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF),
            "File has a UTF-8 BOM: " + path);
    }

    private static string Sha256(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static bool IsLowerHex(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Join(List<string> errors) =>
        errors.Count == 0 ? "(no errors reported)" : string.Join(" | ", errors);
}
