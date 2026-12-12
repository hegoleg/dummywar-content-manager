using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DWCM.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<T>(text, Options);
        }
        catch
        {
            return null;
        }
    }

    public static void Write<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        if (File.Exists(path))
        {
            try { File.Replace(tmp, path, null); return; } catch { }
        }
        File.Move(tmp, path, true);
    }

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Options);
}

public static class Log
{
    private static readonly object Gate = new();
    public static string? FilePath { get; set; }
    public static event Action<string>? LineWritten;

    public static void Info(string text) => Write("INFO", text);
    public static void Warn(string text) => Write("WARN", text);
    public static void Error(string text, Exception? ex = null) =>
        Write("ERROR", ex == null ? text : text + ": " + ex);

    private static void Write(string level, string text)
    {
        var line = $"{DateTime.Now:HH:mm:ss} [{level}] {text}";
        lock (Gate)
        {
            try
            {
                if (!string.IsNullOrEmpty(FilePath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    System.IO.File.AppendAllText(FilePath, line + Environment.NewLine);
                }
            }
            catch { }
            try { LineWritten?.Invoke(line); } catch { }
        }
    }
}
