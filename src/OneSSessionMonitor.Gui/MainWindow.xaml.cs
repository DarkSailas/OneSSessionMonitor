using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using OneSSessionMonitor.Core.Models;
using OneSSessionMonitor.Core.Ras;
using OneSSessionMonitor.Core.Services;
using OneSSessionMonitor.Core.Slk;
using OneSSessionMonitor.Core.State;
using OneSSessionMonitor.Core.Update;

namespace OneSSessionMonitor.Gui;

public sealed class GuiSessionState
{
    public string SearchFilter { get; set; } = string.Empty;
    public string SelectedBase { get; set; } = "Все базы";
    public string SelectedApp { get; set; } = "Все клиенты";
    public string SelectedStatusFilter { get; set; } = "ALL";
    public bool IsDryRun { get; set; } = false;
    public bool ShowAllUsers { get; set; } = false;
    public bool AutoRefreshEnabled { get; set; } = true;
    public int AutoRefreshSeconds { get; set; } = AutoRefreshInterval.DefaultSeconds;
    public GuiWindowPlacement? WindowPlacement { get; set; }
}

public sealed record GuiWindowPlacement(double Width, double Height, bool IsMaximized)
{
    internal bool HasValidSize =>
        double.IsFinite(Width) && Width > 0 && double.IsFinite(Height) && Height > 0;
}

public partial class MainWindow : Window
{
    private CancellationTokenSource? _scanCts;
    private readonly ISessionMonitorService _cleanerService;
    private readonly ISlkClient _slkClient;
    private readonly CleanerState _cleanerState;
    private readonly IConfiguration _configuration;
    private SessionMonitorOptions _options;
    private bool _isSettingsDirty = false;

    private readonly List<V8SessionInfo> _allSessions = [];
    private readonly SessionRows _viewSessions = new();
    private readonly ConcurrentQueue<string> _racLog = new();
    private readonly DispatcherTimer _racLogTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _filterTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
    private bool _updatingFilters = true;
    private bool _hasSnapshot;
    private bool _exportInProgress;
    private string? _savedBase;
    private string? _savedApp;

    private string _currentStatusFilter = "ALL"; // "ALL", "SLEEPING", "FROZEN", "ACTIVE", "SLK"
    private readonly string _stateFilePath = Path.Combine(AppContext.BaseDirectory, "gui_state.json");
    private WindowState _lastVisibleWindowState;

    private static readonly string[] ScheduleModeNames = ["Через интервал", "Ежедневно в указанное время"];
    private static readonly string[] ScheduleUnitNames = ["минут", "часов"];
    private static readonly Regex ServerAddressRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*(:\d{1,5})?$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions SettingsJsonOptions = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    private readonly ObservableCollection<string> _extraServers = [];
    private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly DispatcherTimer _autoRefreshTimer = new();
    private DateTime? _nextScheduledRun;
    private readonly GitHubUpdateClient _updateClient;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private bool _updateCheckRunning;

    // Опрос, очистка, завершение сеансов и установка обновления не должны идти одновременно.
    // Состояние кнопок для этого не годится: пока открыт диалог подтверждения, они ещё активны.
    private bool _operationRunning;

    private bool TryBeginOperation()
    {
        if (_operationRunning) return false;
        _operationRunning = true;
        return true;
    }

    private void EndOperation()
    {
        _operationRunning = false;
        UpdateSelectionActions();
    }

    private void GridSessions_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionActions();

    private void UpdateSelectionActions()
    {
        if (BtnTerminateSelected != null && GridSessions != null)
            BtnTerminateSelected.IsEnabled = !_operationRunning && GridSessions.SelectedItems.Count > 0;
    }

    public MainWindow()
    {
        InitializeComponent();
        TxtAppVersion.Text = $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "—"}";
        TxtAppBuildDate.Text = GetAppBuildTimestamp();

        _cleanerService = App.ServiceProvider.GetRequiredService<ISessionMonitorService>();
        _slkClient = App.ServiceProvider.GetRequiredService<ISlkClient>();
        _cleanerState = App.ServiceProvider.GetRequiredService<CleanerState>();
        _configuration = App.ServiceProvider.GetRequiredService<IConfiguration>();
        _options = App.ServiceProvider.GetRequiredService<IOptions<SessionMonitorOptions>>().Value;

        _updateClient = App.ServiceProvider.GetRequiredService<GitHubUpdateClient>();

        GridSessions.ItemsSource = _viewSessions;
        LstExtraServers.ItemsSource = _extraServers;
        CfgScheduleMode.ItemsSource = ScheduleModeNames;
        CfgScheduleIntervalUnit.ItemsSource = ScheduleUnitNames;
        RacProcessExecutor.OnRacLog += HandleRacLogMessage;

        LoadSettingsToUi();
        RestoreWindowPlacement(RestoreGuiSessionState()?.WindowPlacement);
        if (_options.DryRun)
        {
            ChkDryRun.IsChecked = true;
            ChkDryRun.IsEnabled = false;
            ChkDryRun.ToolTip = "Симуляция очистки включена в appsettings.json";
            ToolTipService.SetShowOnDisabled(ChkDryRun, true);
        }
        HookUpSettingsDirtyTracking();
        _filterTimer.Tick += (_, _) => FilterChanged_Handler(this, EventArgs.Empty);
        _updatingFilters = false;
        ApplyFilter();
        _racLogTimer.Tick += (_, _) => FlushRacLog();
        _racLogTimer.Start();

        _scheduleTimer.Tick += ScheduleTimer_Tick;
        RestartSchedule();

        // Подписываемся после восстановления состояния, чтобы оно не перезапускало таймер по нескольку раз
        _autoRefreshTimer.Tick += AutoRefreshTimer_Tick;
        ChkAutoRefresh.Checked += (_, _) => RestartAutoRefresh();
        ChkAutoRefresh.Unchecked += (_, _) => RestartAutoRefresh();
        TxtAutoRefreshSeconds.TextChanged += (_, _) => RestartAutoRefresh();
        RestartAutoRefresh();

        Closing += MainWindow_Closing;
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _scheduleTimer.Stop();
        _autoRefreshTimer.Stop();
        _filterTimer.Stop();
        _racLogTimer.Stop();
        RacProcessExecutor.OnRacLog -= HandleRacLogMessage;
        _lifetimeCts.Cancel();
        SaveGuiSessionState();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_options.AutoUpdateEnabled)
        {
            await CheckForUpdatesAsync(manual: false);
        }
    }

    // ── Расписание автоматической очистки ──────────────────────────────────

    private void RestartSchedule()
    {
        _nextScheduledRun = _options.GetSchedule().GetNextRun(DateTime.Now);
        UpdateScheduleNextText();

        if (_nextScheduledRun is null)
        {
            _scheduleTimer.Stop();
        }
        else
        {
            _scheduleTimer.Start();
        }
    }

    private void UpdateScheduleNextText()
    {
        TxtScheduleNext.Text = _nextScheduledRun is { } next
            ? $"Следующий запуск: {next:dd.MM.yyyy HH:mm}"
            : "Расписание выключено";
    }

    private async void ScheduleTimer_Tick(object? sender, EventArgs e)
    {
        if (_nextScheduledRun is not { } due || DateTime.Now < due) return;

        // Идёт опрос, очистка или завершение сеансов — попробуем на следующем тике
        if (!TryBeginOperation()) return;

        try
        {
            _nextScheduledRun = _options.GetSchedule().GetNextRun(DateTime.Now);
            UpdateScheduleNextText();

            RacProcessExecutor.Log("=== ЗАПУСК ОЧИСТКИ ПО РАСПИСАНИЮ ===");
            await RunCleanAsync(ChkDryRun.IsChecked == true || _options.DryRun, interactive: false);
        }
        finally
        {
            EndOperation();
        }
    }


    // ── Автообновление списка сеансов и лицензий ───────────────────────────

    private void RestartAutoRefresh()
    {
        _autoRefreshTimer.Stop();

        bool enabled = ChkAutoRefresh.IsChecked == true;
        bool valid = AutoRefreshInterval.TryParseSeconds(TxtAutoRefreshSeconds.Text, out int seconds);

        // Неверный интервал подсвечиваем и не опрашиваем, пока его не исправят
        if (valid || !enabled)
        {
            TxtAutoRefreshSeconds.ClearValue(ForegroundProperty);
        }
        else
        {
            TxtAutoRefreshSeconds.Foreground = (Brush)FindResource("StatusFrozenFg");
        }

        if (valid && AutoRefreshInterval.Get(enabled, seconds) is { } interval)
        {
            _autoRefreshTimer.Interval = interval;
            _autoRefreshTimer.Start();
        }
    }

    private async void AutoRefreshTimer_Tick(object? sender, EventArgs e)
    {
        // Идёт опрос, очистка или завершение сеансов — они сами перечитают список
        if (!TryBeginOperation()) return;

        // Интервал отсчитываем от конца опроса, иначе долгий опрос сразу запустит следующий
        _autoRefreshTimer.Stop();
        try
        {
            await RefreshSessionsInternalAsync(keepView: true);
        }
        catch (Exception ex)
        {
            RacProcessExecutor.Log($"[ОШИБКА АВТООБНОВЛЕНИЯ] {ex.Message}");
        }
        finally
        {
            EndOperation();
            if (!_lifetimeCts.IsCancellationRequested) RestartAutoRefresh();
        }
    }

    private static string SessionKey(V8SessionInfo session) =>
        $"{session.Server}|{session.ClusterId}|{session.SessionId}";

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer) return viewer;
            if (FindScrollViewer(child) is { } nested) return nested;
        }

        return null;
    }

    private void ShowSlkStatus(SlkServerStatus slkStatus, int industryLic)
    {
        if (slkStatus.IsConnected && slkStatus.TotalLicenses > 0)
        {
            TxtIndustryLicCount.Text = $"{slkStatus.InUseLicenses} / {slkStatus.TotalLicenses}";
            TxtSlkStatusSub.Text = $"Свободно: {slkStatus.FreeLicenses} (Ключей: {slkStatus.TotalKeys})";
        }
        else if (slkStatus.IsConnected)
        {
            TxtIndustryLicCount.Text = $"{slkStatus.InUseLicenses}";
            TxtSlkStatusSub.Text = $"СЛК активен (Ключей: {slkStatus.TotalKeys})";
        }
        else
        {
            TxtIndustryLicCount.Text = industryLic > 0 ? industryLic.ToString() : "—";
            TxtSlkStatusSub.Text = "СЛК недоступен";
        }

        TxtSlkStatusSub.ToolTip = $"Обновлено в {DateTime.Now:HH:mm:ss}";
    }

    // ── Дополнительные серверы ─────────────────────────────────────────────

    private static bool TryParseServerAddress(string text, out OneCServerEndpoint endpoint)
    {
        endpoint = new OneCServerEndpoint(string.Empty);
        if (!ServerAddressRegex.IsMatch(text)) return false;

        int colon = text.IndexOf(':');
        if (colon >= 0 && (!int.TryParse(text.AsSpan(colon + 1), out int port) || port is < 1 or > 65535))
        {
            return false;
        }

        endpoint = OneCServerEndpoint.Parse(text);
        return true;
    }

    private static string EndpointKey(OneCServerEndpoint endpoint) => $"{endpoint.Host}:{endpoint.RasPort}";

    private void BtnAddServer_Click(object sender, RoutedEventArgs e)
    {
        string text = CfgNewServer.Text.Trim();
        if (!TryParseServerAddress(text, out var endpoint))
        {
            MessageBox.Show(this, "Укажите адрес сервера в формате «хост» или «хост:порт RAS» (порт от 1 до 65535).", "Дополнительный сервер", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string key = EndpointKey(endpoint);
        // Основной сервер может быть ещё не заполнен или введён с ошибкой — тогда сравнивать не с чем
        bool isMain = TryParseServerAddress(CfgServer.Text.Trim(), out var main)
            && string.Equals(EndpointKey(main), key, StringComparison.OrdinalIgnoreCase);
        bool exists = _extraServers.Any(s => TryParseServerAddress(s, out var existing)
            && string.Equals(EndpointKey(existing), key, StringComparison.OrdinalIgnoreCase));
        if (isMain || exists)
        {
            MessageBox.Show(this, $"Сервер {endpoint.DisplayAddress} уже есть в списке.", "Дополнительный сервер", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _extraServers.Add(endpoint.DisplayAddress);
        CfgNewServer.Clear();
        MarkSettingsDirty();
    }

    private void CfgNewServer_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            BtnAddServer_Click(sender, e);
        }
    }

    private void BtnRemoveServer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string address } && _extraServers.Remove(address))
        {
            MarkSettingsDirty();
        }
    }

    // ── Обновление программы ───────────────────────────────────────────────

    private async void VersionBadge_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync(manual: true);
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateCheckRunning) return;
        _updateCheckRunning = true;

        bool buttonsLocked = false;
        try
        {
            var token = _lifetimeCts.Token;
            var current = typeof(MainWindow).Assembly.GetName().Version ?? new Version(1, 5, 0);

            var update = await _updateClient.CheckAsync(current, token);
            if (update is null)
            {
                if (manual)
                {
                    MessageBox.Show(this, $"Установлена актуальная версия {current.ToString(3)}.", "Обновление", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                return;
            }

            var answer = MessageBox.Show(this,
                $"Доступна версия {update.Version.ToString(3)} (установлена {current.ToString(3)}).\nЗагрузить и установить обновление? Программа будет перезапущена.",
                "Обновление", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            string exePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("Не удалось определить путь к исполняемому файлу программы.");

            if (!TryBeginOperation())
            {
                MessageBox.Show(this, "Дождитесь окончания текущей операции и повторите проверку обновлений.", "Обновление", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            BtnRefresh.IsEnabled = false;
            BtnCleanSleeping.IsEnabled = false;
            BtnTerminateSelected.IsEnabled = false;
            buttonsLocked = true;
            TxtStatusMessage.Text = $"Загрузка обновления {update.Version.ToString(3)}...";
            DotStatus.Fill = (Brush)FindResource("StatusSleepingFg");

            await GuiUpdateInstaller.InstallAsync(_updateClient, update, AppContext.BaseDirectory, Path.GetFileName(exePath), token);
            RacProcessExecutor.Log($"[ОБНОВЛЕНИЕ] Установлена версия {update.Version.ToString(3)}, перезапуск.");

            SaveGuiSessionState();
            try
            {
                using var restarted = Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                // Файлы уже заменены: это не сбой обновления, программу достаточно запустить вручную
                RacProcessExecutor.Log($"[ОБНОВЛЕНИЕ] Не удалось перезапустить программу: {ex.Message}");
                MessageBox.Show(this,
                    $"Версия {update.Version.ToString(3)} установлена, но перезапустить программу не удалось:\n{ex.Message}\n\nЗапустите её вручную.",
                    "Обновление", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            Application.Current.Shutdown();
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // Окно закрывается — проверку прерываем молча
        }
        catch (Exception ex)
        {
            RacProcessExecutor.Log($"[ОБНОВЛЕНИЕ] Ошибка: {ex.Message}");
            if (manual || buttonsLocked)
            {
                MessageBox.Show(this, $"Не удалось выполнить обновление:\n{ex.Message}", "Обновление", MessageBoxButton.OK, MessageBoxImage.None);
            }
            if (buttonsLocked)
            {
                TxtStatusMessage.Text = "Обновление не установлено.";
                DotStatus.Fill = (Brush)FindResource("StatusFrozenFg");
            }
        }
        finally
        {
            if (buttonsLocked)
            {
                BtnRefresh.IsEnabled = true;
                BtnCleanSleeping.IsEnabled = true;
                UpdateSelectionActions();
                EndOperation();
            }
            _updateCheckRunning = false;
        }
    }

    private void RestoreWindowPlacement(GuiWindowPlacement? placement)
    {
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        var savedPlacement = placement is { HasValidSize: true } ? placement : null;
        Width = Math.Clamp(savedPlacement?.Width ?? Width, MinWidth, workArea.Width);
        Height = Math.Clamp(savedPlacement?.Height ?? Height, MinHeight, workArea.Height);
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2;
        WindowState = savedPlacement?.IsMaximized == false ? WindowState.Normal : WindowState.Maximized;
        _lastVisibleWindowState = WindowState;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
        {
            _lastVisibleWindowState = WindowState;
        }
        base.OnStateChanged(e);
    }

    private GuiSessionState? RestoreGuiSessionState()
    {
        try
        {
            if (File.Exists(_stateFilePath))
            {
                string json = File.ReadAllText(_stateFilePath);
                var state = JsonSerializer.Deserialize<GuiSessionState>(json);
                if (state != null)
                {
                    _savedBase = state.SelectedBase;
                    _savedApp = state.SelectedApp;
                    TxtSearchFilter.Text = state.SearchFilter ?? string.Empty;
                    _currentStatusFilter = state.SelectedStatusFilter ?? "ALL";
                    ChkDryRun.IsChecked = state.IsDryRun;
                    TglShowAllUsers.IsChecked = state.ShowAllUsers;
                    ChkAutoRefresh.IsChecked = state.AutoRefreshEnabled;
                    TxtAutoRefreshSeconds.Text = Math.Clamp(state.AutoRefreshSeconds, AutoRefreshInterval.MinSeconds, AutoRefreshInterval.MaxSeconds).ToString();

                    ChipAll.IsChecked = _currentStatusFilter == "ALL";
                    ChipSleeping.IsChecked = _currentStatusFilter == "SLEEPING";
                    ChipFrozen.IsChecked = _currentStatusFilter == "FROZEN";
                    ChipActive.IsChecked = _currentStatusFilter == "ACTIVE";
                    ChipSlk.IsChecked = _currentStatusFilter == "SLK";
                    return state;
                }
            }
        }
        catch { }
        return null;
    }

    private void SaveGuiSessionState()
    {
        try
        {
            var bounds = RestoreBounds;
            var state = new GuiSessionState
            {
                SearchFilter = TxtSearchFilter.Text,
                SelectedBase = CmbBaseFilter?.SelectedItem as string ?? _savedBase ?? "Все базы",
                SelectedApp = CmbAppFilter?.SelectedItem as string ?? _savedApp ?? "Все клиенты",
                SelectedStatusFilter = _currentStatusFilter,
                IsDryRun = ChkDryRun.IsChecked == true,
                ShowAllUsers = TglShowAllUsers.IsChecked == true,
                AutoRefreshEnabled = ChkAutoRefresh.IsChecked == true,
                AutoRefreshSeconds = AutoRefreshInterval.TryParseSeconds(TxtAutoRefreshSeconds.Text, out int autoRefreshSeconds)
                    ? autoRefreshSeconds
                    : AutoRefreshInterval.DefaultSeconds,
                WindowPlacement = new GuiWindowPlacement(
                    bounds.IsEmpty ? Width : bounds.Width,
                    bounds.IsEmpty ? Height : bounds.Height,
                    _lastVisibleWindowState == WindowState.Maximized)
            };
            string json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_stateFilePath, json);
        }
        catch { }
    }

    private void LoadSettingsToUi()
    {
        CfgServer.Text = _options.Server;
        CfgClusterAdminUser.Text = _options.ClusterAdminUser ?? string.Empty;
        CfgClusterAdminPassword.Password = _options.ClusterAdminPassword ?? string.Empty;
        CfgRacPath.Text = _options.RacPath ?? string.Empty;
        CfgSlkServer.Text = _options.SlkServerEndpoint ?? string.Empty;
        CfgSlkUser.Text = _options.SlkUser ?? string.Empty;
        CfgSlkPassword.Password = _options.SlkPassword ?? string.Empty;
        CfgOnlyHibernate.IsChecked = _options.OnlyHibernate;
        CfgMinMinutes.Text = _options.MinHibernateMinutes.ToString();
        CfgCleanFrozen.IsChecked = _options.CleanFrozenSessions;
        CfgMaxDbProcMinutes.Text = _options.MaxDbProcMinutes.ToString();
        CfgMaxCallDurationMinutes.Text = _options.MaxCallDurationMinutes.ToString();
        CfgExcludedUsers.Text = string.Join(", ", _options.ExcludedUsers.Distinct(StringComparer.OrdinalIgnoreCase));
        CfgExcludedBases.Text = string.Join(", ", _options.ExcludedInfoBases.Distinct(StringComparer.OrdinalIgnoreCase));
        CfgExcludedAppIds.Text = string.Join(", ", _options.ExcludedAppIds.Count > 0 
            ? _options.ExcludedAppIds.Distinct(StringComparer.OrdinalIgnoreCase) 
            : ["Designer"]);

        _extraServers.Clear();
        foreach (string address in (_options.AdditionalServers ?? []).Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            _extraServers.Add(address.Trim());
        }

        CfgScheduleEnabled.IsChecked = _options.ScheduleEnabled;
        CfgScheduleMode.SelectedIndex = _options.GetSchedule().Mode == CleanScheduleMode.Daily ? 1 : 0;
        CfgScheduleIntervalValue.Text = _options.ScheduleIntervalValue.ToString();
        CfgScheduleIntervalUnit.SelectedIndex = string.Equals(_options.ScheduleIntervalUnit, "Hours", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        CfgScheduleDailyTime.Text = _options.ScheduleDailyTime;
        CfgAutoUpdate.IsChecked = _options.AutoUpdateEnabled;

        TxtServerEndpoint.Text = string.Join(", ", _options.GetEndpoints().Select(ep => ep.DisplayAddress));
        SetSettingsDirty(false);
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!SessionsTab.IsSelected) return;

        var modifiers = Keyboard.Modifiers;
        if ((e.Key == Key.F5 && modifiers == ModifierKeys.None)
            || (e.Key == Key.R && modifiers == ModifierKeys.Control))
        {
            e.Handled = true;
            if (BtnRefresh.IsEnabled) BtnRefresh_Click(sender, e);
        }
        else if (e.Key == Key.E && modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (BtnExportExcel.IsEnabled) BtnExportExcel_Click(sender, e);
        }
        else if (e.Key == Key.Escape && modifiers == ModifierKeys.None && TxtSearchFilter.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            BtnResetFilters_Click(sender, e);
        }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginOperation()) return;

        try
        {
            await RefreshSessionsInternalAsync();
        }
        finally
        {
            EndOperation();
        }
    }

    /// <summary>
    /// Опрашивает серверы и перестраивает таблицу. Ошибки отображаются в статусе и журнале.
    /// При keepView = true (автообновление) таблица не очищается на время опроса, а выделение и прокрутка
    /// сохраняются; если опрос не удался, на экране остаются прежние данные.
    /// </summary>
    private async Task RefreshSessionsInternalAsync(bool keepView = false)
    {
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _scanCts = scan;
        var token = scan.Token;

        BtnRefresh.IsEnabled = false;
        BtnCleanSleeping.IsEnabled = false;
        BtnTerminateSelected.IsEnabled = false;
        if (BtnCancelScan != null) BtnCancelScan.Visibility = Visibility.Visible;
        SetRasStatus("Опрос…", "TextSecondary");
        TxtStatusMessage.Text = "Опрос кластеров 1С через протокол RAS и сервера СЛК...";
        DotStatus.Fill = (Brush)FindResource("StatusSleepingFg");

        try
        {
            var options = _options;
            var (sessions, slkStatus) = await Task.Run(async () =>
            {
                var slk = _slkClient.GetSlkStatusAsync(options.SlkServerEndpoint, options.SlkUser, options.SlkPassword, token).AsTask();
                var discovery = CollectSessionsAsync(options.GetEndpoints(), token);
                await Task.WhenAll(slk, discovery).ConfigureAwait(false);
                var status = await slk.ConfigureAwait(false);
                var rows = await discovery.ConfigureAwait(false);
                var ids = status.ActiveSessions.Where(s => s.SessionId.HasValue).Select(s => s.SessionId!.Value).ToHashSet();
                var names = status.ActiveSessions.Select(s => s.UserName).Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var matches = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < rows.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var row = rows[i];
                    bool hasSlk = row.HasIndustryLicense;
                    if (status.IsConnected && status.ActiveSessions.Count > 0)
                    {
                        hasSlk = ids.Contains(row.SessionId);
                        if (!hasSlk && !string.IsNullOrWhiteSpace(row.UserName))
                        {
                            if (!matches.TryGetValue(row.UserName, out var userMatch))
                            {
                                userMatch = names.Any(name => row.UserName.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                                    name.Contains(row.UserName, StringComparison.OrdinalIgnoreCase));
                                matches[row.UserName] = userMatch;
                            }
                            hasSlk = userMatch;
                        }
                    }
                    rows[i] = row with { HasIndustryLicense = hasSlk };
                }
                return (rows, status);
            }, token);
            token.ThrowIfCancellationRequested();

            var selectedKeys = keepView
                ? GridSessions.SelectedItems.OfType<V8SessionInfo>().Select(SessionKey).ToHashSet()
                : [];
            var scrollViewer = keepView ? FindScrollViewer(GridSessions) : null;
            double scrollOffset = scrollViewer?.VerticalOffset ?? 0;

            _allSessions.Clear();
            _allSessions.AddRange(sessions);
            _hasSnapshot = true;
            int count = sessions.Count;
            int sleeping = sessions.Count(s => s.Hibernate);
            int frozen = sessions.Count(s => s.IsFrozen);
            int industryLic = sessions.Count(s => s.HasIndustryLicense);
            SetRasStatus("Опрос выполнен", "StatusActiveFg");

            ShowSlkStatus(slkStatus, industryLic);

            TxtTotalSessions.Text = count.ToString();
            TxtSleepingSessions.Text = sleeping.ToString();
            TxtFrozenSessions.Text = frozen.ToString();

            TxtStatusMessage.Text = $"Обновлено в {DateTime.Now:HH:mm:ss}. Всего: {count}, Спящих: {sleeping}, Зависших: {frozen}, СЛК: {industryLic}.";
            DotStatus.Fill = (Brush)FindResource("StatusActiveFg");

            _updatingFilters = true;
            try { PopulateDropdowns(); }
            finally { _updatingFilters = false; }
            UpdateChipCounters();
            ApplyFilter();

            if (selectedKeys.Count > 0)
            {
                foreach (var session in _viewSessions.Where(s => selectedKeys.Contains(SessionKey(s))))
                {
                    GridSessions.SelectedItems.Add(session);
                }
            }

            if (scrollViewer != null && scrollOffset > 0)
            {
                _ = Dispatcher.BeginInvoke(() => scrollViewer.ScrollToVerticalOffset(scrollOffset), DispatcherPriority.Loaded);
            }
        }
        catch (OperationCanceledException)
        {
            SetRasStatus("Опрос отменён", "TextSecondary");
            TxtStatusMessage.Text = "Сканирование остановлено пользователем.";
            DotStatus.Fill = new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xAA));
        }
        catch (Exception ex)
        {
            SetRasStatus("Ошибка опроса", "StatusFrozenFg");
            TxtStatusMessage.Text = "Ошибка при опросе серверов RAS.";
            DotStatus.Fill = (Brush)FindResource("StatusFrozenFg");
            RacProcessExecutor.Log($"[ОШИБКА ОПРОСА] {ex.Message}");
        }
        finally
        {
            _scanCts = null;
            BtnRefresh.IsEnabled = true;
            BtnCleanSleeping.IsEnabled = true;
            UpdateSelectionActions();
            if (BtnCancelScan != null) BtnCancelScan.Visibility = Visibility.Collapsed;
        }
    }

    private async Task<List<V8SessionInfo>> CollectSessionsAsync(IReadOnlyList<OneCServerEndpoint> endpoints, CancellationToken token)
    {
        var sessions = new List<V8SessionInfo>();
        await foreach (var session in _cleanerService.DiscoverSessionsAsync(endpoints, token).ConfigureAwait(false))
            sessions.Add(session);
        return sessions;
    }

    private void SetRasStatus(string message, string brush)
    {
        TxtRasStatus.Text = message;
        RasLed.Fill = (Brush)FindResource(brush);
    }

    private void BtnCancelScan_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        TxtStatusMessage.Text = "Остановка сканирования...";
        DotStatus.Fill = (Brush)FindResource("StatusFrozenFg");
    }

    private void PopulateDropdowns()
    {
        var currentBase = CmbBaseFilter.SelectedItem as string ?? _savedBase;
        var currentApp = CmbAppFilter.SelectedItem as string ?? _savedApp;

        var bases = new List<string> { "Все базы" };
        bases.AddRange(_allSessions.Select(s => s.InfoBaseName).Where(b => !string.IsNullOrEmpty(b)).Distinct().OrderBy(b => b));
        CmbBaseFilter.ItemsSource = bases;
        CmbBaseFilter.SelectedItem = bases.Contains(currentBase ?? "") ? currentBase : "Все базы";

        var apps = new List<string> { "Все клиенты" };
        apps.AddRange(_allSessions.Select(s => s.AppId).Where(a => !string.IsNullOrEmpty(a)).Distinct().OrderBy(a => a));
        CmbAppFilter.ItemsSource = apps;
        CmbAppFilter.SelectedItem = apps.Contains(currentApp ?? "") ? currentApp : "Все клиенты";
        _savedBase = _savedApp = null;
    }

    private void UpdateChipCounters()
    {
        int total = _allSessions.Count;
        int sleeping = _allSessions.Count(s => s.Hibernate);
        int frozen = _allSessions.Count(s => s.IsFrozen);
        int active = _allSessions.Count(s => !s.Hibernate && !s.IsFrozen);
        int slk = _allSessions.Count(s => s.HasIndustryLicense);

        ChipAll.Content = $"Все ({total})";
        ChipSleeping.Content = $"Спящие ({sleeping})";
        ChipFrozen.Content = $"Зависшие ({frozen})";
        ChipActive.Content = $"Активные ({active})";
        ChipSlk.Content = $"СЛК ({slk})";
    }

    private async void BtnCleanSleeping_Click(object sender, RoutedEventArgs e)
    {
        // Занимаем операцию до диалога: пока он открыт, таймер расписания не должен начать свою очистку
        if (!TryBeginOperation()) return;

        try
        {
            bool dryRun = ChkDryRun.IsChecked == true || _options.DryRun;

            if (!dryRun)
            {
                var res = MessageBox.Show(this, "Вы действительно хотите завершить спящие сеансы 1С?",
                    "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (res != MessageBoxResult.Yes) return;
            }

            await RunCleanAsync(dryRun, interactive: true);
        }
        finally
        {
            EndOperation();
        }
    }

    /// <summary>
    /// Выполняет очистку. При interactive = false (запуск по расписанию) ошибки не показываются
    /// диалогом, а порог сна берётся из сохранённых настроек.
    /// </summary>
    private async Task RunCleanAsync(bool dryRun, bool interactive)
    {
        string actionName = dryRun ? "СИМУЛЯЦИЯ ОЧИСТКИ (DRY-RUN)" : "ЗАВЕРШЕНИЕ СПЯЩИХ СЕАНСОВ";

        BtnRefresh.IsEnabled = false;
        BtnCleanSleeping.IsEnabled = false;
        BtnTerminateSelected.IsEnabled = false;
        TxtStatusMessage.Text = $"{actionName} выполняется...";
        DotStatus.Fill = (Brush)FindResource("StatusSleepingFg");

        try
        {
            var endpoints = _options.GetEndpoints();
            int minMinutes = interactive && int.TryParse(CfgMinMinutes.Text, out var mm) ? mm : _options.MinHibernateMinutes;
            var criteria = _options.GetCriteria() with { MinHibernateDuration = TimeSpan.FromMinutes(minMinutes) };

            RacProcessExecutor.Log($"=== ЗАПУСК ОЧИСТКИ СПЯЩИХ СЕАНСОВ (Порог неактивности: {minMinutes} мин, DryRun: {dryRun}) ===");
            var report = await Task.Run(async () => await _cleanerService.ExecuteCleanAsync(endpoints, criteria, dryRun, _lifetimeCts.Token));
            _cleanerState.RecordReport(report);

            RacProcessExecutor.Log($"[ИТОГ ОЧИСТКИ]: Найдено сеансов: {report.TotalSessionsFound}, Спящих: {report.TotalSleepingSessions}, Отобрано по критериям: {report.FilteredForTerminationCount}, Завершено: {(dryRun ? 0 : report.SuccessfullyTerminatedCount)}, Ошибок: {report.FailedTerminationsCount}");

            if (report.FilteredForTerminationCount == 0)
            {
                TxtStatusMessage.Text = $"Нет спящих сеансов, подходящих под критерии (порог сна: {minMinutes} мин). Уменьшите порог в Настройках.";
                DotStatus.Fill = (Brush)FindResource("StatusSleepingFg");
            }
            else
            {
                TxtStatusMessage.Text = dryRun
                    ? $"Симуляция завершена. Отобрано сеансов: {report.FilteredForTerminationCount}."
                    : $"Очистка завершена. Отобрано: {report.FilteredForTerminationCount}, Завершено: {report.SuccessfullyTerminatedCount}, Ошибок: {report.FailedTerminationsCount}";
                DotStatus.Fill = report.FailedTerminationsCount > 0
                    ? (Brush)FindResource("StatusFrozenFg")
                    : (Brush)FindResource("StatusActiveFg");
            }

            // Автоматическое мгновенное обновление таблицы
            await RefreshSessionsInternalAsync();
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // Окно закрывается — сообщать некому
        }
        catch (Exception ex)
        {
            RacProcessExecutor.Log($"[ОШИБКА ОЧИСТКИ] {ex.Message}");
            TxtStatusMessage.Text = $"Ошибка выполнения очистки: {ex.Message}";
            DotStatus.Fill = (Brush)FindResource("StatusFrozenFg");
            if (interactive)
            {
                MessageBox.Show(this, $"Ошибка выполнения очистки:\n{ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.None);
            }
        }
        finally
        {
            BtnRefresh.IsEnabled = true;
            BtnCleanSleeping.IsEnabled = true;
            UpdateSelectionActions();
        }
    }

    private async void BtnTerminateSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = GridSessions.SelectedItems.Cast<V8SessionInfo>().ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Выберите один или несколько сеансов в таблице для завершения.", "Предупреждение", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Занимаем операцию до диалога: пока он открыт, таймер расписания не должен начать очистку
        if (!TryBeginOperation()) return;

        try
        {
            var confirm = MessageBox.Show(this, $"Вы действительно хотите ПРИНУДИТЕЛЬНО завершить выбранные сеансы ({selected.Count} шт.) независимо от их статуса?", "Принудительное завершение", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            await TerminateSessionsAsync(selected);
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task TerminateSessionsAsync(List<V8SessionInfo> selected)
    {
        BtnRefresh.IsEnabled = false;
        BtnCleanSleeping.IsEnabled = false;
        BtnTerminateSelected.IsEnabled = false;
        TxtStatusMessage.Text = "Завершение выбранных сеансов...";
        DotStatus.Fill = (Brush)FindResource("StatusSleepingFg");

        int success = 0;
        int failed = 0;
        var errors = new List<string>();

        try
        {
            RacProcessExecutor.Log($"=== ЗАПУСК ЗАВЕРШЕНИЯ ВЫБРАННЫХ СЕАНСОВ ({selected.Count} шт.) ===");

            foreach (var s in selected)
            {
                RacProcessExecutor.Log($"[ВЫБРАННЫЙ СЕАНС] ID: {s.SessionId}, UUID: {s.SessionUuid}, Пользователь: '{s.UserName}', База: '{s.InfoBaseName}', Сервер: '{s.Server}', Кластер: '{s.ClusterName}' ({s.ClusterId})");

                var server = OneCServerEndpoint.Parse(s.Server) with
                {
                    ClusterAdminUser = _options.ClusterAdminUser,
                    ClusterAdminPassword = _options.ClusterAdminPassword,
                    RacPath = _options.RacPath
                };
                var cluster = new V8ClusterInfo(s.ClusterId, s.ClusterName, server.Host, server.ClusterPort, _options.ClusterAdminUser, _options.ClusterAdminPassword);

                bool ok;
                try
                {
                    ok = await _cleanerService.TerminateSingleSessionAsync(server, cluster, s, _lifetimeCts.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Ошибка одного сеанса не должна прерывать завершение остальных
                    ok = false;
                    if (errors.Count < 5)
                    {
                        errors.Add($"ID {s.SessionId} ({s.UserName}): {ex.Message.Trim()}");
                    }
                    RacProcessExecutor.Log($"[ОШИБКА] Сеанс ID {s.SessionId}: {ex.Message.Trim()}");
                }

                if (ok)
                {
                    success++;
                    RacProcessExecutor.Log($"[УСПЕХ] Сеанс ID {s.SessionId} ({s.UserName}) завершен.");
                }
                else
                {
                    failed++;
                    RacProcessExecutor.Log($"[ОШИБКА] Не удалось завершить сеанс ID {s.SessionId} ({s.UserName}).");
                }
            }

            TxtStatusMessage.Text = $"Завершено выбранных сеансов: {success}, Ошибок: {failed}";
            DotStatus.Fill = failed > 0
                ? (Brush)FindResource("StatusFrozenFg")
                : (Brush)FindResource("StatusActiveFg");

            // Автоматическое мгновенное обновление таблицы
            await RefreshSessionsInternalAsync();

            if (failed > 0)
            {
                string details = errors.Count > 0
                    ? "\n\n" + string.Join("\n", errors) + (failed > errors.Count ? $"\n… и ещё {failed - errors.Count}" : string.Empty)
                    : string.Empty;
                MessageBox.Show(this, $"Завершено сеансов: {success}, не удалось завершить: {failed}.{details}\n\nПодробности — на вкладке журнала.", "Завершение сеансов", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // Окно закрывается — сообщать некому
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Ошибка завершения сеансов:\n{ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.None);
        }
        finally
        {
            BtnRefresh.IsEnabled = true;
            BtnCleanSleeping.IsEnabled = true;
            UpdateSelectionActions();
        }
    }

    private void ChipStatus_Click(object sender, RoutedEventArgs e)
    {
        ChipAll.IsChecked = sender == ChipAll;
        ChipSleeping.IsChecked = sender == ChipSleeping;
        ChipFrozen.IsChecked = sender == ChipFrozen;
        ChipActive.IsChecked = sender == ChipActive;
        ChipSlk.IsChecked = sender == ChipSlk;

        if (sender == ChipAll) _currentStatusFilter = "ALL";
        else if (sender == ChipSleeping) _currentStatusFilter = "SLEEPING";
        else if (sender == ChipFrozen) _currentStatusFilter = "FROZEN";
        else if (sender == ChipActive) _currentStatusFilter = "ACTIVE";
        else if (sender == ChipSlk) _currentStatusFilter = "SLK";

        ApplyFilter();
        SaveGuiSessionState();
    }

    private void SearchFilter_Changed(object sender, TextChangedEventArgs e)
    {
        if (_updatingFilters) return;
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void FilterChanged_Handler(object sender, EventArgs e)
    {
        if (_updatingFilters) return;
        _filterTimer.Stop();
        ApplyFilter();
        SaveGuiSessionState();
    }

    private void BtnResetFilters_Click(object sender, RoutedEventArgs e)
    {
        _filterTimer.Stop();
        _updatingFilters = true;
        _savedBase = _savedApp = null;
        TxtSearchFilter.Text = string.Empty;
        _currentStatusFilter = "ALL";
        ChipAll.IsChecked = true;
        ChipSleeping.IsChecked = false;
        ChipFrozen.IsChecked = false;
        ChipActive.IsChecked = false;
        ChipSlk.IsChecked = false;
        TglShowAllUsers.IsChecked = false;
        if (CmbBaseFilter.Items.Count > 0) CmbBaseFilter.SelectedIndex = 0;
        if (CmbAppFilter.Items.Count > 0) CmbAppFilter.SelectedIndex = 0;
        _updatingFilters = false;
        ApplyFilter();
        SaveGuiSessionState();
    }

    private void ApplyFilter()
    {
        string filter = TxtSearchFilter.Text.Trim();
        string selectedBase = CmbBaseFilter?.SelectedItem as string ?? "Все базы";
        string selectedApp = CmbAppFilter?.SelectedItem as string ?? "Все клиенты";
        bool showAllUsers = TglShowAllUsers.IsChecked == true;

        // Фильтрация и сортировка: Зависшие (0) -> Спящие (1) -> Активные (2)
        var query = _allSessions.AsEnumerable();

        if (!showAllUsers && _options.ExcludedUsers.Count > 0)
        {
            var exclSet = new HashSet<string>(_options.ExcludedUsers, StringComparer.OrdinalIgnoreCase);
            // Пользователи из белого списка скрываются, но сеансы Конфигуратора (Designer) всегда остаются видимыми для ручного контроля
            query = query.Where(s => !exclSet.Contains(s.UserName) || string.Equals(s.AppId, "Designer", StringComparison.OrdinalIgnoreCase));
        }

        if (_currentStatusFilter == "SLEEPING") query = query.Where(s => s.Hibernate);
        else if (_currentStatusFilter == "FROZEN") query = query.Where(s => s.IsFrozen);
        else if (_currentStatusFilter == "ACTIVE") query = query.Where(s => !s.Hibernate && !s.IsFrozen);
        else if (_currentStatusFilter == "SLK") query = query.Where(s => s.HasIndustryLicense);

        if (selectedBase != "Все базы")
        {
            query = query.Where(s => string.Equals(s.InfoBaseName, selectedBase, StringComparison.OrdinalIgnoreCase));
        }

        if (selectedApp != "Все клиенты")
        {
            query = query.Where(s => string.Equals(s.AppId, selectedApp, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(filter))
        {
            query = query.Where(s => (s.UserName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                     (s.InfoBaseName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                     (s.Server?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                     (s.AppId?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                     (s.Host?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                     (s.Licenses?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                     s.SessionId.ToString().Contains(filter));
        }

        // Сортировка по умолчанию: Сначала Зависшие и Спящие, затем по ID
        var sorted = query
            .OrderBy(s => s.StatusSortOrder)
            .ThenByDescending(s => s.HibernateDurationSeconds ?? 0)
            .ThenBy(s => s.SessionId)
            .ToList();

        _viewSessions.ReplaceWith(sorted);
        EmptySessions.Visibility = sorted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_hasSnapshot)
        {
            TxtEmptyTitle.Text = _allSessions.Count == 0 ? "Сеансов нет" : "Сеансы не найдены";
            TxtEmptyHint.Text = _allSessions.Count == 0 ? "На опрошенных серверах сейчас нет сеансов." : "Измените поиск или сбросьте фильтры.";
        }
        TxtFilteredStatus.Text = $"Показано {_viewSessions.Count} из {_allSessions.Count}";
    }

    private sealed class SessionRows : ObservableCollection<V8SessionInfo>
    {
        public void ReplaceWith(List<V8SessionInfo> rows)
        {
            if (Count == 0 && rows.Count == 0) return;
            Items.Clear();
            foreach (var row in rows) Items.Add(row);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    #region Export Functions (JSONL & Excel)

    private async void BtnExportJson_Click(object sender, RoutedEventArgs e)
    {
        if (_exportInProgress) return;
        var selected = GridSessions.SelectedItems.OfType<V8SessionInfo>().ToList();
        var isSelected = selected.Count > 0;
        var itemsToExport = isSelected ? selected : _viewSessions.ToList();

        if (itemsToExport.Count == 0)
        {
            MessageBox.Show(this, "Нет данных для экспорта! Сначала выполните сканирование сеансов.", "Предупреждение", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var saveDialog = new SaveFileDialog
        {
            Title = isSelected ? $"Экспорт {itemsToExport.Count} выбранных сеансов в JSON" : $"Экспорт таблицы ({itemsToExport.Count} сеансов) в JSON",
            Filter = "JSON Lines файлы (*.jsonl)|*.jsonl|Форматированный JSON (*.json)|*.json|Все файлы (*.*)|*.*",
            FileName = $"ones_sessions_{DateTime.Now:yyyyMMdd_HHmmss}.jsonl"
        };

        if (saveDialog.ShowDialog(this) == true)
        {
            _exportInProgress = true;
            try
            {
                var path = saveDialog.FileName;
                await Task.Run(async () =>
                {
                    var isJsonLines = path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
                    if (isJsonLines)
                    {
                        var compactOptions = new JsonSerializerOptions
                        {
                            WriteIndented = false,
                            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
                        };
                        var sb = new StringBuilder();
                        foreach (var item in itemsToExport)
                        {
                            sb.AppendLine(JsonSerializer.Serialize(item, compactOptions));
                        }
                        await File.WriteAllTextAsync(path, sb.ToString(), Encoding.UTF8);
                    }
                    else
                    {
                        var prettyOptions = new JsonSerializerOptions
                        {
                            WriteIndented = true,
                            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
                        };
                        var json = JsonSerializer.Serialize(itemsToExport, prettyOptions);
                        await File.WriteAllTextAsync(path, json, Encoding.UTF8);
                    }
                });

                TxtStatusMessage.Text = $"Экспортировано {itemsToExport.Count} сеансов в {Path.GetFileName(saveDialog.FileName)}.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Ошибка экспорта в JSON:\n{ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.None);
            }
            finally { _exportInProgress = false; }
        }
    }

    private async void BtnExportExcel_Click(object sender, RoutedEventArgs e)
    {
        if (_exportInProgress) return;
        var selected = GridSessions.SelectedItems.OfType<V8SessionInfo>().ToList();
        var isSelected = selected.Count > 0;
        var itemsToExport = isSelected ? selected : _viewSessions.ToList();

        if (itemsToExport.Count == 0)
        {
            MessageBox.Show(this, "Нет данных для экспорта! Сначала выполните сканирование сеансов.", "Предупреждение", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var saveDialog = new SaveFileDialog
        {
            Title = isSelected ? $"Экспорт {itemsToExport.Count} выбранных сеансов в Excel" : $"Экспорт таблицы ({itemsToExport.Count} сеансов) в Excel",
            Filter = "Книга Microsoft Excel (*.xlsx)|*.xlsx|Все файлы (*.*)|*.*",
            FileName = $"ones_sessions_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
        };

        if (saveDialog.ShowDialog(this) == true)
        {
            _exportInProgress = true;
            try
            {
                await Task.Run(() => ExcelExportService.ExportSessionsToExcel(saveDialog.FileName, itemsToExport));
                TxtStatusMessage.Text = $"Экспортировано {itemsToExport.Count} сеансов в {Path.GetFileName(saveDialog.FileName)}.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Ошибка экспорта в Excel:\n{ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.None);
            }
            finally { _exportInProgress = false; }
        }
    }

    #endregion

    private void TgLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/DarkSailas") { UseShellExecute = true });
        }
        catch { }
    }

    private void BtnSaveSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool scheduleDaily = CfgScheduleMode.SelectedIndex == 1;
            string dailyTimeText = CfgScheduleDailyTime.Text.Trim();
            if (!CleanSchedule.TryParseTime(dailyTimeText, out var dailyTime))
            {
                if (scheduleDaily && CfgScheduleEnabled.IsChecked == true)
                {
                    MessageBox.Show(this, "Укажите время запуска очистки в формате ЧЧ:ММ, например 03:00.", "Расписание", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                dailyTime = CleanSchedule.DefaultDailyTime;
            }

            if (!int.TryParse(CfgScheduleIntervalValue.Text.Trim(), out int scheduleInterval) || scheduleInterval < 1)
            {
                if (!scheduleDaily && CfgScheduleEnabled.IsChecked == true)
                {
                    MessageBox.Show(this, "Укажите интервал очистки целым числом не меньше 1.", "Расписание", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                scheduleInterval = 60;
            }

            _options.Server = CfgServer.Text.Trim();

            var users = CfgExcludedUsers.Text
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .ToList();

            var bases = CfgExcludedBases.Text
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .ToList();

            var appIds = CfgExcludedAppIds.Text
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .ToList();
            if (appIds.Count == 0)
            {
                appIds = ["Designer"];
            }

            _options.Server = CfgServer.Text.Trim();
            _options.ClusterAdminUser = string.IsNullOrWhiteSpace(CfgClusterAdminUser.Text) ? null : CfgClusterAdminUser.Text.Trim();
            _options.ClusterAdminPassword = string.IsNullOrWhiteSpace(CfgClusterAdminPassword.Password) ? null : CfgClusterAdminPassword.Password;
            _options.RacPath = string.IsNullOrWhiteSpace(CfgRacPath.Text) ? null : CfgRacPath.Text.Trim();
            _options.SlkServerEndpoint = string.IsNullOrWhiteSpace(CfgSlkServer.Text) ? null : CfgSlkServer.Text.Trim();
            _options.SlkUser = string.IsNullOrWhiteSpace(CfgSlkUser.Text) ? null : CfgSlkUser.Text.Trim();
            _options.SlkPassword = string.IsNullOrWhiteSpace(CfgSlkPassword.Password) ? null : CfgSlkPassword.Password;
            _options.OnlyHibernate = CfgOnlyHibernate.IsChecked == true;
            _options.MinHibernateMinutes = int.TryParse(CfgMinMinutes.Text, out var mm) ? mm : 15;
            _options.CleanFrozenSessions = CfgCleanFrozen.IsChecked == true;
            _options.MaxDbProcMinutes = int.TryParse(CfgMaxDbProcMinutes.Text, out var mdb) ? mdb : 5;
            _options.MaxCallDurationMinutes = int.TryParse(CfgMaxCallDurationMinutes.Text, out var mcd) ? mcd : 10;
            _options.ExcludedUsers = users;
            _options.ExcludedInfoBases = bases;
            _options.ExcludedAppIds = appIds;
            _options.AdditionalServers = _extraServers.ToList();
            _options.ScheduleEnabled = CfgScheduleEnabled.IsChecked == true;
            _options.ScheduleMode = scheduleDaily ? "Daily" : "Interval";
            _options.ScheduleIntervalValue = scheduleInterval;
            _options.ScheduleIntervalUnit = CfgScheduleIntervalUnit.SelectedIndex == 1 ? "Hours" : "Minutes";
            _options.ScheduleDailyTime = dailyTime.ToString("HH\\:mm");
            _options.AutoUpdateEnabled = CfgAutoUpdate.IsChecked == true;

            string configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            string documentedJson = GenerateDocumentedAppSettings(_options);
            File.WriteAllText(configPath, documentedJson, Encoding.UTF8);

            TxtServerEndpoint.Text = string.Join(", ", _options.GetEndpoints().Select(ep => ep.DisplayAddress));
            CfgScheduleDailyTime.Text = _options.ScheduleDailyTime;
            CfgScheduleIntervalValue.Text = _options.ScheduleIntervalValue.ToString();
            SetSettingsDirty(false);
            RestartSchedule();
            SaveGuiSessionState();
            MessageBox.Show(this, "Параметры успешно сохранены в appsettings.json.", "Успешно", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Ошибка сохранения параметров:\n{ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.None);
        }
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, SettingsJsonOptions);

    private static string GenerateDocumentedAppSettings(SessionMonitorOptions opt)
    {
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  // ==============================================================================");
        sb.AppendLine("  // КОНФИГУРАЦИЯ СЕРВИСА ОЧИСТКИ СЕАНСОВ 1С:ПРЕДПРИЯТИЕ 8.3 (OneSSessionMonitor)");
        sb.AppendLine("  // Протокол взаимодействия: 100% RAS / RAC (Remote Administration Server)");
        sb.AppendLine("  // ==============================================================================");
        sb.AppendLine("  \"SessionMonitor\": {");
        sb.AppendLine("    // Список серверов RAS (хост:порт)");
        sb.AppendLine($"    \"Server\": {Json(opt.Server)},");
        sb.AppendLine();
        sb.AppendLine("    // Дополнительные серверы RAS (хост или хост:порт), учётные данные кластера общие");
        sb.AppendLine($"    \"AdditionalServers\": {Json(opt.AdditionalServers ?? [])},");
        sb.AppendLine();
        sb.AppendLine("    // Путь к rac.exe (null для автопоиска платформы 1С)");
        sb.AppendLine($"    \"RacPath\": {Json(opt.RacPath)},");
        sb.AppendLine();

        sb.AppendLine("    // Администратор кластера 1С");
        sb.AppendLine($"    \"ClusterAdminUser\": {Json(opt.ClusterAdminUser)},");
        sb.AppendLine();
        sb.AppendLine("    // Пароль администратора кластера 1С");
        sb.AppendLine($"    \"ClusterAdminPassword\": {Json(opt.ClusterAdminPassword)},");
        sb.AppendLine();
        sb.AppendLine("    // Адрес сервера СЛК 3.0/2.0 (хост:порт), пользователь и пароль");
        sb.AppendLine($"    \"SlkServerEndpoint\": {Json(opt.SlkServerEndpoint)},");
        sb.AppendLine($"    \"SlkUser\": {Json(opt.SlkUser)},");
        sb.AppendLine($"    \"SlkPassword\": {Json(opt.SlkPassword)},");
        sb.AppendLine();
        sb.AppendLine("    // Завершать спящие сеансы (Hibernate = yes)");
        sb.AppendLine($"    \"OnlyHibernate\": {opt.OnlyHibernate.ToString().ToLowerInvariant()},");
        sb.AppendLine();
        sb.AppendLine("    // Минимальное время неактивности / сна в минутах");
        sb.AppendLine($"    \"MinHibernateMinutes\": {opt.MinHibernateMinutes},");
        sb.AppendLine();
        sb.AppendLine("    // Завершать зависшие сеансы (блокировки СУБД / 1С / зависшие вызовы)");
        sb.AppendLine($"    \"CleanFrozenSessions\": {opt.CleanFrozenSessions.ToString().ToLowerInvariant()},");
        sb.AppendLine();
        sb.AppendLine("    // Порог длительности запроса СУБД в минутах");
        sb.AppendLine($"    \"MaxDbProcMinutes\": {opt.MaxDbProcMinutes},");
        sb.AppendLine();
        sb.AppendLine("    // Порог длительности серверного вызова 1С в минутах");
        sb.AppendLine($"    \"MaxCallDurationMinutes\": {opt.MaxCallDurationMinutes},");
        sb.AppendLine();
        sb.AppendLine("    // Исключенные пользователи (сеансы которых запрещено завершать)");
        sb.AppendLine($"    \"ExcludedUsers\": {Json(opt.ExcludedUsers)},");
        sb.AppendLine();
        sb.AppendLine("    // Исключенные информационные базы");
        sb.AppendLine($"    \"ExcludedInfoBases\": {Json(opt.ExcludedInfoBases)},");
        sb.AppendLine();
        sb.AppendLine("    // Исключенные типы клиентских приложений (AppID, защита Конфигуратора 1С)");
        sb.AppendLine($"    \"ExcludedAppIds\": {Json(opt.ExcludedAppIds.Count > 0 ? opt.ExcludedAppIds : ["Designer"])},");
        sb.AppendLine();
        sb.AppendLine("    // Фильтр по типам клиентских приложений");
        sb.AppendLine($"    \"TargetAppIds\": {Json(opt.TargetAppIds)},");
        sb.AppendLine();
        sb.AppendLine("    // Регулярные выражения (Regex)");
        sb.AppendLine($"    \"InfoBasePattern\": {Json(opt.InfoBasePattern)},");
        sb.AppendLine($"    \"UserNamePattern\": {Json(opt.UserNamePattern)},");
        sb.AppendLine();
        sb.AppendLine("    // Интервал запуска для фоновой службы (в секундах), если расписание выключено");
        sb.AppendLine($"    \"IntervalSeconds\": {opt.IntervalSeconds},");
        sb.AppendLine();
        sb.AppendLine("    // Очистка по расписанию: Interval — раз в ScheduleIntervalValue (Minutes/Hours),");
        sb.AppendLine("    // Daily — каждый день в ScheduleDailyTime (ЧЧ:ММ)");
        sb.AppendLine($"    \"ScheduleEnabled\": {opt.ScheduleEnabled.ToString().ToLowerInvariant()},");
        sb.AppendLine($"    \"ScheduleMode\": {Json(opt.ScheduleMode)},");
        sb.AppendLine($"    \"ScheduleIntervalValue\": {opt.ScheduleIntervalValue},");
        sb.AppendLine($"    \"ScheduleIntervalUnit\": {Json(opt.ScheduleIntervalUnit)},");
        sb.AppendLine($"    \"ScheduleDailyTime\": {Json(opt.ScheduleDailyTime)},");
        sb.AppendLine();
        sb.AppendLine("    // Проверять обновления программы на GitHub при запуске (только GUI)");
        sb.AppendLine($"    \"AutoUpdateEnabled\": {opt.AutoUpdateEnabled.ToString().ToLowerInvariant()},");
        sb.AppendLine();
        sb.AppendLine("    // Журнал: срок хранения (дней), общий размер (МБ), уровень");
        sb.AppendLine($"    \"LogRetainedDays\": {opt.LogRetainedDays},");
        sb.AppendLine($"    \"LogMaxTotalSizeMb\": {opt.LogMaxTotalSizeMb},");
        sb.AppendLine($"    \"LogLevel\": {Json(opt.LogLevel)},");
        sb.AppendLine();
        sb.AppendLine("    // Режим симуляции (Dry-Run)");
        sb.AppendLine($"    \"DryRun\": {opt.DryRun.ToString().ToLowerInvariant()}");
        sb.AppendLine("  },");
        sb.AppendLine();
        sb.AppendLine("  // Настройки структурированного логирования Serilog");
        sb.AppendLine("  \"Serilog\": {");
        sb.AppendLine("    \"MinimumLevel\": {");
        sb.AppendLine("      \"Default\": \"Error\",");
        sb.AppendLine("      \"Override\": {");
        sb.AppendLine("        \"Microsoft\": \"Error\",");
        sb.AppendLine("        \"System\": \"Error\"");
        sb.AppendLine("      }");
        sb.AppendLine("    },");
        sb.AppendLine("    \"WriteTo\": [");
        sb.AppendLine("      {");
        sb.AppendLine("        \"Name\": \"Console\",");
        sb.AppendLine("        \"Args\": {");
        sb.AppendLine("          \"outputTemplate\": \"[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}\"");
        sb.AppendLine("        }");
        sb.AppendLine("      },");
        sb.AppendLine("      {");
        sb.AppendLine("        \"Name\": \"File\",");
        sb.AppendLine("        \"Args\": {");
        sb.AppendLine("          \"path\": \"logs/ones_session_cleaner_.log\",");
        sb.AppendLine("          \"rollingInterval\": \"Day\",");
        sb.AppendLine("          \"retainedFileCountLimit\": 30,");
        sb.AppendLine("          \"outputTemplate\": \"{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}\"");
        sb.AppendLine("        }");
        sb.AppendLine("      }");
        sb.AppendLine("    ]");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private void MenuTerminate_Click(object sender, RoutedEventArgs e) => BtnTerminateSelected_Click(sender, e);
    private void MenuCopyUser_Click(object sender, RoutedEventArgs e)
    {
        if (GridSessions.SelectedItem is V8SessionInfo s && !string.IsNullOrEmpty(s.UserName))
            Clipboard.SetText(s.UserName);
    }
    private void MenuCopyBase_Click(object sender, RoutedEventArgs e)
    {
        if (GridSessions.SelectedItem is V8SessionInfo s && !string.IsNullOrEmpty(s.InfoBaseName))
            Clipboard.SetText(s.InfoBaseName);
    }
    private void MenuCopyId_Click(object sender, RoutedEventArgs e)
    {
        if (GridSessions.SelectedItem is V8SessionInfo s)
            Clipboard.SetText(s.SessionId.ToString());
    }
    private const int RacLogMaxLength = 120_000;

    private void HandleRacLogMessage(string message)
    {
        const int maxEntryLength = 16_000;
        _racLog.Enqueue(message.Length > maxEntryLength ? message[..maxEntryLength] + " …" : message);
    }

    private void FlushRacLog()
    {
        if (_racLog.IsEmpty) return;
        var batch = new StringBuilder();
        while (batch.Length < RacLogMaxLength && _racLog.TryDequeue(out var line))
            batch.AppendLine(line);

        if (TxtRacLogConsole.Text.Length + batch.Length > RacLogMaxLength)
        {
            var combined = TxtRacLogConsole.Text + batch;
            int cut = combined.IndexOf('\n', combined.Length - RacLogMaxLength);
            TxtRacLogConsole.Text = cut >= 0 ? combined[(cut + 1)..] : combined[^RacLogMaxLength..];
        }
        else
        {
            TxtRacLogConsole.AppendText(batch.ToString());
        }
        TxtRacLogConsole.ScrollToEnd();
    }

    private void BtnClearRacLog_Click(object sender, RoutedEventArgs e)
    {
        _racLog.Clear();
        TxtRacLogConsole.Clear();
    }

    private void BtnCopyRacLog_Click(object sender, RoutedEventArgs e)
    {
        if (TxtRacLogConsole != null && !string.IsNullOrEmpty(TxtRacLogConsole.Text))
        {
            Clipboard.SetText(TxtRacLogConsole.Text);
            MessageBox.Show(this, "Журнал диагностики RAC скопирован в буфер обмена.", "Скопировано", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
    private void GridSessions_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;

        if (e.Key == Key.Escape)
        {
            GridSessions.UnselectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && BtnTerminateSelected.IsEnabled && GridSessions.SelectedItems.Count > 0)
        {
            BtnTerminateSelected_Click(sender, e);
            e.Handled = true;
        }
    }

    private void GridSessions_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer || e.OriginalSource is Border b && b.Name == "DG_ScrollViewer")
        {
            GridSessions.UnselectAll();
        }
    }

    private void BtnClearSelection_Click(object sender, RoutedEventArgs e)
    {
        GridSessions.UnselectAll();
    }

    private async void BtnTestRac_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginOperation()) return;
        BtnTestRac.IsEnabled = false;
        TxtStatusMessage.Text = "Выполняется диагностический тест RAC...";
        DotStatus.Fill = (Brush)FindResource("StatusSleepingFg");

        try
        {
            var executor = App.ServiceProvider.GetRequiredService<RacProcessExecutor>();
            var endpoints = _options.GetEndpoints();
            foreach (var ep in endpoints)
            {
                RacProcessExecutor.Log($"=== ДИАГНОСТИЧЕСКИЙ ТЕСТ ДЛЯ СЕРВЕРА: {ep.DisplayAddress} ===");
                try
                {
                    string res = await Task.Run(async () =>
                        await executor.ExecuteRacAsync(RasClient.BuildClusterListArguments(ep), ep.RacPath, _lifetimeCts.Token),
                        _lifetimeCts.Token);
                    RacProcessExecutor.Log($"[РЕЗУЛЬТАТ CLUSTER LIST]:\n{res}");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RacProcessExecutor.Log($"[ОШИБКА ДИАГНОСТИКИ]: {ex.Message}");
                }
            }
            TxtStatusMessage.Text = "Диагностический тест RAC завершен. Смотрите журнал.";
            DotStatus.Fill = (Brush)FindResource("StatusActiveFg");
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            TxtStatusMessage.Text = $"Ошибка теста: {ex.Message}";
            DotStatus.Fill = (Brush)FindResource("StatusFrozenFg");
        }
        finally
        {
            BtnTestRac.IsEnabled = true;
            EndOperation();
        }
    }

    private void SetSettingsDirty(bool dirty)
    {
        _isSettingsDirty = dirty;
        if (BtnSaveSettings != null)
        {
            BtnSaveSettings.IsEnabled = dirty;
            BtnSaveSettings.Style = (Style)FindResource(dirty ? "PendingButton" : "SecondaryButton");
        }
    }

    private void MarkSettingsDirty() => SetSettingsDirty(true);

    private void HookUpSettingsDirtyTracking()
    {
        CfgServer.TextChanged += (_, _) => MarkSettingsDirty();
        CfgClusterAdminUser.TextChanged += (_, _) => MarkSettingsDirty();
        CfgClusterAdminPassword.PasswordChanged += (_, _) => MarkSettingsDirty();
        CfgRacPath.TextChanged += (_, _) => MarkSettingsDirty();
        CfgSlkServer.TextChanged += (_, _) => MarkSettingsDirty();
        CfgSlkUser.TextChanged += (_, _) => MarkSettingsDirty();
        CfgSlkPassword.PasswordChanged += (_, _) => MarkSettingsDirty();
        CfgOnlyHibernate.Checked += (_, _) => MarkSettingsDirty();
        CfgOnlyHibernate.Unchecked += (_, _) => MarkSettingsDirty();
        CfgMinMinutes.TextChanged += (_, _) => MarkSettingsDirty();
        CfgCleanFrozen.Checked += (_, _) => MarkSettingsDirty();
        CfgCleanFrozen.Unchecked += (_, _) => MarkSettingsDirty();
        CfgMaxDbProcMinutes.TextChanged += (_, _) => MarkSettingsDirty();
        CfgMaxCallDurationMinutes.TextChanged += (_, _) => MarkSettingsDirty();
        CfgExcludedUsers.TextChanged += (_, _) => MarkSettingsDirty();
        CfgExcludedBases.TextChanged += (_, _) => MarkSettingsDirty();
        CfgExcludedAppIds.TextChanged += (_, _) => MarkSettingsDirty();
        CfgScheduleEnabled.Checked += (_, _) => MarkSettingsDirty();
        CfgScheduleEnabled.Unchecked += (_, _) => MarkSettingsDirty();
        CfgScheduleMode.SelectionChanged += (_, _) => MarkSettingsDirty();
        CfgScheduleIntervalValue.TextChanged += (_, _) => MarkSettingsDirty();
        CfgScheduleIntervalUnit.SelectionChanged += (_, _) => MarkSettingsDirty();
        CfgScheduleDailyTime.TextChanged += (_, _) => MarkSettingsDirty();
        CfgAutoUpdate.Checked += (_, _) => MarkSettingsDirty();
        CfgAutoUpdate.Unchecked += (_, _) => MarkSettingsDirty();
    }

    private void BtnBrowseRacPath_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Утилита 1C RAC (rac.exe)|rac.exe|Все исполняемые файлы (*.exe)|*.exe",
            Title = "Выберите утилиту rac.exe"
        };
        if (dlg.ShowDialog() == true)
        {
            CfgRacPath.Text = dlg.FileName;
            MarkSettingsDirty();
        }
    }

    private static string GetAppBuildTimestamp()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                exePath = typeof(MainWindow).Assembly.Location;
            }

            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                return $" • {File.GetLastWriteTime(exePath):dd.MM.yyyy}";
            }
        }
        catch { }

        return $" • {DateTime.Now:dd.MM.yyyy}";
    }
}
