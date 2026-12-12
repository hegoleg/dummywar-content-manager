using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace DWCM.Core;

/// <summary>
/// Analyser for 0.0.5 -> 0.0.6 migration. It never pretends that a DLL can be
/// loaded by 0.0.6: it extracts compatible material (assets/configs/missions),
/// reports what needs a manual Lua/DWSDK rewrite and produces a report plus a
/// DWSDK skeleton folder.
/// </summary>
public sealed class MigrationAnalyzer
{
    private static readonly HashSet<string> AssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".ogg", ".mp3", ".flac", ".png", ".jpg", ".jpeg", ".tga", ".dds", ".psd",
        ".bundle", ".unity3d", ".fbx", ".obj", ".prefab", ".asset", ".mat", ".json",
        ".cfg", ".ini", ".txt", ".md", ".lua"
    };

    private static readonly string[] NetworkMarkers =
    {
        "System.Net", "Steamworks", "SteamNative", "UnityEngine.Networking",
        "System.Net.Sockets", "System.Net.Http", "WebSocket", "Photon", "LiteNetLib"
    };

    private readonly AppPaths _paths;

    public MigrationAnalyzer(AppPaths paths) { _paths = paths; }

    public MigrationReport Analyze(string input, string? outputRoot = null, IProgress<string>? progress = null)
    {
        if (!File.Exists(input) && !Directory.Exists(input))
            throw new FileNotFoundException("Файл или папка не найдены", input);

        var tempRoot = Path.Combine(Path.GetTempPath(), "dwcm-migrate-" + Guid.NewGuid().ToString("N"));
        string root;
        bool ownTemp = false;
        try
        {
            if (Directory.Exists(input))
            {
                root = Path.GetFullPath(input);
            }
            else if (string.Equals(Path.GetExtension(input), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(tempRoot);
                progress?.Report("Распаковка ZIP…");
                SafeZip.ExtractToDirectory(input, tempRoot, null, true, log: progress == null ? null : s => progress.Report(s));
                root = tempRoot;
                ownTemp = true;
            }
            else
            {
                Directory.CreateDirectory(tempRoot);
                File.Copy(input, Path.Combine(tempRoot, Path.GetFileName(input)), true);
                root = tempRoot;
                ownTemp = true;
            }

            var sourceName = Directory.Exists(input) ? new DirectoryInfo(input).Name : Path.GetFileNameWithoutExtension(input);
            var report = new MigrationReport
            {
                Id = ModStore.Slug(sourceName) + "-" + Guid.NewGuid().ToString("N")[..6],
                Source = Path.GetFullPath(input),
                CreatedAt = DateTimeOffset.Now
            };
            report.OutputDir = outputRoot ?? Path.Combine(_paths.BaseDir, "migration", report.Id);
            Directory.CreateDirectory(report.OutputDir);
            Directory.CreateDirectory(Path.Combine(report.OutputDir, "extracted"));
            report.SkeletonDir = Path.Combine(report.OutputDir, "skeleton");
            Directory.CreateDirectory(report.SkeletonDir);

            var files = SafeFiles(root);
            var dllFiles = files.Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList();
            var dlls = new List<DllInfo>();
            foreach (var dll in dllFiles)
            {
                progress?.Report("Анализ DLL: " + Path.GetFileName(dll));
                var info = TryAnalyzeDll(dll);
                if (info != null) dlls.Add(info);
            }

            // Keep only assemblies that look like mods, not the bundled runtime.
            var modDlls = dlls.Where(d => d.IsPlugin || d.IsHarmony || d.HasGameCode ||
                                          d.ReferencesAssemblyCSharp).ToList();
            if (modDlls.Count == 0) modDlls = dlls;

            report.HasDll = modDlls.Count > 0;
            report.HasHarmony = modDlls.Any(d => d.IsHarmony) || modDlls.Sum(d => d.PatchCalls) > 0;
            report.HasGameCode = modDlls.Any(d => d.HasGameCode || d.ReferencesAssemblyCSharp);
            report.HasNetwork = modDlls.Any(d => d.IsNetwork) || modDlls.Any(d => d.NetworkReferences.Count > 0);
            report.Patches = modDlls.Sum(d => d.PatchTargets.Count + d.PatchCalls);
            report.GameTypeCount = modDlls.SelectMany(d => d.GameTypes).Distinct().Count();
            report.GameMemberCount = modDlls.SelectMany(d => d.GameMembers).Distinct().Count();
            report.EmbeddedResourceCount = modDlls.Sum(d => d.EmbeddedResources.Count);
            report.PluginInfo = string.Join("; ", modDlls.Where(d => !string.IsNullOrWhiteSpace(d.PluginName))
                .Select(d => $"{d.PluginName} {d.PluginVersion} ({d.PluginGuid})").Distinct());
            report.Assemblies = modDlls.Select(d => d.Name + " " + d.Version).ToList();
            report.References = modDlls.SelectMany(d => d.References).Distinct().OrderBy(x => x).ToList();
            report.GameTypes = modDlls.SelectMany(d => d.GameTypes).Distinct().OrderBy(x => x).Take(200).ToList();
            report.GameMembers = modDlls.SelectMany(d => d.GameMembers).Distinct().OrderBy(x => x).Take(200).ToList();
            report.HarmonyTargets = modDlls.SelectMany(d => d.PatchTargets).Distinct().OrderBy(x => x).Take(200).ToList();
            report.NetworkReferences = modDlls.SelectMany(d => d.NetworkReferences).Distinct().OrderBy(x => x).ToList();
            report.EmbeddedResources = modDlls.SelectMany(d => d.EmbeddedResources).Distinct().OrderBy(x => x).ToList();

            // External files are useful even when the DLL cannot be ported.
            progress?.Report("Сбор ассетов…");
            var externalAssets = files.Where(f => AssetExtensions.Contains(Path.GetExtension(f))).ToList();
            foreach (var file in externalAssets)
            {
                var rel = Path.GetRelativePath(root, file);
                var kind = AssetKind(file);
                var ext = Path.Combine(report.OutputDir, "extracted", "files", rel);
                var copied = TryCopy(file, ext);
                report.Assets.Add(new MigrationAsset
                {
                    Name = rel.Replace('\\', '/'),
                    Kind = kind,
                    Size = new FileInfo(file).Length,
                    ExtractedPath = copied ? ext : null
                });
                if (file.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                    ReadConfigKeys(file, report.ConfigKeys);
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                    (file.Contains("mission", StringComparison.OrdinalIgnoreCase) ||
                     file.Contains("scenario", StringComparison.OrdinalIgnoreCase)))
                    report.HasMissions = true;
            }

            // Embedded resources may contain the actual textures/audio/UI files.
            foreach (var dll in modDlls)
            {
                foreach (var res in dll.ExtractedResources)
                {
                    var dest = Path.Combine(report.OutputDir, "extracted", "embedded",
                        ModStore.SafeName(dll.Name), Sanitize(res.Key));
                    var copied = res.Value != null && TryCopy(res.Value, dest);
                    report.Assets.Add(new MigrationAsset
                    {
                        Name = dll.Name + "!" + res.Key,
                        Kind = "embedded resource",
                        Size = res.Value != null && File.Exists(res.Value) ? new FileInfo(res.Value).Length : 0,
                        ExtractedPath = copied ? dest : null
                    });
                }
                foreach (var temp in dll.ExtractedResources.Values)
                {
                    try { File.Delete(temp); } catch { }
                }
                dll.ExtractedResources.Clear();
            }

            report.HasAssets = report.Assets.Count > 0;
            BuildFindings(report, modDlls);
            report.Title = !string.IsNullOrWhiteSpace(report.PluginInfo)
                ? modDlls.First(d => !string.IsNullOrWhiteSpace(d.PluginName)).PluginName
                : sourceName;
            report.Summary = BuildSummary(report);
            report.Verdict = BuildVerdict(report);
            report.MarkdownPath = Path.Combine(report.OutputDir, "report.md");
            var markdown = BuildMarkdown(report);
            File.WriteAllText(report.MarkdownPath, markdown, new UTF8Encoding(false));
            Json.Write(Path.Combine(report.OutputDir, "report.json"), report);
            BuildSkeleton(report, markdown);
            progress?.Report("Отчёт: " + report.MarkdownPath);
            return report;
        }
        finally
        {
            if (ownTemp)
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }
    }

    private static List<string> SafeFiles(string root)
    {
        try
        {
            return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch { return new List<string>(); }
    }

    private DllInfo? TryAnalyzeDll(string path)
    {
        try
        {
            using var asm = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { ReadSymbols = false });
            var module = asm.MainModule;
            var info = new DllInfo
            {
                Name = asm.Name.Name,
                Version = asm.Name.Version?.ToString() ?? ""
            };
            info.References = module.AssemblyReferences.Select(r => r.Name).Distinct().ToList();
            info.ReferencesAssemblyCSharp = info.References.Any(r => r.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase));
            info.IsHarmony = info.References.Any(r => r.Contains("Harmony", StringComparison.OrdinalIgnoreCase));
            info.IsNetwork = info.References.Any(r => NetworkMarkers.Any(m => r.Contains(m, StringComparison.OrdinalIgnoreCase))) ||
                             info.References.Any(r => r.Contains("Steam", StringComparison.OrdinalIgnoreCase));
            info.NetworkReferences = info.References
                .Where(r => NetworkMarkers.Any(m => r.Contains(m, StringComparison.OrdinalIgnoreCase)) ||
                           r.Contains("Steam", StringComparison.OrdinalIgnoreCase))
                .Distinct().ToList();

            foreach (var type in AllTypes(module.Types))
            {
                var typeAttrs = type.CustomAttributes;
                ParsePluginAttribute(typeAttrs, info);
                ParseHarmonyAttributes(typeAttrs, info);
                foreach (var method in type.Methods)
                {
                    ParseHarmonyAttributes(method.CustomAttributes, info);
                    if (method.HasBody)
                    {
                        foreach (var instr in method.Body.Instructions)
                        {
                            if (instr.OpCode == OpCodes.Call || instr.OpCode == OpCodes.Callvirt)
                            {
                                if (instr.Operand is MethodReference mr &&
                                    mr.DeclaringType?.FullName == "HarmonyLib.Harmony" &&
                                    mr.Name == "Patch")
                                    info.PatchCalls++;
                            }
                        }
                    }
                }
            }

            info.GameTypes = module.GetTypeReferences()
                .Where(t => t.Scope?.Name != null &&
                            t.Scope.Name.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.FullName)
                .Distinct().ToList();
            if (info.GameTypes.Count > 0) info.HasGameCode = true;

            info.GameMembers = module.GetMemberReferences()
                .Where(m => m.DeclaringType?.Scope?.Name != null &&
                            m.DeclaringType.Scope.Name.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase))
                .Select(m => (m.DeclaringType?.FullName ?? "?") + "::" + m.Name)
                .Distinct().ToList();

            foreach (var res in module.Resources.OfType<EmbeddedResource>())
            {
                info.EmbeddedResources.Add(res.Name);
                var safeName = Sanitize(res.Name);
                if (string.IsNullOrWhiteSpace(safeName)) continue;
                var temp = Path.Combine(Path.GetTempPath(), "dwcm-res-" + Guid.NewGuid().ToString("N"), safeName);
                Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                try
                {
                    using var s = res.GetResourceStream();
                    using var f = File.Create(temp);
                    s.CopyTo(f);
                    info.ExtractedResources[res.Name] = temp;
                }
                catch
                {
                    try { File.Delete(temp); } catch { }
                }
            }

            return info;
        }
        catch (Exception ex)
        {
            Log.Warn("Migration: cannot read " + path + ": " + ex.Message);
            return null;
        }
    }

    private static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var t in types)
        {
            yield return t;
            foreach (var n in AllTypes(t.NestedTypes)) yield return n;
        }
    }

    private static void ParsePluginAttribute(IEnumerable<CustomAttribute> attrs, DllInfo info)
    {
        foreach (var a in attrs)
        {
            if (a.AttributeType.FullName != "BepInEx.BepInPlugin") continue;
            info.IsPlugin = true;
            var args = a.ConstructorArguments;
            if (args.Count >= 1) info.PluginGuid = args[0].Value?.ToString() ?? "";
            if (args.Count >= 2) info.PluginName = args[1].Value?.ToString() ?? "";
            if (args.Count >= 3) info.PluginVersion = args[2].Value?.ToString() ?? "";
        }
    }

    private static void ParseHarmonyAttributes(IEnumerable<CustomAttribute> attrs, DllInfo info)
    {
        foreach (var a in attrs)
        {
            var type = a.AttributeType.FullName;
            if (type.StartsWith("HarmonyLib.Harmony", StringComparison.Ordinal))
            {
                info.IsHarmony = true;
                var bits = new List<string> { type.Replace("HarmonyLib.", "", StringComparison.Ordinal) };
                foreach (var arg in a.ConstructorArguments)
                    bits.Add(AttributeValue(arg));
                info.PatchTargets.Add(string.Join(" ", bits.Where(b => !string.IsNullOrWhiteSpace(b))));
            }
        }
    }

    private static string AttributeValue(CustomAttributeArgument arg)
    {
        if (arg.Value == null) return "";
        if (arg.Value is TypeReference tr) return tr.FullName;
        if (arg.Value is CustomAttributeArgument[] arr)
            return string.Join(",", arr.Select(AttributeValue));
        return arg.Value.ToString() ?? "";
    }

    private static void BuildFindings(MigrationReport report, List<DllInfo> dlls)
    {
        if (!report.HasDll)
        {
            report.Findings.Add(new MigrationFinding
            {
                Code = "MIG001", Severity = MigrationSeverity.Info,
                Title = "DLL не найден",
                Detail = "В архиве нет управляемого мода. Это может быть набор моделей/звуков/миссий."
            });
        }
        if (!string.IsNullOrWhiteSpace(report.PluginInfo))
            report.Findings.Add(new MigrationFinding
            {
                Code = "MIG002", Severity = MigrationSeverity.Info,
                Title = "BepInEx-плагин",
                Detail = "Найден: " + report.PluginInfo
            });
        if (report.HasHarmony)
            report.Findings.Add(new MigrationFinding
            {
                Code = "MIG010", Severity = MigrationSeverity.Blocker,
                Title = "Harmony-патчи",
                Detail = $"Найдено {report.Patches} патчей/вызовов. В 0.0.6 нет загрузки DLL и Harmony; код нужно переписывать вручную на Lua, если API вообще позволяет."
            });
        if (report.HasGameCode)
            report.Findings.Add(new MigrationFinding
            {
                Code = "MIG011", Severity = MigrationSeverity.Blocker,
                Title = "Использование внутренних классов игры",
                Detail = $"Ссылки на {report.GameTypeCount} типов из Assembly-CSharp. Lua-API 0.0.6 не даёт прямого доступа к этим классам."
            });
        if (report.HasNetwork)
            report.Findings.Add(new MigrationFinding
            {
                Code = "MIG012", Severity = MigrationSeverity.Blocker,
                Title = "Сеть / Steam",
                Detail = "Найдены сетевые/Steam-зависимости. В 0.0.6 у модов нет сети и Steam API; онлайн-мод автоматически не переносится."
            });
        if (report.HasAssets)
            report.Findings.Add(new MigrationFinding
            {
                Code = "MIG020", Severity = MigrationSeverity.Info,
                Title = "Извлекаемые файлы",
                Detail = $"Найдено {report.Assets.Count} файлов/ресурсов. Они скопированы в extracted/ как материал для Unity/DWSDK."
            });
        if (report.HasMissions)
            report.Findings.Add(new MigrationFinding
            {
                Code = "MIG021", Severity = MigrationSeverity.Warning,
                Title = "Миссии",
                Detail = "Найдены JSON-сценарии. Схему 0.0.5 → 0.0.6 нужно проверять отдельно; автоматический перенос не гарантирован."
            });
        if (report.ConfigKeys.Count > 0)
            report.Findings.Add(new MigrationFinding
            {
                Code = "MIG022", Severity = MigrationSeverity.Info,
                Title = "Конфигурация",
                Detail = "Извлечены ключи .cfg/.ini: " + string.Join(", ", report.ConfigKeys.Take(12))
            });

        var all = report.GameTypes.Concat(report.GameMembers).ToList();
        AddHint(report, all, "Camera|PlayerInput|MouseLook", "MIG030",
            "Камера/ввод", "В Lua-API 0.0.6 нет прямого доступа к камере и вводу Unity; поведение можно частично заменить только UI/событиями.");
        AddHint(report, all, "Wound|Physiology|Flesh|Ragdoll|Joint|Bone|Muscle", "MIG031",
            "Раны и физика", "В 0.0.6 API нет доступа к мышцам, костям и физике солдат. Такие моды требуют переписывания на стороне игры.");
        AddHint(report, all, "CombatBrain|Brain|NavMesh|Cover|Tactic|Squad", "MIG032",
            "AI", "Lua может спавнить и отдавать приказы (dw.actors.*), но не управлять внутренним AI/поиском укрытий.");
        AddHint(report, all, "Steam|Lobby|Network|Socket|Transport", "MIG033",
            "Онлайн", "Сетевой слой в 0.0.6 модам недоступен. Онлайн-мод нужно делать отдельным проектом с поддержкой со стороны игры.");
        AddHint(report, all, "Weapon|Gun|Rifle|Ammo|Ballistic", "MIG034",
            "Оружие", "Оружие можно сделать как контент DWSDK (JSON/модель/звук); код баллистики/поведения — только вручную.");
        AddHint(report, all, "Vehicle|Car|Wheel|Btr|M113|Drone", "MIG035",
            "Транспорт", "В 0.0.6 открыты только 4-колёсные машины; гусеницы, вертолёты и башни пока не поддерживаются.");
        AddHint(report, all, "UI|Hud|Canvas|Text|Menu", "MIG036",
            "Интерфейс", "В Lua есть dw.ui.notify/label/panel/bar, но не произвольный Unity UI.");
        AddHint(report, all, "Audio|Sound|Clip|Speaker", "MIG037",
            "Звук", "Звуки можно перенести как аудио-контент и играть через dw.audio.");
    }

    private static void AddHint(MigrationReport report, IEnumerable<string> source, string pattern, string code,
        string title, string detail)
    {
        if (!source.Any(x => System.Text.RegularExpressions.Regex.IsMatch(x, pattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))) return;
        if (report.Findings.Any(f => f.Code == code)) return;
        report.Findings.Add(new MigrationFinding
        {
            Code = code, Severity = MigrationSeverity.Warning, Title = title, Detail = detail
        });
    }

    private static string BuildVerdict(MigrationReport report)
    {
        if (report.HasNetwork) return "Не переносится: сетевой DLL-мод";
        if (report.HasHarmony || report.HasGameCode) return "Ручной порт: C#/Harmony";
        if (report.HasDll) return "Ручная проверка DLL";
        if (report.HasAssets) return "Частично: ассеты/конфиги";
        return "Недостаточно данных";
    }

    private static string BuildSummary(MigrationReport report)
    {
        if (report.HasNetwork)
            return "Это DLL-мод с сетевыми/Steam-зависимостями. В 0.0.6 нет загрузки DLL и сетевого API; автоматический перенос невозможен.";
        if (report.HasHarmony || report.HasGameCode)
            return "Код мода работает через внутренние классы игры и/или Harmony. В 0.0.6 их нельзя загрузить; Lua-API не даёт прямого эквивалента. Нужен ручной ремейк, ассеты можно использовать как исходники.";
        if (report.HasDll)
            return "DLL-мод без явных Harmony-патчей. Всё равно требует ручной проверки: 0.0.6 не загружает скомпилированный код.";
        if (report.HasAssets)
            return "Готового кода нет; файлы можно использовать как материал для DWSDK-мода. Нужна сборка в Unity 2022.3.22f1.";
        return "В архиве не найдено материала, который можно перенести автоматически.";
    }

    private static string BuildMarkdown(MigrationReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Миграция 0.0.5 → 0.0.6");
        sb.AppendLine();
        sb.AppendLine("**Источник:** `" + r.Source + "`  ");
        sb.AppendLine("**Вердикт:** **" + r.Verdict + "**  ");
        sb.AppendLine("**Создан:** " + r.CreatedAt.ToString("yyyy-MM-dd HH:mm"));
        sb.AppendLine();
        sb.AppendLine("## Итог");
        sb.AppendLine();
        sb.AppendLine(r.Summary);
        sb.AppendLine();
        sb.AppendLine("| Показатель | Значение |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| DLL | {r.Assemblies.Count} |");
        sb.AppendLine($"| Harmony-патчи/вызовы | {r.Patches} |");
        sb.AppendLine($"| Типов игры | {r.GameTypeCount} |");
        sb.AppendLine($"| Членов игры | {r.GameMemberCount} |");
        sb.AppendLine($"| Встроенных ресурсов | {r.EmbeddedResourceCount} |");
        sb.AppendLine($"| Файлов/ассетов | {r.Assets.Count} |");
        sb.AppendLine($"| Сеть/Steam | {(r.HasNetwork ? "да" : "нет")} |");
        sb.AppendLine();
        if (r.Findings.Count > 0)
        {
            sb.AppendLine("## Найдено");
            sb.AppendLine();
            foreach (var f in r.Findings)
                sb.AppendLine($"- **{f.SeverityText} — {f.Title}** ({f.Code}): {f.Detail}");
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(r.PluginInfo))
        {
            sb.AppendLine("## Плагин");
            sb.AppendLine();
            sb.AppendLine("```text");
            sb.AppendLine(r.PluginInfo);
            sb.AppendLine("```");
            sb.AppendLine();
        }
        if (r.Assemblies.Count > 0)
        {
            sb.AppendLine("## Сборки");
            sb.AppendLine();
            foreach (var a in r.Assemblies) sb.AppendLine("- " + a);
            sb.AppendLine();
        }
        if (r.HarmonyTargets.Count > 0)
        {
            sb.AppendLine("## Harmony-цели");
            sb.AppendLine();
            foreach (var x in r.HarmonyTargets.Take(80)) sb.AppendLine("- `" + x + "`");
            sb.AppendLine();
        }
        if (r.GameTypes.Count > 0)
        {
            sb.AppendLine("## Типы игры");
            sb.AppendLine();
            foreach (var x in r.GameTypes.Take(80)) sb.AppendLine("- `" + x + "`");
            sb.AppendLine();
        }
        if (r.GameMembers.Count > 0)
        {
            sb.AppendLine("## Члены игры (первые 120)");
            sb.AppendLine();
            foreach (var x in r.GameMembers.Take(120)) sb.AppendLine("- `" + x + "`");
            sb.AppendLine();
        }
        if (r.NetworkReferences.Count > 0)
        {
            sb.AppendLine("## Сеть / Steam");
            sb.AppendLine();
            foreach (var x in r.NetworkReferences) sb.AppendLine("- `" + x + "`");
            sb.AppendLine();
        }
        if (r.Assets.Count > 0)
        {
            sb.AppendLine("## Извлечённые файлы");
            sb.AppendLine();
            sb.AppendLine("| Файл | Тип | Размер |");
            sb.AppendLine("|---|---|---:|");
            foreach (var a in r.Assets.Take(200))
                sb.AppendLine($"| `{a.Name}` | {a.Kind} | {a.Size} |");
            sb.AppendLine();
        }
        if (r.ConfigKeys.Count > 0)
        {
            sb.AppendLine("## Конфигурация");
            sb.AppendLine();
            foreach (var x in r.ConfigKeys.Take(80)) sb.AppendLine("- `" + x + "`");
            sb.AppendLine();
        }
        sb.AppendLine("## Что делать дальше");
        sb.AppendLine();
        sb.AppendLine("1. **Не загружайте DLL в 0.0.6** — игра этого не умеет, а `.dwm` не принимает скомпилированный код.");
        sb.AppendLine("2. Откройте **DWSDK 0.2.0** в **Unity 2022.3.22f1**.");
        sb.AppendLine("3. Перенесите из `extracted/` только те модели, звуки и текстуры, на которые у вас есть права.");
        sb.AppendLine("4. Перепишите логику на **Lua**; используйте найденные ниже подсказки. Для Harmony-патчей эквивалента может не быть.");
        sb.AppendLine("5. Соберите `.dwm` через **Build & Test → Build the .dwm file** и проверьте игру.");
        sb.AppendLine();
        sb.AppendLine("## Ограничения 0.0.6");
        sb.AppendLine();
        sb.AppendLine("- Нет DLL и C#-кода.");
        sb.AppendLine("- Нет доступа к внутренним классам игры; Lua работает в песочнице.");
        sb.AppendLine("- Нет сети/файлов; онлайн-моды не переносятся.");
        sb.AppendLine("- Только 4-колёсные машины, без гусениц/вертолётов/турелей.");
        sb.AppendLine("- Персонажи без собственного скелета/анимаций.");
        sb.AppendLine();
        sb.AppendLine("_Отчёт создан DWCM Migration Analyzer. Это анализ, а не готовый `.dwm`._");
        return sb.ToString();
    }

    private static string[] InferContentTypes(MigrationReport r)
    {
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (r.Assets.Any(a => a.Kind == "audio")) types.Add("audio");
        var evidence = string.Join(" ", r.GameTypes.Concat(r.GameMembers));
        if (evidence.Contains("Weapon", StringComparison.OrdinalIgnoreCase) ||
            evidence.Contains("Gun", StringComparison.OrdinalIgnoreCase)) types.Add("weapon");
        if (evidence.Contains("Vehicle", StringComparison.OrdinalIgnoreCase)) types.Add("vehicle");
        if (evidence.Contains("Character", StringComparison.OrdinalIgnoreCase) ||
            evidence.Contains("Uniform", StringComparison.OrdinalIgnoreCase)) types.Add("character");
        if (evidence.Contains("Map", StringComparison.OrdinalIgnoreCase)) types.Add("map");
        if (evidence.Contains("Prop", StringComparison.OrdinalIgnoreCase)) types.Add("prop");
        if (r.HasMissions) types.Add("mission");
        return types.OrderBy(x => x).ToArray();
    }

    private static void BuildSkeleton(MigrationReport r, string markdown)
    {
        var dir = r.SkeletonDir;
        Directory.CreateDirectory(Path.Combine(dir, "content"));
        Directory.CreateDirectory(Path.Combine(dir, "localization"));
        Directory.CreateDirectory(Path.Combine(dir, "scripts"));
        Directory.CreateDirectory(Path.Combine(dir, "assets"));
        var id = new string(r.Title.ToLowerInvariant()
            .Select(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '-' or '_' or '.' ? c : '-')
            .ToArray()).Trim('-');
        while (id.Contains("--")) id = id.Replace("--", "-");
        if (id.Length < 3) id = "migrated.mod";
        var manifest = new
        {
            format = "dummywar.mod",
            formatVersion = 1,
            id = id,
            name = r.Title,
            author = "unknown",
            version = "0.0.1",
            sdkVersion = "0.2.0",
            apiVersion = "1.1.0",
            gameVersionRange = ">=0.0.6 <0.1.0",
            unityVersion = "2022.3.22f1",
            contentBuildTarget = "StandaloneWindows64",
            description = "DWSDK skeleton generated by DWCM migration analyzer. Fill content and scripts.",
            contentTypes = InferContentTypes(r),
            contentIndex = "content/index.json",
            entrypoints = new { runtime = Array.Empty<string>() },
            dependencies = Array.Empty<string>(),
            optionalDependencies = Array.Empty<string>(),
            conflicts = Array.Empty<string>(),
            requestedCapabilities = Array.Empty<string>(),
            networkPolicy = "singleplayer",
            bundles = Array.Empty<object>(),
            license = "CC0-1.0"
        };
        Json.Write(Path.Combine(dir, "manifest.json"), manifest);
        Json.Write(Path.Combine(dir, "content", "index.json"), new { schemaVersion = 1, entries = Array.Empty<object>() });
        Json.Write(Path.Combine(dir, "localization", "en.json"), new Dictionary<string, string>
        {
            ["mod.name"] = r.Title,
            ["mod.description"] = "Migrated from a DummyWar 0.0.5 mod. Fill in content and scripts."
        });
        Json.Write(Path.Combine(dir, "localization", "ru.json"), new Dictionary<string, string>
        {
            ["mod.name"] = r.Title,
            ["mod.description"] = "Перенесено из мода DummyWar 0.0.5. Заполните контент и скрипты."
        });
        File.WriteAllText(Path.Combine(dir, "scripts", "README.md"),
            "# Lua scripts\n\n0.0.6 does not load C#. Recreate the behaviour in Lua using the DWSDK API, then add scripts to manifest.json entrypoints.runtime.\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "assets", "README.md"),
            "Put the models/audio/textures that you have the right to reuse here, then import them into Unity 2022.3.22f1 and build them with DWSDK.\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "README.md"),
            "# DWSDK migration skeleton\n\nThis folder is a starting point, not a Unity project and not a built .dwm.\n\n1. Open DWSDK 0.2.0 in Unity 2022.3.22f1.\n2. Import the files from `assets/` and create the required prefabs (weapon/vehicle/character/map/prop).\n3. Fill `content/index.json`, definitions and localization.\n4. Rewrite the behaviour from `MIGRATION.md` in Lua.\n5. Add scripts and capabilities to `manifest.json`.\n6. Build with Build & Test -> Build the .dwm file.\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "MIGRATION.md"), markdown, new UTF8Encoding(false));
    }

    private static string AssetKind(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".wav" or ".ogg" or ".mp3" or ".flac") return "audio";
        if (ext is ".png" or ".jpg" or ".jpeg" or ".tga" or ".dds" or ".psd") return "image";
        if (ext is ".bundle" or ".unity3d") return "Unity asset bundle";
        if (ext is ".cfg" or ".ini") return "config";
        if (ext is ".json") return "json";
        if (ext is ".txt" or ".md") return "text";
        return ext.TrimStart('.');
    }

    private static void ReadConfigKeys(string path, List<string> keys)
    {
        try
        {
            foreach (var line in File.ReadLines(path).Take(2000))
            {
                var t = line.Trim();
                if (t.Length == 0 || t[0] is '#' or ';' or '[') continue;
                var eq = t.IndexOf('=');
                if (eq > 0) keys.Add(t[..eq].Trim());
                if (keys.Count >= 200) break;
            }
        }
        catch { }
    }

    private static string Sanitize(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => bad.Contains(c) || c == '\\' || c == '/' ? '_' : c).ToArray());
        return s.Length > 160 ? s[..160] : s;
    }

    private static bool TryCopy(string source, string dest)
    {
        try
        {
            var fi = new FileInfo(source);
            if (fi.Length > 256L * 1024 * 1024) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(source, dest, true);
            return true;
        }
        catch { return false; }
    }

    private sealed class DllInfo
    {
        public string Name = "";
        public string Version = "";
        public string PluginGuid = "";
        public string PluginName = "";
        public string PluginVersion = "";
        public bool IsPlugin;
        public bool IsHarmony;
        public bool IsNetwork;
        public bool HasGameCode;
        public bool ReferencesAssemblyCSharp;
        public int PatchCalls;
        public List<string> References = new();
        public List<string> GameTypes = new();
        public List<string> GameMembers = new();
        public List<string> PatchTargets = new();
        public List<string> NetworkReferences = new();
        public List<string> EmbeddedResources = new();
        public Dictionary<string, string> ExtractedResources = new(StringComparer.OrdinalIgnoreCase);
    }
}
