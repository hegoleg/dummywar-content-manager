using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DWCM.Core;

/// <summary>
/// A DummyWar sandbox mission file (the JSON the game's editor writes to
/// Documents\DummyWar\Missions). Both 0.0.5 and 0.0.6 read the same format.
/// </summary>
public sealed class MissionInfo
{
    public string Title { get; init; } = "";
    public string Map { get; init; } = "";
    public string Briefing { get; init; } = "";
    public string Objective { get; init; } = "";
    public string Weather { get; init; } = "";
    public int Soldiers { get; init; }
    public int Vehicles { get; init; }
    public int Objects { get; init; }
    public int TotalEntries => Soldiers + Vehicles + Objects;

    /// <summary>Path of the mission on disk (empty for a mission still inside a ZIP).</summary>
    public string FilePath { get; init; } = "";
    /// <summary>Entry name inside the source ZIP (empty for a loose .json file).</summary>
    public string SourceEntry { get; init; } = "";
    public DateTime ModifiedAt { get; init; }
    public long SizeBytes { get; init; }

    public string FileName => string.IsNullOrEmpty(FilePath) ? "" : Path.GetFileName(FilePath);
    public string OfficerCountText => $"бойцов: {Soldiers} · техники: {Vehicles} · объектов: {Objects}";
    public string Summary => $"Карта {MissionMaps.Describe(Map)} · бойцов: {Soldiers} · техники: {Vehicles} · объектов: {Objects}";
    public override string ToString() => Title;
}

public static class MissionFile
{
    /// <summary>Real missions are a few hundred KB; anything bigger is not a mission file.</summary>
    public const long MaxBytes = 32L * 1024 * 1024;
    private const int MaxEntries = 100000;

    public static MissionInfo? FromDisk(string path, out string error)
    {
        error = "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { error = "файл не найден"; return null; }
            if (info.Length > MaxBytes) { error = "файл слишком большой для миссии"; return null; }
            var bytes = File.ReadAllBytes(path);
            if (!TryParse(bytes, Path.GetFileNameWithoutExtension(path), out var parsed, out error) || parsed == null) return null;
            return new MissionInfo
            {
                Title = parsed.Title, Map = parsed.Map, Briefing = parsed.Briefing, Objective = parsed.Objective,
                Weather = parsed.Weather, Soldiers = parsed.Soldiers, Vehicles = parsed.Vehicles, Objects = parsed.Objects,
                FilePath = path, ModifiedAt = info.LastWriteTime, SizeBytes = info.Length
            };
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Parses mission JSON. Returns false with a human-readable Russian reason when the
    /// document is not a DummyWar mission (or is damaged).
    /// </summary>
    public static bool TryParse(byte[] bytes, string? fallbackTitle, out MissionInfo? mission, out string error)
    {
        mission = null;
        error = "";
        if (bytes == null || bytes.Length == 0) { error = "пустой файл"; return false; }
        if (bytes.Length > MaxBytes) { error = "файл слишком большой для миссии"; return false; }

        string text;
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) { error = "не удалось прочитать текст: " + ex.Message; return false; }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
        }
        catch (JsonException ex)
        {
            error = "JSON повреждён: " + ex.Message;
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "корень JSON не объект"; return false; }

            if (!TryGetString(root, "Map", out var map) || string.IsNullOrWhiteSpace(map))
            {
                error = "нет карты (поле Map)";
                return false;
            }
            if (!root.TryGetProperty("Entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            {
                error = "нет списка юнитов (поле Entries)";
                return false;
            }
            var hasNext = (root.TryGetProperty("NextId", out var nextId) && nextId.ValueKind == JsonValueKind.Number) ||
                          (root.TryGetProperty("NextGroup", out var nextGroup) && nextGroup.ValueKind == JsonValueKind.Number);
            if (!hasNext && entries.GetArrayLength() == 0)
            {
                error = "нет служебных полей редактора (NextId, NextGroup)";
                return false;
            }
            if (entries.GetArrayLength() > MaxEntries) { error = "слишком много записей"; return false; }

            int soldiers = 0, vehicles = 0, objects = 0, index = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                index++;
                if (entry.ValueKind != JsonValueKind.Object) { error = $"запись #{index} не объект"; return false; }
                if (!entry.TryGetProperty("Id", out var id) || id.ValueKind != JsonValueKind.Number)
                {
                    error = $"запись #{index} без номера (Id) — это не миссия DummyWar";
                    return false;
                }
                if (!entry.TryGetProperty("Kind", out var kind) || kind.ValueKind != JsonValueKind.Number || !kind.TryGetInt32(out var kindValue))
                {
                    error = $"запись #{index} без типа (Kind) — это не миссия DummyWar";
                    return false;
                }
                if (kindValue == 0) soldiers++;
                else if (kindValue == 1) vehicles++;
                else objects++;
            }

            var title = "";
            if (root.TryGetProperty("Name", out var nameEl))
            {
                if (nameEl.ValueKind == JsonValueKind.String) title = (nameEl.GetString() ?? "").Trim();
                else if (nameEl.ValueKind != JsonValueKind.Null) { error = "поле Name не строка"; return false; }
            }
            if (title.Length == 0) title = (fallbackTitle ?? "").Trim();
            if (title.Length == 0) title = "Mission";

            mission = new MissionInfo
            {
                Title = title,
                Map = map.Trim(),
                Briefing = ReadOptionalString(root, "Briefing"),
                Objective = ReadOptionalString(root, "Objective"),
                Weather = ReadOptionalString(root, "SkyWeather"),
                Soldiers = soldiers,
                Vehicles = vehicles,
                Objects = objects,
                SizeBytes = bytes.Length
            };
            return true;
        }
    }

    /// <summary>True when the file starts with a JSON object (optionally after a BOM/whitespace).</summary>
    public static bool LooksLikeJsonFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxBytes) return false;
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[64];
            var read = fs.Read(head);
            var i = 0;
            if (read >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) i = 3;
            else if (read >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF))) return false; // UTF-16 text is not a DummyWar mission export
            while (i < read && (head[i] == (byte)' ' || head[i] == (byte)'\t' || head[i] == (byte)'\r' || head[i] == (byte)'\n')) i++;
            return i < read && head[i] == (byte)'{';
        }
        catch { return false; }
    }

    /// <summary>
    /// Returns a copy of the mission JSON with only the top-level "Map" replaced. All other
    /// fields (entries, coordinates, briefing, orders) stay untouched. Used to adapt a mission
    /// written for an old 0.0.5 map to the SummerSteppe map that DummyWar 0.0.6 actually has.
    /// </summary>
    public static bool RemapMap(byte[] bytes, string mapKey, out byte[] remapped, out string error)
    {
        remapped = Array.Empty<byte>();
        error = "";
        var key = (mapKey ?? "").Trim();
        if (key.Length == 0) { error = "не указана новая карта"; return false; }
        if (bytes == null || bytes.Length == 0) { error = "пустой файл"; return false; }
        if (bytes.Length > MaxBytes) { error = "файл слишком большой для миссии"; return false; }
        string text;
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) { error = "не удалось прочитать текст: " + ex.Message; return false; }
        try
        {
            if (JsonNode.Parse(text) is not JsonObject obj) { error = "корень JSON не объект"; return false; }
            obj["Map"] = key;
            var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            remapped = new UTF8Encoding(false).GetBytes(obj.ToJsonString(options));
            return true;
        }
        catch (Exception ex) { error = "не удалось изменить карту миссии: " + ex.Message; return false; }
    }

    /// <summary>
    /// DummyWar 0.0.6 does not hand the player a soldier that starts inside a vehicle (Ride/Seat &gt;= 0):
    /// the mission opens in observer mode instead. This is the normal format of 0.0.5 missions
    /// ("Player" is a passenger of an APC/helicopter). Returns a copy of the JSON where ONLY that
    /// player's entry is put on foot: Ride = -1, Seat = -1. Id, name, team, role, weapons, position,
    /// briefing and every other entry (including the vehicle and its remaining crew) stay untouched.
    /// A mission whose player is already on foot is returned unchanged (changed = false).
    /// </summary>
    public static bool NormalizePlayerToFoot(byte[] bytes, out byte[] normalized, out bool changed, out string error)
    {
        normalized = Array.Empty<byte>();
        changed = false;
        error = "";
        if (bytes == null || bytes.Length == 0) { error = "пустой файл"; return false; }
        if (bytes.Length > MaxBytes) { error = "файл слишком большой для миссии"; return false; }
        string text;
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) { error = "не удалось прочитать текст: " + ex.Message; return false; }
        try
        {
            if (JsonNode.Parse(text) is not JsonObject obj) { error = "корень JSON не объект"; return false; }
            if (!obj.TryGetPropertyValue("Player", out var playerNode) || !TryReadInt(playerNode, out var playerId) || playerId <= 0)
            {
                normalized = bytes;
                return true;
            }
            if (!obj.TryGetPropertyValue("Entries", out var entriesNode) || entriesNode is not JsonArray entries)
            {
                normalized = bytes;
                return true;
            }
            foreach (var node in entries)
            {
                if (node is not JsonObject entry) continue;
                if (!TryReadInt(entry["Id"], out var id) || id != playerId) continue;
                // Only a soldier (Kind 0) can be possessed; leave malformed references for the game/validator.
                if (!TryReadInt(entry["Kind"], out var kind) || kind != 0) { normalized = bytes; return true; }
                var ride = TryReadInt(entry["Ride"], out var r) ? r : -1;
                var seat = TryReadInt(entry["Seat"], out var s) ? s : -1;
                if (ride < 0 && seat < 0) { normalized = bytes; return true; }
                entry["Ride"] = -1;
                entry["Seat"] = -1;
                var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
                normalized = new UTF8Encoding(false).GetBytes(obj.ToJsonString(options));
                changed = true;
                return true;
            }
            normalized = bytes;
            return true;
        }
        catch (Exception ex) { error = "не удалось проверить старт игрока: " + ex.Message; return false; }
    }

    private static bool TryReadInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out value)) return true;
            if (v.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue) { value = (int)l; return true; }
        }
        return false;
    }

    /// <summary>File name the game itself uses for a mission title, made safe for Windows.</summary>
    public static string SafeFileName(string title, int maxLength = 96)
    {
        var bad = Path.GetInvalidFileNameChars();
        var cleaned = new string((title ?? "").Trim().Select(c => bad.Contains(c) || c < 32 ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (cleaned.Length == 0) cleaned = "Mission";
        if (cleaned.Length > maxLength) cleaned = cleaned[..maxLength].Trim().TrimEnd('.');
        if (cleaned.Length == 0) cleaned = "Mission";
        var stem = Path.GetFileNameWithoutExtension(cleaned);
        var reserved = new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase)) cleaned = "_" + cleaned;
        return cleaned;
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = "";
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        value = el.GetString() ?? "";
        return true;
    }

    private static string ReadOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return "";
        return (el.GetString() ?? "").Trim();
    }
}
