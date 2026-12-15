using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using DWCM.Core;

namespace DWCM.SelfTest;

public static class MissionTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private const string Sample = """
    {
      "Map": "SummerSteppe",
      "Name": "Тестовая миссия",
      "NextGroup": 3,
      "NextId": 10,
      "Entries": [
        { "Id": 1, "Kind": 0, "Team": 1, "Role": 9, "Name": "Sgt. Test", "Primary": "ak105", "At": { "x": 1.0, "y": 0.0, "z": -2.0 } },
        { "Id": 2, "Kind": 1, "Team": 1, "Name": "Battle tank", "Vehicle": "tank", "At": { "x": 2.0, "y": 0.0, "z": -3.0 } },
        { "Id": 3, "Kind": 2, "Team": 1, "Name": "Supplies", "At": { "x": 3.0, "y": 0.0, "z": -4.0 } }
      ],
      "Briefing": "Краткий брифинг.\nВторая строка.",
      "Objective": "Удержать плацдарм.",
      "Win": 1,
      "Player": 1,
      "SkyWeather": "rain"
    }
    """;

    private static string SampleNamed(string name) => Sample.Replace("\"Name\": \"Тестовая миссия\"", "\"Name\": \"" + name + "\"");

    private static void WriteZip(string path, params (string name, string text)[] entries)
    {
        using var fs = File.Create(path);
        using var za = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            using var s = za.CreateEntry(name).Open();
            var bytes = Utf8NoBom.GetBytes(text);
            s.Write(bytes, 0, bytes.Length);
        }
    }

    public static void Run(Action<string, bool, string?> report)
    {
        var root = Path.Combine(Path.GetTempPath(), "dwcm-mission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var appDir = Path.Combine(root, "app");
        var missionsDir = Path.Combine(root, "docs", "DummyWar", "Missions");
        var paths = new AppPaths(appDir, missionsDir);
        var inspector = new ArchiveInspector(paths);

        try
        {
            // 1. A real-format mission exported as a loose .json.
            var loose = Path.Combine(root, "2f90deaa87762289.json");
            File.WriteAllText(loose, Sample, Utf8NoBom);
            var i1 = inspector.Inspect(loose);
            report("Loose mission JSON classified as mission", i1.Kind == ContentKind.Mission, i1.Kind + " / " + i1.Reason);
            var m1 = i1.Missions.FirstOrDefault();
            report("Mission title read from Name", m1?.Title == "Тестовая миссия", m1?.Title);
            report("Mission map read", m1?.Map == "SummerSteppe", m1?.Map);
            report("Mission unit counts (1/1/1)", m1 != null && m1.Soldiers == 1 && m1.Vehicles == 1 && m1.Objects == 1,
                m1 == null ? "null" : $"{m1.Soldiers}/{m1.Vehicles}/{m1.Objects}");
            report("Mission briefing read", m1?.Briefing.StartsWith("Краткий брифинг", StringComparison.Ordinal) == true, m1?.Briefing);
            report("Inspected title uses mission Name", i1.SuggestedTitle == "Тестовая миссия", i1.SuggestedTitle);

            // 2. Missing Name falls back to the file name.
            var noName = Path.Combine(root, "Безымянная миссия.json");
            File.WriteAllText(noName, Sample.Replace("\"Name\": \"Тестовая миссия\",", ""), Utf8NoBom);
            var i2 = inspector.Inspect(noName);
            report("Mission without Name falls back to file name", i2.Kind == ContentKind.Mission && i2.SuggestedTitle == "Безымянная миссия", i2.SuggestedTitle + " / " + i2.Reason);

            // 3. UTF-8 with BOM must parse too.
            var bom = Path.Combine(root, "bom.json");
            File.WriteAllBytes(bom, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Utf8NoBom.GetBytes(Sample)).ToArray());
            var i3 = inspector.Inspect(bom);
            report("Mission JSON with UTF-8 BOM accepted", i3.Kind == ContentKind.Mission && i3.Missions.Count == 1 && i3.Missions[0].Title == "Тестовая миссия", i3.Kind + " / " + i3.Reason);

            // 4. A renamed mission (wrong extension) is still recognized by its content.
            var renamed = Path.Combine(root, "mission_download.txt");
            File.WriteAllText(renamed, Sample, Utf8NoBom);
            var i4 = inspector.Inspect(renamed);
            report("Renamed mission file recognized by content", i4.Kind == ContentKind.Mission, i4.Kind + " / " + i4.Reason);

            // 5. Ordinary JSON is not a mission and the reason is clear.
            var modJson = Path.Combine(root, "mod.json");
            File.WriteAllText(modJson, "{\"id\":\"some.mod\",\"version\":\"1.0.0\"}", Utf8NoBom);
            var i5 = inspector.Inspect(modJson);
            report("Ordinary JSON rejected as not a mission", i5.Kind == ContentKind.Unknown && i5.Reason.Contains("не миссия", StringComparison.OrdinalIgnoreCase), i5.Kind + " / " + i5.Reason);

            // 6. Broken JSON gives a readable error instead of crashing.
            var broken = Path.Combine(root, "broken.json");
            File.WriteAllText(broken, "{ \"Map\": \"SummerSteppe\", \"Entries\": [ ", Utf8NoBom);
            var i6 = inspector.Inspect(broken);
            report("Broken mission JSON rejected gracefully", i6.Kind == ContentKind.Unknown && i6.Reason.Contains("JSON повреждён", StringComparison.OrdinalIgnoreCase), i6.Kind + " / " + i6.Reason);

            // 7. Mission-looking JSON with an unrelated entry shape is rejected.
            var fake = Path.Combine(root, "fake_mission.json");
            File.WriteAllText(fake, "{\"Map\":\"SummerSteppe\",\"NextId\":5,\"Entries\":[{\"foo\":1,\"bar\":2}]}", Utf8NoBom);
            var i7 = inspector.Inspect(fake);
            report("JSON with Map/Entries but alien entries is rejected", i7.Kind == ContentKind.Unknown, i7.Kind + " / " + i7.Reason);

            // 8. ZIP with a mission inside a folder.
            var zipOne = Path.Combine(root, "mission_pack.zip");
            WriteZip(zipOne, ("My Missions/op eagle.json", Sample), ("readme.txt", "hello"));
            var i8 = inspector.Inspect(zipOne);
            report("ZIP with mission JSON classified as mission", i8.Kind == ContentKind.Mission && i8.Missions.Count == 1 && i8.Missions[0].Title == "Тестовая миссия",
                i8.Kind + " / " + i8.Reason);
            report("ZIP mission remembers entry path", i8.Missions.FirstOrDefault()?.SourceEntry == "My Missions/op eagle.json", i8.Missions.FirstOrDefault()?.SourceEntry);

            // 9. ZIP with two missions + a non-mission JSON.
            var zipTwo = Path.Combine(root, "two_missions.zip");
            WriteZip(zipTwo,
                ("a.json", SampleNamed("Первая миссия")),
                ("sub/b.json", SampleNamed("Вторая миссия")),
                ("notes.json", "{\"hello\":\"world\"}"));
            var i9 = inspector.Inspect(zipTwo);
            report("ZIP with two missions recognized", i9.Kind == ContentKind.Mission && i9.Missions.Count == 2, i9.Kind + " / " + i9.Missions.Count + " / " + i9.Reason);
            report("Non-mission JSON in mission ZIP skipped", i9.Missions.All(m => m.Title != "notes"), string.Join(",", i9.Missions.Select(m => m.Title)));

            // 10. ZIP with only unrelated JSON is not a mission.
            var zipJunk = Path.Combine(root, "junk_json.zip");
            WriteZip(zipJunk, ("manifest.json", "{\"id\":\"x\"}"), ("data/config.json", "{\"a\":1}"));
            var i10 = inspector.Inspect(zipJunk);
            report("ZIP with unrelated JSON is not a mission", i10.Kind == ContentKind.Unknown, i10.Kind + " / " + i10.Reason);

            // 11. Zip-slip entry is refused before anything is extracted.
            var zipEvil = Path.Combine(root, "evil_mission.zip");
            WriteZip(zipEvil, ("../evil.json", Sample));
            var i11 = inspector.Inspect(zipEvil);
            report("Mission ZIP with traversal path refused", i11.Kind == ContentKind.Unknown, i11.Kind + " / " + i11.Reason);

            // 12. Install flow (AppServices.InstallArchive) works for a loose JSON without any 0.0.5 build.
            var services = new AppServices(paths);
            var installed = services.InstallArchive(loose, null, null);
            report("Loose mission installed through InstallArchive", installed.Kind == ContentKind.Mission && installed.Title == "Тестовая миссия",
                installed.Kind + " / " + installed.Title);
            var expected = Path.Combine(missionsDir, "Тестовая миссия.json");
            report("Mission copied to Documents\\DummyWar\\Missions under its title", File.Exists(expected), expected);
            var list1 = services.Missions.All();
            report("Installed mission listed", list1.Count == 1 && list1[0].Title == "Тестовая миссия", string.Join(";", list1.Select(m => m.Title)));
            report("Installed mission keeps stats", list1.Count == 1 && list1[0].Soldiers == 1 && list1[0].Vehicles == 1 && list1[0].Objects == 1 && list1[0].Map == "SummerSteppe",
                list1.FirstOrDefault()?.Summary);

            // 13. Reinstall replaces in place (no duplicate) and keeps a backup of the old file.
            var changed = Sample.Replace("Краткий брифинг.", "Обновлённый брифинг.");
            var v2 = Path.Combine(root, "update.json");
            File.WriteAllText(v2, changed, Utf8NoBom);
            services.InstallArchive(v2, null, null);
            var list2 = services.Missions.All();
            report("Reinstall does not duplicate mission", list2.Count == 1, "count=" + list2.Count);
            var backupsRoot = Path.Combine(paths.BackupsDir, "missions");
            var backups = Directory.Exists(backupsRoot) ? Directory.GetFiles(backupsRoot, "*.json", SearchOption.AllDirectories) : Array.Empty<string>();
            report("Replaced mission backed up", backups.Length >= 1, backupsRoot);
            report("Reinstalled mission updated", list2.Count == 1 && list2[0].Briefing.StartsWith("Обновлённый", StringComparison.Ordinal), list2.FirstOrDefault()?.Briefing);

            // 14. Install all missions from a ZIP.
            services.InstallArchive(zipTwo, null, null);
            var list3 = services.Missions.All();
            report("ZIP missions installed", list3.Count == 3 && list3.Any(m => m.Title == "Первая миссия") && list3.Any(m => m.Title == "Вторая миссия"),
                string.Join(";", list3.Select(m => m.Title)));
            report("ZIP install does not copy non-mission JSON", !File.Exists(Path.Combine(missionsDir, "notes.json")), null);

            // 15. Remove deletes only the mission file; a path outside the missions folder is refused.
            var first = list3.First(m => m.Title == "Первая миссия");
            services.RemoveMission(first);
            report("RemoveMission deletes the file", !File.Exists(first.FilePath), first.FilePath);
            report("Other missions stay after removal", services.Missions.All().Count == 2, "count=" + services.Missions.All().Count);
            var outside = Path.Combine(root, "outside.json");
            File.WriteAllText(outside, Sample, Utf8NoBom);
            var refused = false;
            try { services.RemoveMission(new MissionInfo { Title = "outside", FilePath = outside }); }
            catch (InvalidOperationException) { refused = true; }
            report("RemoveMission refuses file outside missions folder", refused && File.Exists(outside), null);
            var traversalRefused = false;
            try { services.RemoveMission(new MissionInfo { Title = "traversal", FilePath = Path.Combine(missionsDir, "..", "..", "outside.json") }); }
            catch (InvalidOperationException) { traversalRefused = true; }
            report("RemoveMission refuses .. traversal", traversalRefused && File.Exists(outside), null);

            // 16. Unsafe title cannot escape the folder.
            var tricky = Path.Combine(root, "tricky.json");
            const string trickyTitle = "../..//evil:name?";
            File.WriteAllText(tricky, SampleNamed(trickyTitle), Utf8NoBom);
            var i16 = inspector.Inspect(tricky);
            report("Tricky mission title still classified", i16.Kind == ContentKind.Mission, i16.Kind + " / " + i16.Reason);
            services.InstallArchive(tricky, null, null);
            var evilOutside = Path.Combine(root, "evil_name_.json");
            report("Tricky title cannot write outside missions folder", !File.Exists(evilOutside) && services.Missions.All().Any(m => m.Title == trickyTitle),
                string.Join(";", services.Missions.All().Select(m => m.FileName)) + " existsOutside=" + File.Exists(evilOutside));
            var names = services.Missions.All().Select(m => m.FileName).ToList();
            report("Installed mission file name is a plain file in missions dir", names.All(n => !n.Contains('/') && !n.Contains('\\') && !n.Contains(':')), string.Join(";", names));

            // 17. Map compatibility: DummyWar 0.0.6 has only SummerSteppe ("Fields of Sorrow").
            report("Map info: SummerSteppe is the 0.0.6 map (Fields of Sorrow)",
                MissionMaps.IsModernCompatible("SummerSteppe") && !MissionMaps.IsLegacyOnly("SummerSteppe") && MissionMaps.DisplayName("SummerSteppe") == "Fields of Sorrow",
                MissionMaps.Describe("SummerSteppe"));
            report("Map info: EasternBattle/DeadGround/CombatZone are 0.0.5-only",
                !MissionMaps.IsModernCompatible("EasternBattle") && MissionMaps.IsLegacyOnly("EasternBattle") &&
                !MissionMaps.IsModernCompatible("DeadGround") && MissionMaps.IsLegacyOnly("DeadGround") &&
                !MissionMaps.IsModernCompatible("CombatZone") && MissionMaps.IsLegacyOnly("CombatZone"),
                MissionMaps.Describe("EasternBattle") + " / " + MissionMaps.Describe("DeadGround") + " / " + MissionMaps.Describe("CombatZone"));
            report("Map info: unknown map is neither 0.0.6 nor 0.0.5", !MissionMaps.IsModernCompatible("SomeModMap") && !MissionMaps.IsLegacyOnly("SomeModMap") && !MissionMaps.IsKnown("SomeModMap"), MissionMaps.Describe("SomeModMap"));

            var legacyJson = Sample.Replace("\"Map\": \"SummerSteppe\"", "\"Map\": \"EasternBattle\"").Replace("Тестовая миссия", "Старая карта");
            var legacy = Path.Combine(root, "legacy_eastern.json");
            File.WriteAllText(legacy, legacyJson, Utf8NoBom);
            var iLegacy = inspector.Inspect(legacy);
            report("Legacy-map mission still classified as mission", iLegacy.Kind == ContentKind.Mission && iLegacy.Missions.Count == 1 && iLegacy.Missions[0].Map == "EasternBattle", iLegacy.Kind + " / " + iLegacy.Reason);
            report("Legacy-map mission flagged as not for 0.0.6", iLegacy.Missions.Count == 1 && !MissionMaps.IsModernCompatible(iLegacy.Missions[0].Map) && iLegacy.Reason.Contains("0.0.6", StringComparison.Ordinal), iLegacy.Reason);
            report("Mission summary shows human map name", iLegacy.Missions.Count == 1 && iLegacy.Missions[0].Summary.Contains("Eastern Battle", StringComparison.Ordinal), iLegacy.Missions.FirstOrDefault()?.Summary);

            // 18. RemapMap changes only Map, every other field stays intact.
            var legacyBytes = Utf8NoBom.GetBytes(legacyJson);
            var remapOk = MissionFile.RemapMap(legacyBytes, MissionMaps.ModernMap, out var remappedBytes, out var remapError);
            report("RemapMap succeeds", remapOk && remappedBytes.Length > 0, remapError);
            MissionFile.TryParse(remappedBytes, "x", out var remappedMission, out var remappedParseError);
            report("Remapped mission is a SummerSteppe mission with same title and stats",
                remappedMission != null && remappedMission.Map == "SummerSteppe" && remappedMission.Title == "Старая карта" &&
                remappedMission.Soldiers == 1 && remappedMission.Vehicles == 1 && remappedMission.Objects == 1 &&
                remappedMission.Briefing.StartsWith("Краткий брифинг", StringComparison.Ordinal),
                remappedParseError + " / " + remappedMission?.Summary);
            var beforeNode = JsonNode.Parse(legacyJson)!.AsObject();
            var afterNode = JsonNode.Parse(Encoding.UTF8.GetString(remappedBytes))!.AsObject();
            beforeNode.Remove("Map");
            afterNode.Remove("Map");
            report("RemapMap keeps all other fields byte-for-value (entries, coords, briefing)", JsonNode.DeepEquals(beforeNode, afterNode), null);
            report("RemapMap refuses empty map", !MissionFile.RemapMap(legacyBytes, "  ", out _, out _), null);

            // 19. Install as-is keeps the legacy map; install with adapt writes SummerSteppe.
            services.InstallArchive(legacy, null, null);
            report("Legacy-map mission installed as-is without adapt", services.Missions.All().Any(m => m.Title == "Старая карта" && m.Map == "EasternBattle"), null);
            services.RemoveMission(services.Missions.All().First(m => m.Title == "Старая карта"));
            services.InstallArchive(legacy, null, null, null, "local", adaptMissionsForModern: true);
            var adaptedEntry = services.Missions.All().FirstOrDefault(m => m.Title == "Старая карта");
            report("Install with adaptMissionsForModern stores mission on SummerSteppe", adaptedEntry != null && adaptedEntry.Map == "SummerSteppe" && adaptedEntry.Soldiers == 1 && adaptedEntry.Vehicles == 1 && adaptedEntry.Objects == 1, adaptedEntry?.Map);
            services.RemoveMission(adaptedEntry!);

            // 20. AdaptMissionForModern rewrites an installed mission in place and backs up the old file.
            services.InstallArchive(legacy, null, null);
            var legacyEntry = services.Missions.All().First(m => m.Title == "Старая карта");
            var adaptedNow = services.AdaptMissionForModern(legacyEntry);
            report("AdaptMissionForModern remaps installed file in place",
                adaptedNow.Map == "SummerSteppe" && adaptedNow.Title == "Старая карта" &&
                services.Missions.All().First(m => m.Title == "Старая карта").Map == "SummerSteppe",
                adaptedNow.Map + " / " + adaptedNow.Title);
            var backupsRoot20 = Path.Combine(paths.BackupsDir, "missions");
            var backupFile = Directory.Exists(backupsRoot20) ? Directory.GetFiles(backupsRoot20, "Старая карта.json", SearchOption.AllDirectories).FirstOrDefault() : null;
            var backupMission = backupFile != null ? MissionFile.FromDisk(backupFile, out _) : null;
            report("AdaptMissionForModern backs up the original EasternBattle file", backupMission != null && backupMission.Map == "EasternBattle", backupFile);
            report("Adapted mission still readable with full stats", adaptedNow.Soldiers == 1 && adaptedNow.Vehicles == 1 && adaptedNow.Objects == 1 && adaptedNow.Briefing.StartsWith("Краткий брифинг", StringComparison.Ordinal), adaptedNow.Summary);
            var secondAdapt = services.AdaptMissionForModern(services.Missions.All().First(m => m.Title == "Старая карта"));
            report("Re-adapting an already adapted mission is a harmless no-op", secondAdapt.Map == "SummerSteppe" && services.Missions.All().First(m => m.Title == "Старая карта").Map == "SummerSteppe", secondAdapt.Map);

            // 21. Source-level player-start fix: DummyWar 0.0.6 starts in observer mode if Player is a vehicle passenger.
            var insideJson = Sample.Replace("\"Primary\": \"ak105\", \"At\"", "\"Primary\": \"ak105\", \"Ride\": 2, \"Seat\": 0, \"At\"");
            report("Fixture: Player entry is a passenger of the tank", insideJson.Contains("\"Ride\": 2, \"Seat\": 0", StringComparison.Ordinal) && insideJson.Contains("\"Name\": \"Sgt. Test\"", StringComparison.Ordinal), null);
            var insideBytes = Utf8NoBom.GetBytes(insideJson);
            var normOk = MissionFile.NormalizePlayerToFoot(insideBytes, out var normalizedBytes, out var normChanged, out var normError);
            report("NormalizePlayerToFoot succeeds and reports the passenger", normOk && normChanged && normalizedBytes.Length > 0, normError);
            report("Normalized mission still parses with same title/map/stats",
                MissionFile.TryParse(normalizedBytes, "x", out var normMission, out var normParseError) && normMission != null &&
                normMission.Title == "Тестовая миссия" && normMission.Map == "SummerSteppe" && normMission.Soldiers == 1 && normMission.Vehicles == 1 && normMission.Objects == 1,
                normParseError + " / " + normMission?.Summary);
            var beforeP = JsonNode.Parse(insideJson)!.AsObject();
            var afterP = JsonNode.Parse(Encoding.UTF8.GetString(normalizedBytes))!.AsObject();
            var pb = beforeP["Entries"]!.AsArray().First(e => (int?)e!["Id"] == 1)!.AsObject();
            var pa = afterP["Entries"]!.AsArray().First(e => (int?)e!["Id"] == 1)!.AsObject();
            report("Player Ride/Seat are cleared to -1 (on foot)", (int?)pa["Ride"] == -1 && (int?)pa["Seat"] == -1, "Ride=" + pa["Ride"] + " Seat=" + pa["Seat"]);
            report("Player Id/Name/Team/Role/weapons/position unchanged", (int?)pa["Id"] == 1 && (string?)pa["Name"] == "Sgt. Test" && (int?)pa["Team"] == 1 && (int?)pa["Role"] == 9 && (string?)pa["Primary"] == "ak105" && JsonNode.DeepEquals(pa["At"], pb["At"]), pa.ToJsonString());
            pb.Remove("Ride"); pb.Remove("Seat"); pa.Remove("Ride"); pa.Remove("Seat");
            report("Only player Ride/Seat changed; vehicle, other entries, briefing, coords intact", JsonNode.DeepEquals(beforeP, afterP), null);
            report("Tank entry keeps its other crew/vehicle data", (int?)afterP["Entries"]!.AsArray().First(e => (int?)e!["Id"] == 2)!["Kind"] == 1 && (string?)afterP["Entries"]!.AsArray().First(e => (int?)e!["Id"] == 2)!["Vehicle"] == "tank", null);
            var footBytes = Utf8NoBom.GetBytes(Sample);
            report("NormalizePlayerToFoot leaves an on-foot player's bytes untouched", MissionFile.NormalizePlayerToFoot(footBytes, out var sameBytes, out var sameChanged, out _) && !sameChanged && sameBytes.SequenceEqual(footBytes), null);
            report("NormalizePlayerToFoot is idempotent", MissionFile.NormalizePlayerToFoot(normalizedBytes, out var againBytes, out var againChanged, out _) && !againChanged && againBytes.SequenceEqual(normalizedBytes), null);
            var junkOk = MissionFile.NormalizePlayerToFoot(Utf8NoBom.GetBytes("{ broken"), out _, out _, out _);
            report("NormalizePlayerToFoot rejects broken JSON gracefully", !junkOk, null);

            // 22. Install pipeline fixes a passenger-player automatically.
            var passengerTitle = "Пассажир БТР";
            var passengerFile = Path.Combine(root, "passenger.json");
            File.WriteAllText(passengerFile, SampleNamed(passengerTitle).Replace("\"Primary\": \"ak105\", \"At\"", "\"Primary\": \"ak105\", \"Ride\": 2, \"Seat\": 0, \"At\""), Utf8NoBom);
            var instPassenger = services.InstallArchive(passengerFile, null, null);
            var passengerOnDisk = Path.Combine(missionsDir, passengerTitle + ".json");
            var diskPassenger = JsonNode.Parse(File.ReadAllText(passengerOnDisk, Encoding.UTF8))!.AsObject();
            var diskPlayer = diskPassenger["Entries"]!.AsArray().First(e => (int?)e!["Id"] == 1)!;
            report("Installing a mission with a passenger Player puts him on foot on disk", instPassenger.Title == passengerTitle && File.Exists(passengerOnDisk) && (int?)diskPlayer["Ride"] == -1 && (int?)diskPlayer["Seat"] == -1 && (string?)diskPlayer["Name"] == "Sgt. Test", "Ride=" + diskPlayer["Ride"] + " Seat=" + diskPlayer["Seat"]);
            report("Installed passenger mission keeps vehicle and stats", services.Missions.All().Any(m => m.Title == passengerTitle && m.Soldiers == 1 && m.Vehicles == 1 && m.Objects == 1), null);

            // 23. Existing missions on disk are repaired at the source (store method and AppServices startup), with backup.
            var manualTitle = "Ручной пассажир";
            var manualPath = Path.Combine(missionsDir, manualTitle + ".json");
            File.WriteAllBytes(manualPath, Utf8NoBom.GetBytes(SampleNamed(manualTitle).Replace("\"Primary\": \"ak105\", \"At\"", "\"Primary\": \"ak105\", \"Ride\": 2, \"Seat\": 0, \"At\"")));
            var repairedTitles = services.RepairMissionPlayers();
            var manualAfter = JsonNode.Parse(File.ReadAllText(manualPath, Encoding.UTF8))!.AsObject()["Entries"]!.AsArray().First(e => (int?)e!["Id"] == 1)!;
            report("RepairMissionPlayers finds and repairs an already installed passenger mission", repairedTitles.Contains(manualTitle) && (int?)manualAfter["Ride"] == -1 && (int?)manualAfter["Seat"] == -1, string.Join(",", repairedTitles));
            var manualBackup = Directory.GetFiles(Path.Combine(paths.BackupsDir, "missions"), manualTitle + ".json", SearchOption.AllDirectories).FirstOrDefault();
            var backupNode = manualBackup != null ? JsonNode.Parse(File.ReadAllText(manualBackup, Encoding.UTF8))!.AsObject() : null;
            report("Repair keeps original passenger mission in backups", backupNode != null && (int?)backupNode["Entries"]!.AsArray().First(e => (int?)e!["Id"] == 1)!["Ride"] == 2, manualBackup);
            var secondRepair = services.RepairMissionPlayers();
            report("Second repair is a no-op", secondRepair.Count == 0, string.Join(",", secondRepair));

            var autoTitle = "Автостарт пассажира";
            var autoPath = Path.Combine(missionsDir, autoTitle + ".json");
            File.WriteAllBytes(autoPath, Utf8NoBom.GetBytes(SampleNamed(autoTitle).Replace("\"Primary\": \"ak105\", \"At\"", "\"Primary\": \"ak105\", \"Ride\": 2, \"Seat\": 0, \"At\"")));
            var services2 = new AppServices(paths);
            var autoAfter = JsonNode.Parse(File.ReadAllText(autoPath, Encoding.UTF8))!.AsObject()["Entries"]!.AsArray().First(e => (int?)e!["Id"] == 1)!;
            report("AppServices startup repairs existing passenger missions at the source", (int?)autoAfter["Ride"] == -1 && (int?)autoAfter["Seat"] == -1 && services2.Missions.All().Any(m => m.Title == autoTitle), "Ride=" + autoAfter["Ride"] + " Seat=" + autoAfter["Seat"]);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
