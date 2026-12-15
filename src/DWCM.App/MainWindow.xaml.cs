using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DWCM.Core;
using Microsoft.Win32;

namespace DWCM.App;

public partial class MainWindow : Window
{
    private readonly AppServices _s;
    private List<ModRow> _allMods = new();
    private List<MissionRow> _allMissions = new();
    private List<CatalogRow> _allCatalog = new();
    private List<MigrationRow> _migrationRows = new();
    private MigrationRow? _currentMigration;
    private BuildRow? _currentBuild;
    private bool _loadingBuilds;
    private bool _loadingProfiles;
    private bool _loadingLegacyBuilds;
    private bool _loadingVersion;
    private bool _loaded;
    private bool _autoUpdateChecked;
    private bool _updateCheckRunning;
    private bool _updateInstalling;
    private int _busy;
    private readonly UpdateChecker _updates = new();
    private readonly UpdateInstaller _updateInstaller = new();
    private readonly UpdateStartupError? _startupUpdateError;
    private UpdateCheckResult? _availableUpdate;
    private GameKind _selectedKind = GameKind.Modern;

    public MainWindow(AppServices services, UpdateStartupError? startupUpdateError = null)
    {
        InitializeComponent();
        _s = services;
        _startupUpdateError = startupUpdateError;
        VersionText.Text = "v1.0 · " + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        _s.Changed += OnServicesChanged;
        Log.LineWritten += OnLogLine;
        Loaded += (_, _) =>
        {
            _loaded = true;
            RefreshAll();
            SetStatus("Готово. Перетащите ZIP, .dwm или .json миссии в окно.");
            if (_startupUpdateError != null)
            {
                ShowStartupUpdateError(_startupUpdateError);
                return;
            }
            _ = CheckForUpdatesAsync(manual: false);
        };
    }

    private void OnServicesChanged()
    {
        // AppServices fires this from background threads during install/build.
        // Marshal to the UI thread before touching any WPF property.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded) return;
            RefreshGamesUi();
            LoadLibrary();
            LoadMissions();
            LoadBuilds();
            UpdateSettingsUi();
        }));
    }

    private void OnLogLine(string line)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_busy == 0) StatusText.Text = line;
            StatusText.ToolTip = line;
        }));
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateCheckRunning)
        {
            if (manual) SetStatus("Проверка обновлений уже выполняется…");
            return;
        }
        if (!manual && _autoUpdateChecked) return;
        if (!manual) _autoUpdateChecked = true;

        _updateCheckRunning = true;
        if (manual) SetStatus("Проверка обновлений…");
        try
        {
            var version = typeof(MainWindow).Assembly.GetName().Version ?? new Version(1, 0, 0);
            var result = await _updates.CheckAsync(version);
            if (!result.IsUpdateAvailable || string.IsNullOrWhiteSpace(result.ReleaseUrl))
            {
                if (result.Error == null)
                {
                    _availableUpdate = null;
                    UpdateUpdateButtonUi();
                }
                if (manual)
                {
                    SetStatus(result.Error == null
                        ? "У вас последняя версия DummyWar Content Manager."
                        : "Не удалось проверить обновления. Подробности в журнале.");
                }
                return;
            }

            _availableUpdate = result;
            UpdateUpdateButtonUi();

            var install = await Dispatcher.InvokeAsync(() => ShowUpdatePrompt(result));
            if (install) await RunUpdateAsync(result);
        }
        catch (Exception ex)
        {
            // Проверка обновлений не должна мешать запуску приложения.
            Log.Warn("Обновления: " + ex.Message);
            if (manual) SetStatus("Не удалось проверить обновления. Подробности в журнале.");
        }
        finally
        {
            _updateCheckRunning = false;
        }
    }

    private async Task RunUpdateAsync(UpdateCheckResult result)
    {
        if (_updateInstalling) return;
        if (!result.IsUpdateAvailable || result.LatestVersion == null)
        {
            ShowUpdateFailure("Нет данных об обновлении.", result.ReleaseUrl);
            return;
        }

        _updateInstalling = true;
        UpdateUpdateButtonUi();
        SetBusy(true, "Подготовка обновления…");
        var launched = false;
        try
        {
            var installDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            var variant = UpdateBuildInfo.Detect(installDir);
            Log.Info("Обновления: установка версии " + UpdateAssetSelector.FormatVersion(result.LatestVersion) +
                     ", сборка " + (variant == UpdateBuildVariant.SelfContained ? "self-contained" : "framework-dependent") + ".");

            var progress = new Progress<string>(SetStatus);
            var prepared = await _updateInstaller.PrepareAsync(result, variant, installDir, progress);
            var current = typeof(MainWindow).Assembly.GetName().Version ?? new Version(1, 0, 0);
            var plan = UpdateHelper.CreatePlan(prepared, current, Environment.ProcessId);
            UpdateHelper.WriteScript(plan);
            var helper = UpdateHelper.Start(plan);
            if (!await UpdateHelper.WaitUntilStartedAsync(plan, TimeSpan.FromSeconds(10)))
            {
                try { helper.Kill(true); } catch { }
                try { Directory.Delete(prepared.TempRoot, true); } catch { }
                throw new UpdateException("helper",
                    "Помощник обновления не запустился. Проверьте, разрешён ли запуск PowerShell.");
            }
            launched = true;

            Log.Info("Обновления: запущен помощник установки " + plan.HelperPath);
            SetStatus("Установка обновления. Приложение перезапустится…");
        }
        catch (UpdateException ex)
        {
            Log.Warn("Обновления: " + ex.Message);
            ShowUpdateFailure(ex.Message, result.ReleaseUrl);
        }
        catch (Exception ex)
        {
            Log.Error("Обновления", ex);
            ShowUpdateFailure("Не удалось установить обновление: " + ex.Message, result.ReleaseUrl);
        }
        finally
        {
            if (!launched)
            {
                SetBusy(false, null);
                _updateInstalling = false;
                UpdateUpdateButtonUi();
            }
        }

        if (launched)
        {
            SetBusy(false, null);
            Application.Current.Shutdown(0);
        }
    }

    private bool ShowUpdatePrompt(UpdateCheckResult result)
    {
        var version = result.LatestVersion == null
            ? ""
            : UpdateAssetSelector.FormatVersion(result.LatestVersion);
        if (string.IsNullOrWhiteSpace(version)) return false;

        var window = new Window
        {
            Title = "Обновление DummyWar Content Manager",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = (Brush)Application.Current.Resources["Bg"],
            Foreground = (Brush)Application.Current.Resources["Text"]
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = "Доступна новая версия " + version,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Текущая версия: " + UpdateAssetSelector.FormatVersion(result.CurrentVersion),
            Foreground = (Brush)Application.Current.Resources["Muted"],
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 10)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Обновление скачается с GitHub, будет проверено по SHA-256 и установлено автоматически. Приложение перезапустится.",
            Foreground = (Brush)Application.Current.Resources["Muted"],
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var update = new Button
        {
            Content = "Обновить",
            Width = 120,
            IsDefault = true,
            Style = (Style)Application.Current.Resources["AccentButton"]
        };
        var later = new Button
        {
            Content = "Позже",
            Width = 100,
            IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0)
        };
        buttons.Children.Add(update);
        buttons.Children.Add(later);
        panel.Children.Add(buttons);
        window.Content = panel;

        var start = false;
        update.Click += (_, _) => { start = true; window.DialogResult = true; };
        later.Click += (_, _) => { window.DialogResult = false; };
        window.Loaded += (_, _) => update.Focus();
        window.ShowDialog();
        return start;
    }

    private void UpdateUpdateButtonUi()
    {
        var hasUpdate = _availableUpdate?.LatestVersion != null;
        UpdateButton.Style = (Style)Application.Current.Resources[hasUpdate ? "AccentButton" : "GhostButton"];
        UpdateButton.Padding = hasUpdate ? new Thickness(12, 6, 12, 6) : new Thickness(0);

        if (_updateInstalling)
        {
            UpdateButton.Content = "Обновление…";
            UpdateButton.IsEnabled = false;
            return;
        }

        UpdateButton.IsEnabled = true;
        UpdateButton.Content = hasUpdate
            ? "Обновить до " + UpdateAssetSelector.FormatVersion(_availableUpdate!.LatestVersion!)
            : "Проверить обновления";
    }

    private void ShowStartupUpdateError(UpdateStartupError error)
    {
        var text = error.Code switch
        {
            "wait_timeout" => "Приложение не завершилось, поэтому обновление не установлено. Файлы не изменялись.",
            "backup_failed" => "Не удалось создать резервную копию. Обновление не установлено, старая версия не изменена.",
            "copy_failed" or "validate_failed" => "Не удалось скопировать файлы обновления. Старая версия восстановлена.",
            "restart_failed" => "Не удалось запустить обновление. Старая версия восстановлена.",
            "restore_failed" => "Не удалось восстановить предыдущую версию. Скачайте обновление вручную или переустановите менеджер.",
            "access_denied" => "Нет прав на запись в папку установки. Запустите менеджер от имени администратора или скачайте обновление вручную.",
            "hash" => "Контрольная сумма обновления не совпала. Установка отменена, старая версия не изменена.",
            "network" or "timeout" => "Не удалось скачать обновление. Старая версия не изменена.",
            "install_failed" => "Не удалось установить обновление. Подробности в журнале обновления.",
            _ => "Не удалось установить обновление. Проверьте журнал обновления."
        };
        if (!string.IsNullOrWhiteSpace(error.LogPath))
            text += "\n\nЖурнал обновления:\n" + error.LogPath;

        if (UpdateAssetSelector.IsAllowedReleasePageUrl(error.ReleaseUrl))
        {
            var answer = MessageBox.Show(this, text + "\n\nОткрыть страницу загрузки?",
                "Обновление DummyWar Content Manager",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes) OpenReleasePage(error.ReleaseUrl);
        }
        else
        {
            MessageBox.Show(this, text, "Обновление DummyWar Content Manager",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        SetStatus("Обновление не установлено. Подробности в журнале.");
    }

    private void ShowUpdateFailure(string message, string releaseUrl)
    {
        SetStatus("Не удалось установить обновление. Подробности в журнале.");
        var text = "Не удалось установить обновление DummyWar Content Manager.\n\n" +
                   message + "\n\nСтарая версия осталась рабочей.";

        if (UpdateAssetSelector.IsAllowedReleasePageUrl(releaseUrl))
        {
            var answer = MessageBox.Show(this, text + "\n\nОткрыть страницу загрузки?",
                "Обновление DummyWar Content Manager",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes) OpenReleasePage(releaseUrl);
            return;
        }

        MessageBox.Show(this, text, "Обновление DummyWar Content Manager",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OpenReleasePage(string url)
    {
        if (!UpdateAssetSelector.IsAllowedReleasePageUrl(url))
        {
            SetStatus("Некорректная ссылка на страницу загрузки.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("Не удалось открыть страницу обновления: " + ex.Message);
            MessageBox.Show(this, "Не удалось открыть браузер. Откройте страницу вручную:\n" + url,
                "Обновление DummyWar Content Manager", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateInstalling) return;

        var pending = _availableUpdate;
        if (pending != null && pending.IsUpdateAvailable)
        {
            await RunUpdateAsync(pending);
            return;
        }

        await CheckForUpdatesAsync(manual: true);
    }

    private void RefreshAll()
    {
        RefreshGamesUi();
        LoadLibrary();
        LoadMissions();
        LoadBuilds();
        UpdateSettingsUi();
        LoadCatalogCache();
        LoadMigrationReports();
    }

    private void RefreshGamesUi()
    {
        var modern = _s.ModernGame;
        var legacy = _s.LegacyGame;
        if (_selectedKind == GameKind.Modern && modern == null) _selectedKind = GameKind.Legacy;
        if (_selectedKind == GameKind.Legacy && legacy == null) _selectedKind = GameKind.Modern;

        _loadingVersion = true;
        try
        {
            Version006.IsEnabled = modern != null;
            Version005.IsEnabled = legacy != null;
            Version006.IsChecked = _selectedKind == GameKind.Modern;
            Version005.IsChecked = _selectedKind == GameKind.Legacy;
        }
        finally { _loadingVersion = false; }

        GameStatusText.ToolTip = string.Join("\n", _s.Games.Select(g => g.Display + "\n" + g.Root));
        ModernPathBox.Text = modern?.Root ?? "";
        LegacyPathBox.Text = legacy?.Root ?? "";
        UpdateBepInExStatus();
        UpdateModeUi();
        ReloadProfileCombo();
        ReloadLegacyBuildCombo();
    }

    private void UpdateModeUi()
    {
        var isModern = _selectedKind == GameKind.Modern;
        var game = isModern ? _s.ModernGame : _s.LegacyGame;
        GameStatusText.Text = game != null ? "DummyWar " + game.Version : "Игра не найдена";
        GameStatusSub.Text = game?.Root ?? "Укажите путь в настройках";
        ProfilePanel.Visibility = isModern && _s.ModernGame != null ? Visibility.Visible : Visibility.Collapsed;
        LegacyBuildPanel.Visibility = !isModern && _s.LegacyGame != null ? Visibility.Visible : Visibility.Collapsed;
        LaunchButton.Content = isModern ? "▶  ЗАПУСТИТЬ 0.0.6" : "▶  ЗАПУСТИТЬ 0.0.5";
    }

    private void GameVersion_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _loadingVersion) return;
        var kind = sender == Version005 ? GameKind.Legacy : GameKind.Modern;
        if (kind == GameKind.Modern && _s.ModernGame == null)
        {
            MessageBox.Show("DummyWar 0.0.6 не найдена. Укажите путь в настройках.", "Версия игры",
                MessageBoxButton.OK, MessageBoxImage.Information);
            _loadingVersion = true;
            Version006.IsChecked = false;
            Version005.IsChecked = true;
            _loadingVersion = false;
            return;
        }
        if (kind == GameKind.Legacy && _s.LegacyGame == null)
        {
            MessageBox.Show("DummyWar 0.0.5 не найдена. Укажите путь в настройках.", "Версия игры",
                MessageBoxButton.OK, MessageBoxImage.Information);
            _loadingVersion = true;
            Version005.IsChecked = false;
            Version006.IsChecked = true;
            _loadingVersion = false;
            return;
        }
        _selectedKind = kind;
        UpdateModeUi();
        LoadLibrary();
        LoadBuilds();
        ReloadLegacyBuildCombo();
        if (_allCatalog.Count > 0)
            CatalogFilter.SelectedIndex = kind == GameKind.Modern ? 2 : 1;
        SetStatus(kind == GameKind.Modern ? "Режим 0.0.6 — профили .dwm" : "Режим 0.0.5 — BepInEx / DWMP сборки");
    }

    private void ReloadLegacyBuildCombo()
    {
        if (!_loaded) return;
        _loadingLegacyBuilds = true;
        try
        {
            var previous = (LegacyBuildCombo.SelectedItem as BuildDefinition)?.Id;
            var preferred = _s.Settings.Current.DefaultLegacyBuildId;
            var builds = _s.Builds.All().Where(b => b.GameKind == GameKind.Legacy).ToList();
            LegacyBuildCombo.ItemsSource = builds;
            var pick = builds.FirstOrDefault(b => b.Id == preferred) ??
                       builds.FirstOrDefault(b => b.Id == previous) ??
                       builds.FirstOrDefault();
            LegacyBuildCombo.SelectedItem = pick;
            if (pick != null && !string.Equals(_s.Settings.Current.DefaultLegacyBuildId, pick.Id, StringComparison.Ordinal))
            {
                _s.Settings.Current.DefaultLegacyBuildId = pick.Id;
                _s.Settings.Save();
            }
        }
        catch (Exception ex) { Log.Warn("legacy builds: " + ex.Message); }
        finally { _loadingLegacyBuilds = false; }
    }

    private void LegacyBuildCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingLegacyBuilds || !_loaded) return;
        if (LegacyBuildCombo.SelectedItem is not BuildDefinition build) return;
        if (!string.Equals(_s.Settings.Current.DefaultLegacyBuildId, build.Id, StringComparison.Ordinal))
        {
            _s.Settings.Current.DefaultLegacyBuildId = build.Id;
            _s.Settings.Save();
        }
        SetStatus("Сборка 0.0.5 по умолчанию: " + build.Name);
        if (PageBuilds.Visibility == Visibility.Visible)
        {
            var row = (BuildsList.ItemsSource as IEnumerable<BuildRow>)?
                .FirstOrDefault(r => !r.IsModern && r.Build?.Id == build.Id);
            if (row != null) BuildsList.SelectedItem = row;
        }
    }

    private void ReloadProfileCombo()
    {
        if (!_loaded) return;
        _loadingProfiles = true;
        try
        {
            var state = _s.ModernState();
            ModernProfileCombo.ItemsSource = state.List.Select(p => p.Name).ToList();
            ModernProfileCombo.SelectedItem = state.List.Any(p => p.Name == state.Active) ? state.Active : "Default";
        }
        catch (Exception ex) { Log.Warn("profiles: " + ex.Message); }
        finally { _loadingProfiles = false; }
    }

    private void UpdateBepInExStatus()
    {
        BepInExStatusText.Text = _s.BepInEx.IsInstalled
            ? "Установлен: " + _s.Paths.BepInExDir
            : "Не установлен. Нужен для DLL-модов 0.0.5. Нажмите кнопку ниже — скачается официальный BepInEx 5.4.23.6 x64.";
        BepInExStatusText.Foreground = _s.BepInEx.IsInstalled
            ? (Brush)Application.Current.Resources["Good"] : (Brush)Application.Current.Resources["Muted"];
    }

    private void UpdateSettingsUi()
    {
        LaunchViaLauncherCheck.IsChecked = _s.Settings.Current.LaunchModernViaLauncher;
        ModernPathBox.Text = _s.ModernGame?.Root ?? "";
        LegacyPathBox.Text = _s.LegacyGame?.Root ?? "";
        UpdateUpdateButtonUi();
    }

    // ------------------------------------------------------------------ navigation

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loaded || sender is not RadioButton rb) return;
        PageLibrary.Visibility = Visibility.Collapsed;
        PageMissions.Visibility = Visibility.Collapsed;
        PageBuilds.Visibility = Visibility.Collapsed;
        PageCatalog.Visibility = Visibility.Collapsed;
        PageMigration.Visibility = Visibility.Collapsed;
        PageSettings.Visibility = Visibility.Collapsed;
        if (rb == NavLibrary)
        {
            PageLibrary.Visibility = Visibility.Visible;
            PageTitle.Text = "Библиотека";
            PageSubtitle.Text = "Моды, установленные в менеджер";
            LoadLibrary();
        }
        else if (rb == NavMissions)
        {
            PageMissions.Visibility = Visibility.Visible;
            PageTitle.Text = "Миссии";
            PageSubtitle.Text = "Пользовательские миссии DummyWar · Документы\\DummyWar\\Missions";
            LoadMissions();
        }
        else if (rb == NavBuilds)
        {
            PageBuilds.Visibility = Visibility.Visible;
            PageTitle.Text = "Сборки";
            PageSubtitle.Text = "0.0.6 — профили игры · 0.0.5 — изолированные папки с загрузчиком";
            LoadBuilds();
        }
        else if (rb == NavCatalog)
        {
            PageCatalog.Visibility = Visibility.Visible;
            PageTitle.Text = "Каталог модов";
            PageSubtitle.Text = "dummywar.dev · локальные ZIP тоже поддерживаются";
            if (_allCatalog.Count == 0) LoadCatalogCache();
            if (_allCatalog.Count == 0 && _loaded) _ = RefreshCatalogAsync();
        }
        else if (rb == NavMigration)
        {
            PageMigration.Visibility = Visibility.Visible;
            PageTitle.Text = "Миграция 0.0.5 → 0.0.6";
            PageSubtitle.Text = "Анализ DLL/ассетов и заготовка DWSDK · автоматический перенос кода невозможен";
            LoadMigrationReports();
        }
        else
        {
            PageSettings.Visibility = Visibility.Visible;
            PageTitle.Text = "Настройки";
            PageSubtitle.Text = "Пути к игре, загрузчик и поведение";
            UpdateSettingsUi();
        }
    }

    // ------------------------------------------------------------------ library

    private void LoadLibrary()
    {
        try
        {
            _allMods = _s.Mods.All().Select(m => new ModRow { Mod = m }).ToList();
            RefreshCatalogInstalledState();
            ApplyLibraryFilter();
            LibrarySummary.Text = $"Всего: {_allMods.Count} · .dwm: {_allMods.Count(m => m.Mod.IsModern)} · 0.0.5: {_allMods.Count(m => m.Mod.IsLegacy)}";
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка чтения библиотеки: " + ex.Message);
        }
    }

    private void ApplyLibraryFilter()
    {
        var q = (LibrarySearch.Text ?? "").Trim();
        var rows = _allMods.Where(m =>
            (_selectedKind == GameKind.Modern ? m.Mod.IsModern : m.Mod.IsLegacy) &&
            (q.Length == 0 ||
             m.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
             m.Mod.Author.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
             m.Mod.PackageId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             m.Mod.Id.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        ModsList.ItemsSource = rows;
        LibrarySummary.Text = $"Показано: {rows.Count} из {_allMods.Count} · .dwm: {_allMods.Count(m => m.Mod.IsModern)} · 0.0.5: {_allMods.Count(m => m.Mod.IsLegacy)}";
        LibraryEmpty.Text = _selectedKind == GameKind.Modern
            ? "В папке 0.0.6 пока нет .dwm-модов. Установите ZIP и .dwm для добавления модов."
            : "В папке 0.0.5 пока нет модов. Установите ZIP и DLL/BepInEx для добавления модов.";
        LibraryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LibrarySearch_TextChanged(object sender, TextChangedEventArgs e) { if (!_loaded) return; ApplyLibraryFilter(); }
    private void RefreshMods_Click(object sender, RoutedEventArgs e) => LoadLibrary();

    private void OpenLibrary_Click(object sender, RoutedEventArgs e) => ProcessUtil.OpenFolder(_s.Paths.LibraryDir);

    private void OpenModFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ModRow row) ProcessUtil.OpenFolder(row.Mod.StoragePath);
    }

    private void RemoveMod_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ModRow row) return;
        if (MessageBox.Show($"Удалить «{row.Title}»?\n\nБудет удалён файл мода и все упоминания в профилях.", "Удаление",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            _s.RemoveMod(row.Mod);
            LoadLibrary();
            LoadBuilds();
            ReloadProfileCombo();
            SetStatus("Удалено: " + row.Title);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void AddModToBuild_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ModRow row) return;
        try
        {
            if (row.Mod.IsModern)
            {
                var profile = ModernProfileCombo.SelectedItem as string;
                if (profile == null) throw new InvalidOperationException("Нет профиля 0.0.6.");
                _s.Profiles.SetMod(profile, row.Mod.PackageId, true, row.Mod.Version);
                SetStatus($"«{row.Title}» включён в профиль {profile}");
                ReloadProfileCombo();
                LoadBuilds();
            }
            else
            {
                var build = _currentBuild?.Build ?? _s.Builds.All().FirstOrDefault(b => b.GameKind == GameKind.Legacy);
                if (build == null) build = _s.CreateLegacyBuild("Моды 0.0.5", LegacyLoader.BepInEx);
                if (!build.ModIds.Contains(row.Mod.Id)) build.ModIds.Add(row.Mod.Id);
                if (build.Loader == LegacyLoader.Vanilla) build.Loader = LegacyLoader.BepInEx;
                _s.Builds.Save(build);
                SetStatus($"«{row.Title}» добавлен в сборку {build.Name}");
                LoadBuilds();
            }
        }
        catch (Exception ex) { ShowError(ex); }
    }

    // ------------------------------------------------------------------ missions

    private void LoadMissions()
    {
        if (!_loaded) return;
        try
        {
            _allMissions = _s.Missions.All().Select(m => new MissionRow { Mission = m }).ToList();
            MissionsList.ItemsSource = _allMissions;
            MissionsSummary.Text = _allMissions.Count == 0
                ? "Миссий: 0 · " + _s.Paths.MissionsDir
                : $"Миссий: {_allMissions.Count} · " + _s.Paths.MissionsDir;
            MissionsEmpty.Visibility = _allMissions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Log.Warn("missions: " + ex.Message);
            SetStatus("Ошибка чтения миссий: " + ex.Message);
        }
    }

    private async void AddMission_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Выберите миссию DummyWar",
            Filter = "Миссии DummyWar (*.json;*.zip)|*.json;*.zip|Миссия .json (*.json)|*.json|ZIP с миссиями (*.zip)|*.zip|Все файлы (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true) await InstallFilesAsync(dlg.FileNames);
    }

    private void RefreshMissions_Click(object sender, RoutedEventArgs e) => LoadMissions();

    private void OpenMissionsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_s.Paths.MissionsDir);
            ProcessUtil.OpenFolder(_s.Paths.MissionsDir);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void OpenMissionFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MissionRow row) return;
        try
        {
            var dir = Path.GetDirectoryName(row.Mission.FilePath);
            if (!string.IsNullOrWhiteSpace(dir)) ProcessUtil.OpenFolder(dir);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void AdaptMission_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MissionRow row) return;
        var mission = row.Mission;
        if (MissionMaps.IsModernCompatible(mission.Map))
        {
            SetStatus("Миссия «" + mission.Title + "» уже для карты " + MissionMaps.ModernMapDisplay + " — она видна в DummyWar 0.0.6.");
            return;
        }
        var confirmation =
            $"Адаптировать миссию «{mission.Title}» для DummyWar 0.0.6?\n\n" +
            $"Сейчас: карта {MissionMaps.Describe(mission.Map)} — в 0.0.6 миссия не отображается.\n" +
            $"Станет: карта {MissionMaps.ModernMapDisplay} ({MissionMaps.ModernMap}).\n\n" +
            "Меняется только привязка к карте: расстановка, координаты, состав и брифинг остаются прежними, поэтому на новой карте возможны неточности. " +
            "Старый файл сохранится в резервной копии.\n\nАдаптировать?";
        if (MessageBox.Show(confirmation, "Адаптация миссии для DummyWar 0.0.6", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            SetBusy(true, "Адаптация миссии «" + mission.Title + "»…");
            var adapted = _s.AdaptMissionForModern(mission);
            LoadMissions();
            SetStatus("Миссия «" + adapted.Title + "» адаптирована для DummyWar 0.0.6: карта " + MissionMaps.DisplayName(adapted.Map) + " (" + adapted.Map + "). Запустите игру или откройте вкладку Missions.");
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, ""); }
    }

    private void RemoveMission_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MissionRow row) return;
        if (MessageBox.Show($"Удалить миссию «{row.Title}»?\n\nФайл будет удалён из папки миссий:\n{row.Mission.FilePath}", "Удаление миссии",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            _s.RemoveMission(row.Mission);
            LoadMissions();
            SetStatus("Миссия удалена: " + row.Title);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    // ------------------------------------------------------------------ builds

    private void LoadBuilds()
    {
        if (!_loaded) return;
        var previous = _currentBuild?.Key;
        _loadingBuilds = true;
        try
        {
            var rows = new List<BuildRow>();
            if (_selectedKind == GameKind.Modern)
            {
                try
                {
                    foreach (var p in _s.ModernState().List)
                        rows.Add(new BuildRow { IsModern = true, Name = p.Name, ProfileName = p.Name });
                }
                catch (Exception ex) { Log.Warn("modern profiles: " + ex.Message); }
            }
            else
            {
                foreach (var b in _s.Builds.All().Where(b => b.GameKind == GameKind.Legacy))
                    rows.Add(new BuildRow { Build = b, IsModern = false, Name = b.Name });
            }
            BuildsList.ItemsSource = rows;
            var selected = rows.FirstOrDefault(r => r.Key == previous) ?? rows.FirstOrDefault();
            BuildsList.SelectedItem = selected;
            ShowBuild(selected);
        }
        finally { _loadingBuilds = false; }
    }

    private void BuildsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingBuilds) return;
        var row = BuildsList.SelectedItem as BuildRow;
        ShowBuild(row);
        if (row is { IsModern: false, Build: not null })
        {
            _loadingLegacyBuilds = true;
            try
            {
                var build = (LegacyBuildCombo.ItemsSource as IEnumerable<BuildDefinition>)?
                    .FirstOrDefault(b => b.Id == row.Build.Id);
                if (build != null) LegacyBuildCombo.SelectedItem = build;
            }
            finally { _loadingLegacyBuilds = false; }
        }
    }

    private void ShowBuild(BuildRow? row)
    {
        _currentBuild = row;
        _loadingBuilds = true;
        try
        {
            BuildModsList.ItemsSource = null;
            if (row == null)
            {
                BuildDetailsTitle.Text = "Выберите сборку";
                BuildDetailsSub.Text = "";
                BuildNameBox.Text = "";
                BuildModsHint.Text = "";
                return;
            }
            BuildDetailsTitle.Text = row.Name;
            BuildNameBox.Text = row.Name;
            LoaderPanel.Visibility = row.IsModern ? Visibility.Collapsed : Visibility.Visible;
            if (row.IsModern)
            {
                var state = _s.ModernState();
                var profile = _s.Profiles.Read(row.ProfileName);
                var enabled = profile.Mods.Where(m => m.Enabled).Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                BuildDetailsSub.Text = $"Профиль DummyWar 0.0.6 · включено {enabled.Count} мод(ов) · запуск: {state.Active}";
                BuildModsHint.Text = "Галочки сразу записываются в профиль игры. «Ваниль» всегда пустая.";
                var rows = _s.Mods.All().Where(m => m.IsModern).Select(m => new ToggleRow
                {
                    Id = m.PackageId, Title = m.Title, Version = m.Version,
                    SubText = (string.IsNullOrWhiteSpace(m.Version) ? "без версии" : "v" + m.Version) + " · " + m.PackageId,
                    KindText = "0.0.6", Enabled = enabled.Contains(m.PackageId), IsModern = true
                }).ToList();
                BuildModsList.ItemsSource = rows;
                if (rows.Count == 0) BuildModsHint.Text = "В библиотеке нет .dwm-модов. Перетащите ZIP с .dwm.";
            }
            else if (row.Build != null)
            {
                var b = row.Build;
                BuildDetailsSub.Text = $"DummyWar 0.0.5 · {b.LoaderText} · модов: {b.ModIds.Count}";
                BuildModsHint.Text = b.Loader == LegacyLoader.Doorstop || b.Loader == LegacyLoader.BepInExDwmp
                    ? "DWMP будет установлен из базовой папки 0.0.5. Для BepInEx + DWMP используется шим."
                    : "Моды копируются в BepInEx/plugins изолированной папки сборки.";
                LoaderCombo.SelectedIndex = (int)b.Loader;
                var rows = _s.Mods.All().Where(m => m.IsLegacy).Select(m => new ToggleRow
                {
                    Id = m.Id, Title = m.Title, Version = m.Version,
                    SubText = (string.IsNullOrWhiteSpace(m.Version) ? "без версии" : "v" + m.Version) + " · " + m.KindText,
                    KindText = "0.0.5", Enabled = b.ModIds.Contains(m.Id), IsModern = false
                }).ToList();
                BuildModsList.ItemsSource = rows;
                if (rows.Count == 0) BuildModsHint.Text = "В библиотеке нет модов 0.0.5. Перетащите ZIP с DLL.";
            }
        }
        finally { _loadingBuilds = false; }
    }

    private void NewBuild_Click(object sender, RoutedEventArgs e)
    {
        var name = Prompt("Новая сборка", "Название сборки:", "Моя сборка");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            if (_selectedKind == GameKind.Modern)
            {
                if (_s.ModernGame == null) throw new InvalidOperationException("DummyWar 0.0.6 не найдена.");
                var p = _s.Profiles.Create(name, "Default");
                if (p == null) throw new InvalidOperationException("Не удалось создать профиль (имя занято?).");
                _s.Profiles.SetActive(p.Name);
                SetStatus("Создан профиль 0.0.6: " + p.Name);
            }
            else
            {
                if (_s.LegacyGame == null) throw new InvalidOperationException("DummyWar 0.0.5 не найдена.");
                var created = _s.CreateLegacyBuild(name, LegacyLoader.BepInEx);
                _s.Settings.Current.DefaultLegacyBuildId = created.Id;
                _s.Settings.Save();
                SetStatus("Создана сборка 0.0.5 по умолчанию: " + name);
            }
            LoadBuilds();
            ReloadProfileCombo();
            ReloadLegacyBuildCombo();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void DeleteBuild_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBuild == null) return;
        var name = _currentBuild.Name;
        if (MessageBox.Show($"Удалить сборку «{name}»?\n\nДля 0.0.5 удалится только папка сборки, моды останутся в библиотеке.",
                "Удаление", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            if (_currentBuild.IsModern)
            {
                if (_currentBuild.ProfileName is "Vanilla" or "Default")
                    throw new InvalidOperationException("Vanilla и Default удалять нельзя.");
                _s.Profiles.Remove(_currentBuild.ProfileName);
            }
            else if (_currentBuild.Build != null)
            {
                _s.Builds.Delete(_currentBuild.Build.Id);
            }
            LoadBuilds();
            ReloadProfileCombo();
            ReloadLegacyBuildCombo();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void SaveBuild_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBuild == null) return;
        try
        {
            var name = (BuildNameBox.Text ?? "").Trim();
            if (name.Length == 0) throw new InvalidOperationException("Название не может быть пустым.");
            if (_currentBuild.IsModern)
            {
                if (name != _currentBuild.ProfileName)
                {
                    if (!_s.Profiles.Rename(_currentBuild.ProfileName, name))
                        throw new InvalidOperationException("Не удалось переименовать профиль (имя занято или Default/Vanilla).");
                    _s.Profiles.SetActive(name);
                }
            }
            else if (_currentBuild.Build != null)
            {
                _currentBuild.Build.Name = name;
                _currentBuild.Build.Loader = (LegacyLoader)Math.Max(0, LoaderCombo.SelectedIndex);
                _s.Builds.Save(_currentBuild.Build);
            }
            SetStatus("Сохранено.");
            LoadBuilds();
            ReloadProfileCombo();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void BuildModCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingBuilds || _currentBuild == null) return;
        if ((sender as FrameworkElement)?.Tag is not ToggleRow row) return;
        var on = (sender as CheckBox)?.IsChecked == true;
        try
        {
            if (_currentBuild.IsModern)
            {
                _s.Profiles.SetMod(_currentBuild.ProfileName, row.Id, on, row.Version);
                ShowBuild(_currentBuild);
                ReloadProfileCombo();
            }
            else if (_currentBuild.Build != null)
            {
                var b = _currentBuild.Build;
                if (on) { if (!b.ModIds.Contains(row.Id)) b.ModIds.Add(row.Id); }
                else b.ModIds.Remove(row.Id);
                if (b.Loader == LegacyLoader.Vanilla) b.Loader = LegacyLoader.BepInEx;
                _s.Builds.Save(b);
                BuildDetailsSub.Text = $"DummyWar 0.0.5 · {b.LoaderText} · модов: {b.ModIds.Count}";
                BuildsList.Items.Refresh();
            }
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void LoaderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingBuilds || _currentBuild == null || _currentBuild.IsModern) return;
        if (_currentBuild.Build == null) return;
        _currentBuild.Build.Loader = (LegacyLoader)Math.Max(0, LoaderCombo.SelectedIndex);
        _s.Builds.Save(_currentBuild.Build);
        BuildDetailsSub.Text = $"DummyWar 0.0.5 · {_currentBuild.Build.LoaderText} · модов: {_currentBuild.Build.ModIds.Count}";
    }

    private async void LaunchBuild_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBuild == null) { Launch_Click(sender, e); return; }
        try
        {
            if (_currentBuild.IsModern)
            {
                _s.LaunchModern(_currentBuild.ProfileName);
                SetStatus("Запуск 0.0.6, профиль " + _currentBuild.ProfileName);
            }
            else if (_currentBuild.Build != null)
            {
                await LaunchLegacyBuildAsync(_currentBuild.Build);
            }
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task LaunchLegacyBuildAsync(BuildDefinition build)
    {
        await RunBusyAsync("Подготовка и запуск " + build.Name + "…", () =>
        {
            _s.PrepareLegacy(build);
            _s.LaunchLegacyWithoutPrepare(build);
        });
        SetStatus("Запуск сборки: " + build.Name);
    }

    private async void PrepareBuild_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBuild?.Build == null || _currentBuild.IsModern) { SetStatus("Выберите сборку 0.0.5."); return; }
        try
        {
            var build = _currentBuild.Build;
            await RunBusyAsync("Подготовка " + build.Name + "…", () => _s.PrepareLegacy(build));
            SetStatus("Сборка готова: " + build.BuildRoot);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void OpenBuildFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentBuild == null) return;
        if (_currentBuild.IsModern) ProcessUtil.OpenFolder(_s.Paths.ModernModsDir);
        else if (_currentBuild.Build != null)
            ProcessUtil.OpenFolder(_currentBuild.Build.BuildRoot);
    }

    private void BuildNameBox_TextChanged(object sender, TextChangedEventArgs e) { }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (PageBuilds.Visibility == Visibility.Visible && _currentBuild != null)
        {
            LaunchBuild_Click(sender, e);
            return;
        }
        try
        {
            if (_selectedKind == GameKind.Modern)
            {
                if (_s.ModernGame == null) throw new InvalidOperationException("DummyWar 0.0.6 не найдена.");
                var profile = ModernProfileCombo.SelectedItem as string ?? "Default";
                _s.LaunchModern(profile);
                SetStatus("Запуск 0.0.6, профиль " + profile);
            }
            else
            {
                if (_s.LegacyGame == null) throw new InvalidOperationException("DummyWar 0.0.5 не найдена.");
                var build = LegacyBuildCombo.SelectedItem as BuildDefinition ??
                            _s.Builds.All().FirstOrDefault(b => b.GameKind == GameKind.Legacy);
                if (build == null)
                    throw new InvalidOperationException("Нет сборки 0.0.5. Создайте её на вкладке «Сборки».");
                await LaunchLegacyBuildAsync(build);
            }
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ModernProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProfiles || !_loaded || _selectedKind != GameKind.Modern) return;
        if (ModernProfileCombo.SelectedItem is not string name) return;
        try
        {
            _s.Profiles.SetActive(name);
            SetStatus("Активный профиль 0.0.6: " + name);
            LoadBuilds();
        }
        catch (Exception ex) { ShowError(ex); }
    }

    // ------------------------------------------------------------------ install

    private async void AddArchive_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Выберите мод или миссию",
            Filter = "Моды и миссии DummyWar (*.zip;*.dwm;*.json)|*.zip;*.dwm;*.json|ZIP (*.zip)|*.zip|Пакет .dwm (*.dwm)|*.dwm|Миссия .json (*.json)|*.json|Все файлы (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true) await InstallFilesAsync(dlg.FileNames);
    }

    private async Task InstallFilesAsync(string[] paths)
    {
        var files = paths.Where(p => File.Exists(p) || Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) return;
        foreach (var file in files)
        {
            var source = file;
            string? tempZip = null;
            try
            {
                if (Directory.Exists(source))
                {
                    tempZip = Path.Combine(_s.Paths.CacheDir, "drop-" + Guid.NewGuid().ToString("N") + ".zip");
                    ZipFile.CreateFromDirectory(source, tempZip);
                    source = tempZip;
                }
                SetBusy(true, "Проверка " + Path.GetFileName(source) + "…");
                var inspection = _s.Inspector.Inspect(source);
                if (inspection.Kind == ContentKind.Unknown)
                    throw new InvalidDataException(inspection.Reason);
                var isMission = inspection.Kind == ContentKind.Mission;
                var adaptForModern = false;
                var incompatibleMaps = new List<string>();
                var target = inspection.Kind switch
                {
                    ContentKind.ModernPackage => "DummyWar 0.0.6 → Mods\\Packages",
                    ContentKind.Mission => "Документы → DummyWar\\Missions",
                    _ => "DummyWar 0.0.5 → библиотека / сборка"
                };
                var heading = string.IsNullOrWhiteSpace(inspection.SuggestedVersion)
                    ? inspection.SuggestedTitle
                    : inspection.SuggestedTitle + " " + inspection.SuggestedVersion;
                SetBusy(false, "");
                if (isMission)
                {
                    incompatibleMaps = inspection.Missions
                        .Where(m => !MissionMaps.IsModernCompatible(m.Map))
                        .Select(m => m.Map).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (incompatibleMaps.Count > 0)
                    {
                        var mapsText = string.Join(", ", incompatibleMaps.Select(m => MissionMaps.Describe(m)));
                        var warning =
                            $"Найдена: Миссия DummyWar\n{heading}\n\n" +
                            $"Карта миссии: {mapsText}.\n\n" +
                            "В DummyWar 0.0.6 этой карты нет — в игре доступна только SummerSteppe («Fields of Sorrow»). " +
                            "DummyWar 0.0.6 не показывает миссии для отсутствующих карт, поэтому в её списке Missions миссия не появится.\n\n" +
                            "Да — адаптировать для 0.0.6: заменить карту на SummerSteppe. Расстановка, координаты и брифинг сохранятся (на другой карте возможны неточности).\n" +
                            "Нет — установить как есть: миссия останется для DummyWar 0.0.5.\n" +
                            "Отмена — не устанавливать.";
                        var answer = MessageBox.Show(warning, "Установка миссии — карта отсутствует в 0.0.6", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                        if (answer == MessageBoxResult.Cancel)
                        {
                            ArchiveInspector.Cleanup(inspection);
                            continue;
                        }
                        adaptForModern = answer == MessageBoxResult.Yes;
                    }
                    else
                    {
                        var text = $"Найдена: Миссия DummyWar\n{heading}\n\nКуда: {target}\n\n{inspection.Reason}\n\nУстановить?";
                        if (MessageBox.Show(text, "Установка миссии", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                        {
                            ArchiveInspector.Cleanup(inspection);
                            continue;
                        }
                    }
                }
                else
                {
                    var text = $"Найден: {inspection.KindText}\n{heading}\n\nКуда: {target}\n\n{inspection.Reason}\n\nУстановить?";
                    if (MessageBox.Show(text, "Установка мода", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    {
                        ArchiveInspector.Cleanup(inspection);
                        continue;
                    }
                }
                // InstallArchive inspects the source again; do not keep the probe copy.
                ArchiveInspector.Cleanup(inspection);
                var build = _currentBuild?.Build;
                var profile = ModernProfileCombo.SelectedItem as string;
                var adapt = adaptForModern;
                SetBusy(true, (isMission ? "Установка миссии " : "Установка ") + inspection.SuggestedTitle + "…");
                var mod = await Task.Run(() => _s.InstallArchive(source, build, profile,
                    new Progress<string>(s => Dispatcher.BeginInvoke(new Action(() => SetStatus(s)))), "local", adapt));
                if (isMission)
                {
                    if (adapt && incompatibleMaps.Count > 0)
                        SetStatus("Миссия установлена и адаптирована для DummyWar 0.0.6: «" + mod.Title + "» → карта SummerSteppe (Fields of Sorrow). Запустите игру и выберите её в списке миссий.");
                    else if (incompatibleMaps.Count > 0)
                        SetStatus("Миссия установлена, но в DummyWar 0.0.6 не появится: карта " + string.Join(", ", incompatibleMaps) + " есть только в 0.0.5. Нажмите «Для 0.0.6» на вкладке «Миссии», чтобы адаптировать её.");
                    else
                        SetStatus("Миссия установлена: «" + mod.Title + "» → " + _s.Paths.MissionsDir + ". Запустите игру и выберите её в списке миссий.");
                    LoadMissions();
                    if (NavMissions.IsChecked != true) NavMissions.IsChecked = true;
                }
                else
                {
                    SetStatus("Установлено: " + mod.Title + (string.IsNullOrWhiteSpace(mod.Version) ? "" : " " + mod.Version));
                    if (mod.IsLegacy && !_s.BepInEx.IsInstalled)
                        SetStatus("Мод установлен. Для запуска 0.0.5 нужен BepInEx — установите его в настройках.");
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
            finally
            {
                if (tempZip != null) try { File.Delete(tempZip); } catch { }
                SetBusy(false, "");
                LoadLibrary();
                LoadBuilds();
                ReloadProfileCombo();
                ReloadLegacyBuildCombo();
            }
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DragDropEffects.Copy;
        DropOverlay.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        if (PageMigration.Visibility == Visibility.Visible)
            await AnalyzeMigrationFilesAsync(paths);
        else
            await InstallFilesAsync(paths);
    }

    // ------------------------------------------------------------------ catalog

    private void LoadCatalogCache()
    {
        try
        {
            var items = _s.Catalog.LoadCache();
            if (items.Count > 0) _allCatalog = items.Select(i => new CatalogRow { Item = i }).ToList();
            RefreshCatalogInstalledState();
            ApplyCatalogFilter();
            _ = LoadCatalogCoversAsync();
        }
        catch (Exception ex) { Log.Warn("catalog cache: " + ex.Message); }
    }

    private void ApplyCatalogFilter()
    {
        var q = (CatalogSearch.Text ?? "").Trim();
        var filter = Math.Max(0, CatalogFilter.SelectedIndex);
        var rows = _allCatalog.Where(r =>
            (q.Length == 0 || r.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
             r.Item.Author.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
             r.Item.Summary.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
             r.Item.Tags.Any(t => t.Contains(q, StringComparison.CurrentCultureIgnoreCase))) &&
            (filter == 0 || (filter == 1 && r.Item.Category == "0.0.5") || (filter == 2 && r.Item.Category == "0.0.6")))
            .ToList();
        // Local-only preference: keep the chosen catalogue item first without
        // changing the public source or release notes.
        var pinned = _s.Settings.Current.CatalogPinnedModId;
        if (!string.IsNullOrWhiteSpace(pinned))
        {
            rows = rows.Select((row, index) => new { row, index })
                .OrderByDescending(x => string.Equals(x.row.Item.Id, pinned, StringComparison.OrdinalIgnoreCase))
                .ThenBy(x => x.index)
                .Select(x => x.row)
                .ToList();
        }
        CatalogList.ItemsSource = rows;
        CatalogSummary.Text = $"Каталог dummywar.dev · показано {rows.Count} из {_allCatalog.Count}";
    }

    private void RefreshCatalogInstalledState()
    {
        if (_allCatalog.Count == 0) return;
        var mods = _allMods.Count > 0 ? _allMods.Select(m => m.Mod).ToList() : _s.Mods.All();
        foreach (var row in _allCatalog)
            row.Installed = FindInstalled(row.Item, mods);
    }

    private static InstalledMod? FindInstalled(CatalogItem item, IEnumerable<InstalledMod> mods)
    {
        foreach (var mod in mods)
        {
            if (!string.IsNullOrWhiteSpace(mod.CatalogId) &&
                string.Equals(mod.CatalogId, item.Id, StringComparison.OrdinalIgnoreCase))
                return mod;
        }

        foreach (var mod in mods)
        {
            if (string.IsNullOrWhiteSpace(mod.SourceArchive)) continue;
            var sourceName = Path.GetFileNameWithoutExtension(mod.SourceArchive);
            if (string.Equals(sourceName, item.Id, StringComparison.OrdinalIgnoreCase))
                return mod;
        }

        foreach (var mod in mods)
        {
            if (!string.Equals(mod.Source, "catalog", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(mod.Title, item.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mod.Title, item.Title, StringComparison.OrdinalIgnoreCase))
                return mod;
        }

        return null;
    }

    private void CatalogSearch_TextChanged(object sender, TextChangedEventArgs e) { if (!_loaded) return; ApplyCatalogFilter(); }
    private void CatalogFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_loaded) return; ApplyCatalogFilter(); }

    private async void RefreshCatalog_Click(object sender, RoutedEventArgs e) => await RefreshCatalogAsync();

    private async Task RefreshCatalogAsync()
    {
        try
        {
            SetBusy(true, "Загрузка каталога dummywar.dev…");
            var items = await _s.RefreshCatalogAsync(new Progress<string>(s =>
                Dispatcher.BeginInvoke(new Action(() => SetStatus(s)))));
            _allCatalog = items.Select(i => new CatalogRow { Item = i }).ToList();
            RefreshCatalogInstalledState();
            ApplyCatalogFilter();
            SetStatus($"Каталог обновлён: {items.Count} модов.");
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, ""); }
    }

    private async Task LoadCatalogCoversAsync()
    {
        var rows = _allCatalog.Where(r => !string.IsNullOrWhiteSpace(r.Item.CoverId) && r.Cover == null).ToList();
        if (rows.Count == 0) return;
        var cacheDir = Path.Combine(_s.Paths.CacheDir, "covers");
        try { Directory.CreateDirectory(cacheDir); } catch { return; }
        using var gate = new SemaphoreSlim(4);
        var jobs = rows.Select(async row =>
        {
            await gate.WaitAsync();
            try
            {
                var coverId = row.Item.CoverId;
                var cache = Path.Combine(cacheDir, ModStore.SafeName(coverId) + ".img");
                byte[]? bytes = null;
                if (File.Exists(cache))
                {
                    try { bytes = await File.ReadAllBytesAsync(cache); } catch { }
                }
                if (bytes == null || bytes.Length == 0)
                {
                    bytes = await _s.Catalog.FetchCoverAsync(coverId);
                    if (bytes != null && bytes.Length > 0)
                    {
                        try { await File.WriteAllBytesAsync(cache, bytes); } catch { }
                    }
                }
                if (bytes == null || bytes.Length == 0) return;
                var image = DecodeCover(bytes);
                if (image == null) return;
                _ = Dispatcher.BeginInvoke(new Action(() => row.Cover = image));
            }
            catch { }
            finally { gate.Release(); }
        });
        await Task.WhenAll(jobs);
    }

    private static ImageSource? DecodeCover(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 320;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private async void InstallCatalogMod_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CatalogRow row) return;
        var busy = false;
        try
        {
            SetBusy(true, "Проверка " + row.Title + "…");
            busy = true;

            var installed = row.Installed ?? FindInstalled(row.Item, _allMods.Select(m => m.Mod));
            if (installed != null)
            {
                var where = installed.IsModern ? "из профиля 0.0.6" : "из сборок 0.0.5";
                if (MessageBox.Show($"Удалить «{row.Title}»?\n\nМод будет удалён из библиотеки и {where}.",
                        "Удаление мода", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                SetStatus("Удаление " + row.Title + "…");
                _s.RemoveMod(installed);
                row.Installed = null;
                SetStatus("Удалено: " + row.Title);
                return;
            }

            SetStatus("Загрузка карточки " + row.Title + "…");
            var detail = await _s.Catalog.GetAsync(row.Item.Id);
            var item = detail ?? row.Item;

            if (item.External)
            {
                var url = item.DownloadUrl;
                var page = "https://www.dummywar.dev/mods/view/" + Uri.EscapeDataString(item.Id);
                var text = "Автор разместил мод на внешнем сайте.\n\nАвтоматическая установка для внешних ссылок недоступна.";
                if (!string.IsNullOrWhiteSpace(url)) text += "\n\nСсылка: " + url;
                text += "\n\nОткрыть страницу мода, где находится ссылка автора?";
                if (MessageBox.Show(text, "Внешний мод", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                    Process.Start(new ProcessStartInfo { FileName = page, UseShellExecute = true });
                return;
            }

            if (item.Category == "0.0.5" && !_s.BepInEx.IsInstalled)
            {
                if (MessageBox.Show("Для DLL-модов 0.0.5 нужен BepInEx. Скачать официальный BepInEx 5.4.23.6 x64 сейчас?",
                        "BepInEx", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                await _s.EnsureBepInExAsync(new Progress<string>(s => SetStatus(s)));
                UpdateBepInExStatus();
            }

            SetStatus("Установка " + item.Title + "…");
            var settled = false;
            await _s.InstallCatalogAsync(item, _currentBuild?.Build,
                ModernProfileCombo.SelectedItem as string,
                new Progress<string>(s =>
                {
                    if (settled) return;
                    if (Dispatcher.CheckAccess()) SetStatus(s);
                    else Dispatcher.BeginInvoke(new Action(() => { if (!settled) SetStatus(s); }));
                }));
            settled = true;
            SetStatus("Установлено из каталога: " + item.Title);
        }
        catch (Exception ex) { busy = false; ShowError(ex); }
        finally
        {
            if (busy) SetBusy(false, "");
            LoadLibrary();
            LoadBuilds();
            ReloadProfileCombo();
            ReloadLegacyBuildCombo();
        }
    }

    // ------------------------------------------------------------------ migration

    private void LoadMigrationReports()
    {
        if (!_loaded) return;
        try
        {
            var dir = Path.Combine(_s.Paths.BaseDir, "migration");
            var previous = _currentMigration?.Report.OutputDir;
            var rows = new List<MigrationRow>();
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.GetFiles(dir, "report.json", SearchOption.AllDirectories))
                {
                    var report = Json.Read<MigrationReport>(file);
                    if (report != null) rows.Add(new MigrationRow { Report = report });
                }
            }
            _migrationRows = rows.OrderByDescending(r => r.Report.CreatedAt).ToList();
            MigrationList.ItemsSource = _migrationRows;
            var selected = _migrationRows.FirstOrDefault(r => r.Report.OutputDir == previous) ??
                           _migrationRows.FirstOrDefault();
            MigrationList.SelectedItem = selected;
            ShowMigration(selected);
            if (_migrationRows.Count == 0)
                MigrationReportText.Text = "Отчётов пока нет.\n\nНажмите «Анализировать ZIP / DLL» или перетащите архив 0.0.5 в это окно.\n\nАнализатор покажет, что можно извлечь (ассеты, конфиги, миссии) и что требует ручного переноса в DWSDK/Lua.";
        }
        catch (Exception ex)
        {
            Log.Warn("migration reports: " + ex.Message);
            MigrationReportText.Text = "Не удалось прочитать отчёты: " + ex.Message;
        }
    }

    private void ShowMigration(MigrationRow? row)
    {
        _currentMigration = row;
        if (row == null)
        {
            if (_migrationRows.Count == 0)
                MigrationReportText.Text = "Отчётов пока нет. Нажмите «Анализировать ZIP / DLL» или перетащите архив 0.0.5.";
            return;
        }
        try
        {
            MigrationReportText.Text = File.Exists(row.Report.MarkdownPath)
                ? File.ReadAllText(row.Report.MarkdownPath)
                : row.Report.Summary;
            MigrationReportText.ScrollToHome();
        }
        catch (Exception ex) { MigrationReportText.Text = "Ошибка чтения отчёта: " + ex.Message; }
    }

    private void MigrationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        ShowMigration(MigrationList.SelectedItem as MigrationRow);
    }

    private async void AnalyzeMigration_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Выберите мод 0.0.5 для анализа",
            Filter = "Моды 0.0.5 (*.zip;*.dll)|*.zip;*.dll|ZIP (*.zip)|*.zip|DLL (*.dll)|*.dll|Все файлы (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true) await AnalyzeMigrationFilesAsync(dlg.FileNames);
    }

    private async Task AnalyzeMigrationFilesAsync(string[] paths)
    {
        var inputs = paths.Where(p => File.Exists(p) || Directory.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var input in inputs)
        {
            try
            {
                SetBusy(true, "Миграционный анализ: " + Path.GetFileName(input) + "…");
                var report = await Task.Run(() => _s.Migration.Analyze(input, null,
                    new Progress<string>(s => Dispatcher.BeginInvoke(new Action(() => SetStatus(s))))));
                var row = new MigrationRow { Report = report };
                _migrationRows.Insert(0, row);
                MigrationList.ItemsSource = null;
                MigrationList.ItemsSource = _migrationRows;
                MigrationList.SelectedItem = row;
                ShowMigration(row);
                SetStatus($"Анализ готов: {report.Title} — {report.Verdict}. Отчёт: {report.MarkdownPath}");
            }
            catch (Exception ex) { ShowError(ex); }
            finally { SetBusy(false, null); }
        }
    }

    private void OpenMigrationRoot_Click(object sender, RoutedEventArgs e) =>
        ProcessUtil.OpenFolder(Path.Combine(_s.Paths.BaseDir, "migration"));

    private void OpenMigrationReport_Click(object sender, RoutedEventArgs e)
    {
        if (_currentMigration == null) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _currentMigration.Report.MarkdownPath,
                UseShellExecute = true
            });
        }
        catch { ProcessUtil.OpenFolder(_currentMigration.Report.OutputDir); }
    }

    private void OpenMigrationReportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentMigration != null) ProcessUtil.OpenFolder(_currentMigration.Report.OutputDir);
    }

    private void OpenMigrationSkeleton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentMigration != null) ProcessUtil.OpenFolder(_currentMigration.Report.SkeletonDir);
    }

    // ------------------------------------------------------------------ settings

    private void BrowseModern_Click(object sender, RoutedEventArgs e) => BrowseGame(GameKind.Modern);
    private void BrowseLegacy_Click(object sender, RoutedEventArgs e) => BrowseGame(GameKind.Legacy);

    private void BrowseGame(GameKind kind)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Укажите DummyWar.exe",
            Filter = "DummyWar.exe|DummyWar.exe|Исполняемые файлы (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            _s.SetGamePath(kind, Path.GetDirectoryName(dlg.FileName)!);
            RefreshGamesUi();
            SetStatus("Путь сохранён: " + Path.GetDirectoryName(dlg.FileName));
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void DetectGames_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _s.RefreshGames();
            RefreshGamesUi();
            SetStatus(_s.Games.Count == 0 ? "Игра не найдена. Укажите путь вручную." : "Найдено установок: " + _s.Games.Count);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void InstallBepInEx_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true, "Скачивание BepInEx 5.4.23.6 x64…");
            await _s.EnsureBepInExAsync(new Progress<string>(s =>
                Dispatcher.BeginInvoke(new Action(() => SetStatus(s)))));
            UpdateBepInExStatus();
            SetStatus("BepInEx установлен: " + _s.Paths.BepInExDir);
        }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false, ""); }
    }

    private void SettingChanged(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _s.Settings.Current.LaunchModernViaLauncher = LaunchViaLauncherCheck.IsChecked == true;
        _s.Settings.Save();
    }

    private void OpenModernFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_s.ModernGame != null) ProcessUtil.OpenFolder(_s.ModernGame.Root);
        else ProcessUtil.OpenFolder(_s.Paths.ModernModsDir);
    }

    private void OpenLegacyFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_s.LegacyGame != null) ProcessUtil.OpenFolder(_s.LegacyGame.Root);
        else SetStatus("DummyWar 0.0.5 не найдена.");
    }

    private void OpenBepInExFolder_Click(object sender, RoutedEventArgs e) => ProcessUtil.OpenFolder(_s.Paths.BepInExDir);
    private void OpenGameMods_Click(object sender, RoutedEventArgs e) => ProcessUtil.OpenFolder(_s.Paths.ModernModsDir);
    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo { FileName = "notepad.exe", Arguments = '"' + (_s.Paths.LogFile) + '"', UseShellExecute = true }); }
        catch { ProcessUtil.OpenFolder(_s.Paths.LogsDir); }
    }

    // ------------------------------------------------------------------ helpers

    private void SetBusy(bool busy, string? status)
    {
        if (busy)
        {
            _busy++;
            StatusProgress.Visibility = Visibility.Visible;
            StatusProgress.IsIndeterminate = true;
            if (status != null) StatusText.Text = status;
        }
        else
        {
            _busy = Math.Max(0, _busy - 1);
            if (_busy == 0)
            {
                StatusProgress.Visibility = Visibility.Collapsed;
                StatusProgress.IsIndeterminate = false;
            }
        }
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
    }

    private async Task RunBusyAsync(string status, Action work)
    {
        try
        {
            SetBusy(true, status);
            await Task.Run(work);
        }
        finally { SetBusy(false, null); }
    }

    private void ShowError(Exception ex)
    {
        try { Log.Error("UI action", ex); } catch { }
        SetBusy(false, null);
        MessageBox.Show(ex.Message, "DummyWar Content Manager", MessageBoxButton.OK, MessageBoxImage.Error);
        SetStatus("Ошибка: " + ex.Message);
    }

    private static string? Prompt(string title, string label, string def)
    {
        var window = new Window
        {
            Title = title,
            Width = 440,
            Height = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)Application.Current.Resources["Bg"],
            Foreground = (Brush)Application.Current.Resources["Text"]
        };
        var panel = new DockPanel { Margin = new Thickness(18) };
        var labelBlock = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(labelBlock, Dock.Top);
        panel.Children.Add(labelBlock);
        var input = new TextBox { Text = def, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(input, Dock.Top);
        panel.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "OK", Width = 84, IsDefault = true };
        var cancel = new Button { Content = "Отмена", Width = 84, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        window.Content = panel;
        string? result = null;
        ok.Click += (_, _) => { result = input.Text.Trim(); window.DialogResult = true; };
        window.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return window.ShowDialog() == true ? result : null;
    }
}
