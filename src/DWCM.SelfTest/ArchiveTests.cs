using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using DWCM.Core;

namespace DWCM.SelfTest;

public static class ArchiveTests
{
    public static void Run(Action<string, bool, string?> report)
    {
        var root = Path.Combine(Path.GetTempPath(), "dwcm-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var paths = new AppPaths(Path.Combine(root, "app"));
        var inspector = new ArchiveInspector(paths);

        try
        {
            // ZIP traversal must be refused.
            var bad = Path.Combine(root, "bad.zip");
            using (var fs = File.Create(bad))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var e = za.CreateEntry("../evil.txt");
                using var s = e.Open();
                var bytes = Encoding.UTF8.GetBytes("x");
                s.Write(bytes, 0, bytes.Length);
            }
            var refused = false;
            try { SafeZip.ReadEntries(bad); }
            catch { refused = true; }
            report("Zip traversal is refused", refused, null);

            // Flat DLL -> LegacyPlugin.
            var plugin = Path.Combine(root, "CoolMod.zip");
            using (var fs = File.Create(plugin))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var e = za.CreateEntry("CoolMod.dll");
                using (var s = e.Open())
                {
                    var bytes = Encoding.UTF8.GetBytes("not a real dll");
                    s.Write(bytes, 0, bytes.Length);
                }
                var cfg = za.CreateEntry("CoolMod.cfg");
                using (var cs = cfg.Open())
                {
                    var cb = Encoding.UTF8.GetBytes("setting=1");
                    cs.Write(cb, 0, cb.Length);
                }
            }
            var i = inspector.Inspect(plugin);
            report("Flat DLL classified as BepInEx plugin", i.Kind == ContentKind.LegacyPlugin, i.Kind + " / " + i.Reason);
            report("Plugin title fallback", i.SuggestedTitle.Contains("CoolMod", StringComparison.OrdinalIgnoreCase), i.SuggestedTitle);

            // Overlay archive.
            var overlay = Path.Combine(root, "overlay.zip");
            using (var fs = File.Create(overlay))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                using (var s = za.CreateEntry("BepInEx/plugins/Readme.txt").Open())
                {
                    var b = Encoding.UTF8.GetBytes("hello");
                    s.Write(b, 0, b.Length);
                }
            }
            var o = inspector.Inspect(overlay);
            report("BepInEx layout classified as overlay", o.Kind == ContentKind.Overlay, o.Kind + " / " + o.Reason);

            // Overlay inside a single top-level wrapper folder (typical repack).
            var wrappedOverlay = Path.Combine(root, "wrapped-overlay.zip");
            using (var fs = File.Create(wrappedOverlay))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                using (var s = za.CreateEntry("DWMP 0.9.7/winhttp.dll").Open())
                {
                    var b = Encoding.UTF8.GetBytes("fake");
                    s.Write(b, 0, b.Length);
                }
                using (var s = za.CreateEntry("DWMP 0.9.7/DummyWar.Multiplayer.dll").Open())
                {
                    var b = Encoding.UTF8.GetBytes("fake");
                    s.Write(b, 0, b.Length);
                }
            }
            var wo = inspector.Inspect(wrappedOverlay);
            report("wrapped game overlay detected", wo.Kind == ContentKind.Overlay, wo.Kind + " / " + wo.Reason);

            // Unknown.
            var unknown = Path.Combine(root, "empty.zip");
            using (var fs = File.Create(unknown))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                using (var s = za.CreateEntry("readme.txt").Open())
                {
                    var b = Encoding.UTF8.GetBytes("hello");
                    s.Write(b, 0, b.Length);
                }
            }
            var u = inspector.Inspect(unknown);
            report("Unknown archive is rejected", u.Kind == ContentKind.Unknown, u.Reason);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
