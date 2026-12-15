using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace DWCM.Core;

public sealed class BuildResult
{
    public string Root { get; }
    public List<string> Warnings { get; } = new();
    public List<string> Files { get; } = new();

    internal BuildResult(string root)
    {
        Root = root ?? throw new ArgumentNullException(nameof(root));
    }
}

/// <summary>
/// Creates an isolated legacy (DummyWar 0.0.5 / Mono) build folder:
/// top-level base files are hardlinked/copied, large data directories are
/// junctioned, then the requested loader and the selected mod payloads are
/// installed. The base game folder is only ever read from.
/// </summary>
public sealed class LegacyBuildService
{
    private const long HardLinkThreshold = 4L * 1024 * 1024;

    private static readonly HashSet<string> SkippedBaseFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "winhttp.dll",
        "doorstop_config.ini",
        ".doorstop_version",
        "DummyWar.Multiplayer.dll",
        "DummyWar_MP.ini",
        "DummyWar_MP.bat",
        "DummyWar_MP.vbs",
        "DummyWar_MP_AllowFirewall.bat",
        "Remove Multiplayer Mod.bat",
        "DummyWar_Mod.exe",
        "dwmp.log"
    };

    private readonly AppPaths _paths;
    private readonly BepInExInstaller _bepInEx;

    public LegacyBuildService(AppPaths paths, BepInExInstaller bepInEx)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _bepInEx = bepInEx ?? throw new ArgumentNullException(nameof(bepInEx));
    }

    public BuildResult Prepare(
        BuildDefinition build,
        GameInstallInfo game,
        IReadOnlyList<InstalledMod> mods,
        string? shimDllPath = null)
    {
        if (build is null) throw new ArgumentNullException(nameof(build));
        if (game is null) throw new ArgumentNullException(nameof(game));
        if (!Enum.IsDefined(build.Loader))
            throw new ArgumentOutOfRangeException(nameof(build), "Неизвестный загрузчик: " + build.Loader);

        if (game.Kind != GameKind.Legacy)
            throw new InvalidOperationException("Legacy-сборку можно создать только для DummyWar 0.0.5 (Mono).");
        if (string.IsNullOrWhiteSpace(game.Root))
            throw new InvalidOperationException("Не указана папка игры DummyWar 0.0.5.");

        var gameRoot = Path.GetFullPath(game.Root);
        var gameExe = Path.Combine(gameRoot, "DummyWar.exe");
        if (!File.Exists(gameExe))
            throw new FileNotFoundException("В папке игры не найден DummyWar.exe.", gameExe);

        if (ProcessUtil.IsGameRunning())
            throw new InvalidOperationException("Игра запущена. Закройте DummyWar перед созданием сборки.");

        var selectedMods = mods ?? Array.Empty<InstalledMod>();

        var needsBepInEx = build.Loader is LegacyLoader.BepInEx or LegacyLoader.BepInExDwmp;
        if (needsBepInEx && !_bepInEx.IsInstalled)
        {
            // Prepare is the synchronous entry point; all awaits inside the
            // installer use ConfigureAwait(false), so blocking here is safe.
            _bepInEx.EnsureAsync().GetAwaiter().GetResult();
            if (!_bepInEx.IsInstalled)
                throw new InvalidDataException("BepInEx не установлен: " + _paths.BepInExDir);
        }

        var root = GetBuildGameRoot(build);
        EnsureUnderBuildsDir(root);
        if (IsSameOrUnder(root, gameRoot) || IsSameOrUnder(gameRoot, root))
            throw new InvalidOperationException("Папка сборки пересекается с папкой игры — операция отменена.");

        DeleteBuildTree(root);
        Directory.CreateDirectory(root);

        var result = new BuildResult(root);
        build.BuildRoot = root;

        CopyBaseFiles(gameRoot, result);
        LinkBaseDirectory(gameRoot, root, "DummyWar_Data", result, required: true);
        LinkBaseDirectory(gameRoot, root, "MonoBleedingEdge", result, required: true);
        LinkBaseDirectory(gameRoot, root, "Licences", result, required: false);

        switch (build.Loader)
        {
            case LegacyLoader.Vanilla:
                break;
            case LegacyLoader.Doorstop:
                PrepareDoorstop(gameRoot, root, selectedMods, result);
                break;
            case LegacyLoader.BepInEx:
                PrepareBepInEx(root, result);
                break;
            case LegacyLoader.BepInExDwmp:
                PrepareBepInEx(root, result);
                PrepareDwmpPlugins(gameRoot, root, selectedMods, shimDllPath, result);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(build), "Неизвестный загрузчик: " + build.Loader);
        }

        ApplyMods(selectedMods, root, result);

        Json.Write(Path.Combine(root, "DWCM_BUILD.json"), new
        {
            build,
            modIds = selectedMods.Select(m => m.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList(),
            preparedAt = DateTimeOffset.Now
        });
        result.Files.Add("DWCM_BUILD.json");

        return result;
    }

    public void Launch(BuildDefinition build)
    {
        var root = GetBuildGameRoot(build);
        var exe = Path.Combine(root, "DummyWar.exe");
        if (!File.Exists(exe))
            throw new FileNotFoundException("Сборка не подготовлена: не найден DummyWar.exe.", exe);

        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = root,
            UseShellExecute = true
        });
    }

    public List<string> Validate(BuildDefinition build)
    {
        var root = GetBuildGameRoot(build);
        var missing = new List<string>();

        if (!Directory.Exists(root))
        {
            missing.Add("game");
            return missing;
        }

        void RequireFile(string relative)
        {
            if (!File.Exists(Path.Combine(root, relative))) missing.Add(relative);
        }

        void RequireDirectory(string relative)
        {
            if (!Directory.Exists(Path.Combine(root, relative))) missing.Add(relative);
        }

        RequireFile("DummyWar.exe");
        RequireFile("UnityPlayer.dll");
        RequireDirectory("DummyWar_Data");
        RequireDirectory("MonoBleedingEdge");

        switch (build.Loader)
        {
            case LegacyLoader.Doorstop:
                RequireFile("winhttp.dll");
                RequireFile("doorstop_config.ini");
                RequireFile("DummyWar.Multiplayer.dll");
                break;

            case LegacyLoader.BepInEx:
                RequireFile("winhttp.dll");
                RequireFile("doorstop_config.ini");
                RequireFile(Path.Combine("BepInEx", "core", "BepInEx.Preloader.dll"));
                break;

            case LegacyLoader.BepInExDwmp:
                RequireFile("winhttp.dll");
                RequireFile("doorstop_config.ini");
                RequireFile(Path.Combine("BepInEx", "core", "BepInEx.Preloader.dll"));
                RequireFile(Path.Combine("BepInEx", "plugins", "DWMP", "DummyWar.Multiplayer.dll"));
                RequireFile(Path.Combine("BepInEx", "plugins", "DWMP", "DWMP.BepInExShim.dll"));
                break;
        }

        return missing;
    }

    public long DiskUsage(BuildDefinition build)
    {
        var root = GetBuildGameRoot(build);
        if (!Directory.Exists(root)) return 0;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(root))
        {
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                total += new FileInfo(file).Length;
            }
            catch { }
        }

        var bepInEx = Path.Combine(root, "BepInEx");
        if (Directory.Exists(bepInEx))
            total += SumFiles(bepInEx);

        return total;
    }

    // ---------------------------------------------------------------------
    // Base game
    // ---------------------------------------------------------------------

    private static void CopyBaseFiles(string gameRoot, BuildResult result)
    {
        foreach (var source in Directory.EnumerateFiles(gameRoot))
        {
            var name = Path.GetFileName(source);
            if (ShouldSkipBaseFile(name)) continue;

            var destination = Path.Combine(result.Root, name);
            var length = new FileInfo(source).Length;

            var linked = length >= HardLinkThreshold && TryCreateHardLink(destination, source);
            if (!linked)
                File.Copy(source, destination, true);

            result.Files.Add(name);
        }
    }

    private static bool ShouldSkipBaseFile(string name)
    {
        if (SkippedBaseFiles.Contains(name)) return true;
        if (name.StartsWith("README", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void LinkBaseDirectory(
        string gameRoot,
        string buildRoot,
        string name,
        BuildResult result,
        bool required)
    {
        var target = Path.Combine(gameRoot, name);
        if (!Directory.Exists(target))
        {
            if (required)
                result.Warnings.Add($"В папке игры нет {name}.");
            return;
        }

        var link = Path.Combine(buildRoot, name);
        if (Directory.Exists(link) || File.Exists(link))
        {
            result.Warnings.Add($"Папка {name} уже существует в сборке.");
            return;
        }

        if (!TryCreateJunction(link, target))
            throw new InvalidOperationException($"Не удалось создать junction для {name}.");
    }

    private static bool TryCreateJunction(string link, string target)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("mklink");
            startInfo.ArgumentList.Add("/J");
            startInfo.ArgumentList.Add(link);
            startInfo.ArgumentList.Add(target);

            using var process = Process.Start(startInfo);
            if (process == null) return false;

            _ = process.StandardOutput.ReadToEnd();
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode == 0 && Directory.Exists(link)) return true;

            try
            {
                if (Directory.Exists(link)) Directory.Delete(link, false);
            }
            catch { }
            return false;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------------
    // Loaders
    // ---------------------------------------------------------------------

    private static void PrepareDoorstop(
        string gameRoot,
        string root,
        IReadOnlyList<InstalledMod> mods,
        BuildResult result)
    {
        CopyGameFile(gameRoot, root, "winhttp.dll", result, required: true);
        CopyGameFile(gameRoot, root, "doorstop_config.ini", result, required: false);
        CopyGameFile(gameRoot, root, ".doorstop_version", result, required: false);

        var multiplayer = Path.Combine(gameRoot, "DummyWar.Multiplayer.dll");
        if (File.Exists(multiplayer))
        {
            CopyFile(multiplayer, Path.Combine(root, "DummyWar.Multiplayer.dll"), result);
        }
        else
        {
            var fromOverlay = FindInOverlays(mods, "DummyWar.Multiplayer.dll");
            if (fromOverlay != null)
                CopyFile(fromOverlay, Path.Combine(root, "DummyWar.Multiplayer.dll"), result);
            else
                result.Warnings.Add("DummyWar.Multiplayer.dll не найден ни в игре, ни в overlay-модах.");
        }

        CopyGameFile(gameRoot, root, "DummyWar_MP.ini", result, required: false);

        SetDoorstopConfig(
            Path.Combine(root, "doorstop_config.ini"),
            "DummyWar.Multiplayer.dll");
    }

    private void PrepareBepInEx(string root, BuildResult result)
    {
        CopyToolFile("winhttp.dll", root, result);
        CopyToolFile("doorstop_config.ini", root, result);
        CopyToolFile(".doorstop_version", root, result);

        var source = Path.Combine(_paths.BepInExDir, "BepInEx");
        if (Directory.Exists(source))
            CopyDirectory(source, Path.Combine(root, "BepInEx"), result);
        else
            result.Warnings.Add("В установленной BepInEx отсутствует папка BepInEx.");

        // DummyWar 0.0.5 ships a heavily stripped mscorlib/System.Core: BepInEx
        // needs a full Mono BCL (Module.GetPEKind, Assembly.LoadFile, LINQ Cast,
        // IDictionary.set_Item). Point Doorstop's managed search path at the
        // bundled full Mono 6.12 4.5 BCL.
        var bcl = ResolveMonoBcl();
        if (bcl != null)
            result.Files.Add("dll_search_path_override=" + bcl);
        else
            result.Warnings.Add("Не найден полный Mono BCL (assets/MonoBcl). BepInEx может не запуститься на этой игре.");

        SetDoorstopConfig(
            Path.Combine(root, "doorstop_config.ini"),
            @"BepInEx\core\BepInEx.Preloader.dll",
            bcl);
    }

    private static string? ResolveMonoBcl()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "assets", "MonoBcl"),
            Path.Combine(AppContext.BaseDirectory, "MonoBcl")
        };
        foreach (var c in candidates)
            if (Directory.Exists(c) && File.Exists(Path.Combine(c, "mscorlib.dll")))
                return Path.GetFullPath(c);
        return null;
    }

    private static void PrepareDwmpPlugins(
        string gameRoot,
        string root,
        IReadOnlyList<InstalledMod> mods,
        string? shimDllPath,
        BuildResult result)
    {
        var pluginDir = Path.Combine(root, "BepInEx", "plugins", "DWMP");
        Directory.CreateDirectory(pluginDir);

        var multiplayer = Path.Combine(gameRoot, "DummyWar.Multiplayer.dll");
        if (File.Exists(multiplayer))
        {
            CopyFile(multiplayer, Path.Combine(pluginDir, "DummyWar.Multiplayer.dll"), result);
        }
        else
        {
            var fromOverlay = FindInOverlays(mods, "DummyWar.Multiplayer.dll");
            if (fromOverlay != null)
                CopyFile(fromOverlay, Path.Combine(pluginDir, "DummyWar.Multiplayer.dll"), result);
            else
                result.Warnings.Add("DummyWar.Multiplayer.dll не найден ни в игре, ни в overlay-модах.");
        }

        var multiplayerIni = Path.Combine(gameRoot, "DummyWar_MP.ini");
        if (File.Exists(multiplayerIni))
        {
            // DWMP reads DummyWar_MP.ini from the process working directory.
            CopyFile(multiplayerIni, Path.Combine(root, "DummyWar_MP.ini"), result);
            CopyFile(multiplayerIni, Path.Combine(pluginDir, "DummyWar_MP.ini"), result);
        }
        else
            result.Warnings.Add("DummyWar_MP.ini нет в папке игры.");

        if (string.IsNullOrWhiteSpace(shimDllPath))
        {
            result.Warnings.Add("DWMP.BepInExShim.dll не указан — шим DWMP не будет установлен.");
        }
        else if (File.Exists(shimDllPath))
        {
            CopyFile(shimDllPath!, Path.Combine(pluginDir, "DWMP.BepInExShim.dll"), result);
        }
        else
        {
            result.Warnings.Add("Файл шима DWMP не найден: " + shimDllPath);
        }
    }

    private static void SetDoorstopConfig(string iniPath, string targetAssembly, string? dllSearchPathOverride = null)
    {
        var lines = new List<string>();
        if (File.Exists(iniPath))
        {
            try { lines.AddRange(File.ReadAllLines(iniPath)); } catch { }
        }

        var header = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Trim().Equals("[General]", StringComparison.OrdinalIgnoreCase))
            {
                header = i;
                break;
            }
        }

        if (header < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length != 0) lines.Add("");
            lines.Add("[General]");
            header = lines.Count - 1;
        }

        var end = lines.Count;
        for (var i = header + 1; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal) &&
                trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                end = i;
                break;
            }
        }

        var hasEnabled = false;
        var hasTarget = false;

        for (var i = header + 1; i < end; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(";", StringComparison.Ordinal) ||
                trimmed.StartsWith("#", StringComparison.Ordinal))
                continue;

            var equals = trimmed.IndexOf('=');
            if (equals <= 0) continue;

            var key = trimmed[..equals].Trim();
            if (key.Equals("enabled", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = "enabled = true";
                hasEnabled = true;
            }
            else if (key.Equals("target_assembly", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = "target_assembly=" + targetAssembly;
                hasTarget = true;
            }
        }

        var insertAt = header + 1;
        if (!hasEnabled)
        {
            lines.Insert(insertAt, "enabled = true");
            insertAt++;
        }
        if (!hasTarget)
            lines.Insert(insertAt, "target_assembly=" + targetAssembly);

        if (!string.IsNullOrWhiteSpace(dllSearchPathOverride))
        {
            var search = -1;
            var unityMono = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith("dll_search_path_override", StringComparison.OrdinalIgnoreCase)) search = i;
                if (trimmed.Equals("[UnityMono]", StringComparison.OrdinalIgnoreCase)) unityMono = i;
            }
            if (search >= 0) lines[search] = "dll_search_path_override=" + dllSearchPathOverride;
            else if (unityMono >= 0) lines.Insert(unityMono + 1, "dll_search_path_override=" + dllSearchPathOverride);
            else { lines.Add(""); lines.Add("[UnityMono]"); lines.Add("dll_search_path_override=" + dllSearchPathOverride); }
        }

        var dir = Path.GetDirectoryName(iniPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllLines(iniPath, lines);
    }

    // ---------------------------------------------------------------------
    // Mods
    // ---------------------------------------------------------------------

    private static void ApplyMods(IReadOnlyList<InstalledMod> mods, string root, BuildResult result)
    {
        foreach (var mod in mods)
        {
            if (mod == null) continue;

            if (mod.Kind == ContentKind.ModernPackage ||
                mod.Kind == ContentKind.Mission ||
                mod.Kind == ContentKind.Unknown)
                continue;

            if (string.IsNullOrWhiteSpace(mod.StoragePath) || !Directory.Exists(mod.StoragePath))
            {
                result.Warnings.Add($"Мод «{DisplayName(mod)}»: не найдена папка файлов.");
                continue;
            }

            var payloadRoot = ResolvePayloadRoot(mod);
            switch (mod.Kind)
            {
                case ContentKind.LegacyPlugin:
                {
                    var title = string.IsNullOrWhiteSpace(mod.Title) ? mod.Id : mod.Title;
                    var pluginDir = Path.Combine(root, "BepInEx", "plugins", ModStore.SafeName(title));
                    CopyDirectory(payloadRoot, pluginDir, result);

                    // BepInEx reads *.cfg from BepInEx/config. A flat plugin ZIP often
                    // ships its default config beside the DLL; put a copy where the
                    // plugin will look for it.
                    var configDir = Path.Combine(root, "BepInEx", "config");
                    foreach (var cfg in Directory.GetFiles(payloadRoot, "*.cfg", SearchOption.TopDirectoryOnly))
                    {
                        Directory.CreateDirectory(configDir);
                        CopyFile(cfg, Path.Combine(configDir, Path.GetFileName(cfg)), result);
                    }
                    break;
                }

                case ContentKind.Overlay:
                    CopyOverlay(mod, payloadRoot, root, result);
                    break;
            }
        }
    }

    /// <summary>
    /// ArchiveInstaller keeps legacy mod metadata (mod.json) and the extracted
    /// archive under StoragePath\payload. Use that payload root when preparing
    /// a build; fall back to StoragePath for hand-made/older imports without
    /// the wrapper directory.
    /// </summary>
    private static string ResolvePayloadRoot(InstalledMod mod)
    {
        var storage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod.StoragePath));
        var payload = Path.Combine(storage, "payload");
        return Directory.Exists(payload) && !IsReparsePoint(payload) ? payload : storage;
    }

    private static void CopyOverlay(InstalledMod mod, string payloadRoot, string root, BuildResult result)
    {
        var buildRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payloadRoot));
        CopyOverlayDirectory(sourceRoot, buildRoot, buildRoot, mod, result);
    }

    private static readonly HashSet<string> OverlayLoaderFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "winhttp.dll", "doorstop_config.ini", ".doorstop_version",
        "DummyWar.Multiplayer.dll", "DummyWar_MP.ini"
    };

    private static void CopyOverlayDirectory(
        string sourceDir,
        string destinationDir,
        string buildRoot,
        InstalledMod mod,
        BuildResult result)
    {
        if (TouchesReparsePoint(buildRoot, destinationDir))
        {
            result.Warnings.Add(
                $"Overlay «{DisplayName(mod)}»: пропущен {ToRelative(buildRoot, destinationDir)} — путь ведёт в junction.");
            return;
        }

        Directory.CreateDirectory(destinationDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            if (IsModManifest(file)) continue;
            if (OverlayLoaderFiles.Contains(Path.GetFileName(file))) continue;

            var destination = Path.Combine(destinationDir, Path.GetFileName(file));
            var parent = Path.GetDirectoryName(destination);
            if (parent != null && TouchesReparsePoint(buildRoot, parent))
            {
                result.Warnings.Add(
                    $"Overlay «{DisplayName(mod)}»: пропущен {ToRelative(buildRoot, destination)} — путь ведёт в junction.");
                continue;
            }

            CopyFile(file, destination, result);
        }

        foreach (var directory in Directory.EnumerateDirectories(sourceDir))
        {
            if (IsReparsePoint(directory)) continue;
            CopyOverlayDirectory(
                directory,
                Path.Combine(destinationDir, Path.GetFileName(directory)),
                buildRoot,
                mod,
                result);
        }
    }

    private static string? FindInOverlays(IReadOnlyList<InstalledMod> mods, string fileName)
    {
        foreach (var mod in mods)
        {
            if (mod.Kind != ContentKind.Overlay) continue;
            if (string.IsNullOrWhiteSpace(mod.StoragePath)) continue;

            try
            {
                if (!Directory.Exists(mod.StoragePath)) continue;
                var candidate = Path.Combine(ResolvePayloadRoot(mod), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        return null;
    }

    // ---------------------------------------------------------------------
    // Filesystem helpers
    // ---------------------------------------------------------------------

    private static void CopyDirectory(string source, string destination, BuildResult result)
    {
        if (IsReparsePoint(source)) return;

        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source))
        {
            if (IsModManifest(file)) continue;
            CopyFile(file, Path.Combine(destination, Path.GetFileName(file)), result);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            if (IsReparsePoint(directory)) continue;
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)), result);
        }
    }

    private static void CopyFile(string source, string destination, BuildResult result)
    {
        var dir = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // Delete before copying so an overlay can never write through a
        // hardlink into the base game installation.
        if (File.Exists(destination)) File.Delete(destination);

        File.Copy(source, destination, true);
        result.Files.Add(ToRelative(result.Root, destination));
    }

    private void CopyToolFile(string name, string root, BuildResult result)
    {
        var source = Path.Combine(_paths.BepInExDir, name);
        if (!File.Exists(source))
        {
            result.Warnings.Add($"В установленном BepInEx нет {name}.");
            return;
        }

        CopyFile(source, Path.Combine(root, name), result);
    }

    private static void CopyGameFile(
        string gameRoot,
        string root,
        string name,
        BuildResult result,
        bool required)
    {
        var source = Path.Combine(gameRoot, name);
        if (!File.Exists(source))
        {
            if (required)
                result.Warnings.Add($"В папке игры нет {name}.");
            return;
        }

        CopyFile(source, Path.Combine(root, name), result);
    }

    private static bool IsModManifest(string path) =>
        string.Equals(Path.GetFileName(path), "mod.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TouchesReparsePoint(string root, string directory)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var directoryFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

        if (directoryFull.Equals(rootFull, StringComparison.OrdinalIgnoreCase)) return false;

        var prefix = rootFull + Path.DirectorySeparatorChar;
        if (!directoryFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return true;

        var current = rootFull;
        var relative = directoryFull[prefix.Length..];
        foreach (var part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }))
        {
            if (part.Length == 0) continue;
            current = Path.Combine(current, part);
            if (!Directory.Exists(current)) return false;
            if (IsReparsePoint(current)) return true;
        }

        return false;
    }

    private static string ToRelative(string root, string path) => Path.GetRelativePath(root, path);

    private static long SumFiles(string directory)
    {
        long total = 0;

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                total += new FileInfo(file).Length;
            }
            catch { }
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            try
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                total += SumFiles(child);
            }
            catch { }
        }

        return total;
    }

    // ---------------------------------------------------------------------
    // Safety
    // ---------------------------------------------------------------------

    private string GetBuildGameRoot(BuildDefinition build)
    {
        if (build is null) throw new ArgumentNullException(nameof(build));
        if (string.IsNullOrWhiteSpace(build.Id))
            throw new InvalidOperationException("У сборки не задан идентификатор.");

        string root;
        try
        {
            root = Path.GetFullPath(Path.Combine(_paths.BuildsDir, "legacy", build.Id, "game"));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException("Некорректный идентификатор сборки: " + build.Id, ex);
        }

        EnsureUnderBuildsDir(root);

        var legacyRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(_paths.BuildsDir, "legacy")));
        if (!IsSameOrUnder(root, legacyRoot) ||
            root.Equals(legacyRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Небезопасный путь сборки (вне каталога builds\\legacy): " + root);

        return root;
    }

    private void EnsureUnderBuildsDir(string path)
    {
        var builds = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.BuildsDir));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        if (!IsSameOrUnder(full, builds) || full.Equals(builds, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Небезопасный путь сборки (вне каталога builds): " + full);
    }

    private static bool IsSameOrUnder(string path, string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return full.Equals(dir, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void DeleteBuildTree(string path)
    {
        if (!Directory.Exists(path)) return;

        // Never recurse through a junction/reparse point: deleting its
        // contents would delete the base game installation.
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
                    DeleteBuildTree(entry);
            }
            else
            {
                try { File.SetAttributes(entry, FileAttributes.Normal); } catch { }
                File.Delete(entry);
            }
        }

        Directory.Delete(path, false);
    }

    private static string DisplayName(InstalledMod mod) =>
        string.IsNullOrWhiteSpace(mod.Title) ? mod.Id : mod.Title;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes);

    private static bool TryCreateHardLink(string link, string existing)
    {
        try
        {
            return CreateHardLink(link, existing, IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }
}
