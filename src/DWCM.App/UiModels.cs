using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using DWCM.Core;

namespace DWCM.App;

public sealed class ModRow
{
    public required InstalledMod Mod { get; init; }
    public string Title => Mod.Title;
    public string KindText => Mod.KindText;
    public string VersionText => string.IsNullOrWhiteSpace(Mod.Version) ? "без версии" : "v" + Mod.Version;
    public string DetailText =>
        (string.IsNullOrWhiteSpace(Mod.Author) ? "" : Mod.Author + " · ") +
        (Mod.IsModern ? "id: " + Mod.PackageId : "BepInEx/plugins") +
        (string.IsNullOrWhiteSpace(Mod.Source) ? "" : " · " + Mod.Source);
    public string PathText => Mod.StoragePath;
}

public sealed class MissionRow
{
    public required MissionInfo Mission { get; init; }
    public string Title => Mission.Title;
    public bool IsModernCompatible => MissionMaps.IsModernCompatible(Mission.Map);
    public bool IsLegacyOnly => MissionMaps.IsLegacyOnly(Mission.Map);
    public string MapLabel => IsModernCompatible
        ? MissionMaps.DisplayName(Mission.Map)
        : IsLegacyOnly
            ? MissionMaps.DisplayName(Mission.Map) + " · только 0.0.5"
            : MissionMaps.Describe(Mission.Map) + " · не из 0.0.6";
    public string CompatibilityWarning => IsModernCompatible
        ? ""
        : IsLegacyOnly
            ? $"В DummyWar 0.0.6 не появится: карта {Mission.Map} есть только в 0.0.5. Нажмите «Для 0.0.6», чтобы перенести миссию на SummerSteppe (Fields of Sorrow)."
            : $"Карта {Mission.Map} отсутствует в DummyWar 0.0.6 (доступна только SummerSteppe — Fields of Sorrow). Миссию можно адаптировать кнопкой «Для 0.0.6».";
    public Visibility WarningVisibility => IsModernCompatible ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AdaptVisibility => IsModernCompatible ? Visibility.Collapsed : Visibility.Visible;
    public string CountsText => $"бойцов: {Mission.Soldiers} · техники: {Mission.Vehicles} · объектов: {Mission.Objects}";
    public string BriefingPreview => Preview(Mission);
    public string PathText => Mission.FilePath;

    private static string Preview(MissionInfo m)
    {
        var text = !string.IsNullOrWhiteSpace(m.Briefing) ? m.Briefing : m.Objective;
        if (string.IsNullOrWhiteSpace(text)) return "Без брифинга";
        text = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return text.Length > 220 ? text[..220].TrimEnd() + "…" : text;
    }
}

public sealed class BuildRow
{
    public BuildDefinition? Build { get; init; }
    public bool IsModern { get; init; }
    public string Name { get; set; } = "";
    public string ProfileName { get; init; } = "";
    public string KindText => IsModern ? "0.0.6" : "0.0.5";
    public string DetailText => IsModern
        ? "Профиль игры · " + Name
        : Build == null ? "" : Build.LoaderText + " · " + Build.ModIds.Count + " мод(ов)";

    public string Key => IsModern ? "modern:" + ProfileName : "legacy:" + (Build?.Id ?? "");
}

public sealed class ToggleRow : INotifyPropertyChanged
{
    private bool _enabled;
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string SubText { get; init; } = "";
    public string KindText { get; init; } = "";
    public string Version { get; init; } = "";
    public bool IsModern { get; init; }

    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled == value) return; _enabled = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class CatalogRow : INotifyPropertyChanged
{
    private ImageSource? _cover;
    private InstalledMod? _installed;

    public required CatalogItem Item { get; init; }
    public string Title => Item.Title;
    public string Summary => Item.Summary;
    public string VersionText => string.IsNullOrWhiteSpace(Item.Version) ? "?" : Item.Version;
    public string StatsText => "↓ " + Item.Downloads + "  ♥ " + Item.Likes;
    public string AuthorText => (Item.Author.Length == 0 ? "" : "Автор: " + Item.Author) +
                                (Item.Verified ? "  ✓ проверен" : "") +
                                (Item.External ? "  ↗ внешний" : "");
    public string Initial => string.IsNullOrWhiteSpace(Title) ? "?" : Title[..1].ToUpperInvariant();

    public InstalledMod? Installed
    {
        get => _installed;
        set
        {
            if (ReferenceEquals(_installed, value)) return;
            _installed = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsInstalled)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionStyle)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InstalledVisibility)));
        }
    }

    public bool IsInstalled => _installed != null;
    public string ActionText => IsInstalled ? "Удалить" : Item.External ? "Открыть" : "Установить";
    public Style? ActionStyle => (Style?)Application.Current?.TryFindResource(IsInstalled ? "DangerButton" : "AccentButton");
    public Visibility InstalledVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Cover
    {
        get => _cover;
        set
        {
            if (ReferenceEquals(_cover, value)) return;
            _cover = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cover)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => Title;
}
