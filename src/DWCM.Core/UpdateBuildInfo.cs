using System;
using System.IO;

namespace DWCM.Core;

/// <summary>Вариант опубликованной сборки DWCM.</summary>
public enum UpdateBuildVariant
{
    FrameworkDependent,
    SelfContained
}

/// <summary>
/// Определяет, какая сборка сейчас запущена. build.ps1 кладёт build-variant.txt
/// в папку публикации; для старых установок без маркера используется размер exe.
/// </summary>
public static class UpdateBuildInfo
{
    public const string MarkerFileName = "build-variant.txt";
    public const string ExecutableName = "DummyWarContentManager.exe";

    /// <summary>Фреймворк-зависимый single-file exe около 1 МБ, self-contained — больше 100 МБ.</summary>
    public const long SelfContainedSizeThreshold = 30L * 1024 * 1024;

    public static UpdateBuildVariant? TryReadMarker(string baseDir)
    {
        try
        {
            var path = Path.Combine(baseDir, MarkerFileName);
            if (!File.Exists(path)) return null;

            var text = File.ReadAllText(path).Trim();
            if (text.Equals("self-contained", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("selfcontained", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("self contained", StringComparison.OrdinalIgnoreCase))
            {
                return UpdateBuildVariant.SelfContained;
            }

            if (text.Equals("framework-dependent", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("frameworkdependent", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("framework dependent", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("fdd", StringComparison.OrdinalIgnoreCase))
            {
                return UpdateBuildVariant.FrameworkDependent;
            }

            Log.Warn("Обновления: неизвестный маркер сборки: " + text);
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn("Обновления: не удалось прочитать маркер сборки: " + ex.Message);
            return null;
        }
    }

    public static UpdateBuildVariant Detect(string baseDir, long? executableSize = null)
    {
        var marker = TryReadMarker(baseDir);
        if (marker.HasValue) return marker.Value;

        var size = executableSize ?? 0;
        if (!executableSize.HasValue)
        {
            try
            {
                var exe = Path.Combine(baseDir, ExecutableName);
                if (File.Exists(exe)) size = new FileInfo(exe).Length;
            }
            catch (Exception ex)
            {
                Log.Warn("Обновления: не удалось определить размер exe: " + ex.Message);
            }
        }

        var variant = size >= SelfContainedSizeThreshold
            ? UpdateBuildVariant.SelfContained
            : UpdateBuildVariant.FrameworkDependent;

        Log.Warn("Обновления: маркер сборки не найден, выбрана " +
                 (variant == UpdateBuildVariant.SelfContained ? "self-contained" : "framework-dependent") +
                 " сборка (размер exe: " + size + " байт).");
        return variant;
    }
}
