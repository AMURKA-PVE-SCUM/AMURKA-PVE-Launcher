using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Amurka.Shared.Core.Constants;
using Amurka.Shared.Core.Formatting;
using Amurka.Shared.Platform;
using AmurkaLauncher.Core.Domain.Enums;
using AmurkaLauncher.Core.Domain.ValueObjects;
using AmurkaLauncher.Infrastructure.Abstractions;
using AmurkaLauncher.Models;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace AmurkaLauncher.Presentation.ViewModels;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed partial class MainViewModel : ViewModelBase, IDisposable
{
    private static readonly string ServerIp = AppConstants.ServerAddress;

    private readonly IGameLauncherService _gameLauncherService;
    private readonly IClientMaintenanceService _maintenanceService;
    private readonly IDiscordRpcService _discordRpcService;
    private readonly ILolkaRpcService _lolkaRpcService;
    private readonly IVerificationService _verificationService;
    private readonly IUpdateService _updateService;
    private readonly IProcessSupervisor _processSupervisor;
    private readonly IConfigRepository _configRepository;
    private readonly IWindowsNotificationService _windowsNotificationService;
    private readonly INotificationSoundService _notificationSoundService;
    private readonly ILogger<MainViewModel>? _logger;

    private readonly DispatcherTimer _updateCheckTimer = new();
    private readonly DispatcherTimer _modsWatchTimer = new();
    private readonly DispatcherTimer _verificationTimer = new();
    private readonly DispatcherTimer _toastTimer = new();

    private string _lastNotifiedModsFingerprint = string.Empty;
    private string _lastChimedModsFingerprint = string.Empty;
    private string _lastNotifiedUpdateVersion = string.Empty;
    private bool _hasDeferredUpdatePrompt;
    private CancellationTokenSource? _gameExitMonitorCts;

    public SettingsViewModel Settings { get; }
    public ModSyncViewModel ModSync { get; }
    public UpdateModalViewModel UpdateModal { get; }

    [ObservableProperty]
    private string _appVersionText = AppConstants.Version;

    [ObservableProperty]
    private string _statusText = "Готов к запуску";

    [ObservableProperty]
    private bool _isStatusOk = true;

    [ObservableProperty]
    private string _toastText = string.Empty;

    [ObservableProperty]
    private bool _isToastError;

    [ObservableProperty]
    private bool _isToastVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDx11))]
    [NotifyPropertyChangedFor(nameof(IsDx12))]
    [NotifyPropertyChangedFor(nameof(IsVulkan))]
    private LaunchMode _launchMode = LaunchMode.Dx11;

    public bool IsDx11 => LaunchMode == LaunchMode.Dx11;
    public bool IsDx12 => LaunchMode == LaunchMode.Dx12;
    public bool IsVulkan => LaunchMode == LaunchMode.Vulkan;

    [ObservableProperty]
    private bool _isBusy;

    public event Func<string, string, bool>? ConfirmationRequested;
    public event Action<string, string>? MessageDialogRequested;
    public event Action? GameLaunchedSuccessfully;
    public event Action<string>? UpdatePromptRequested;
    public event Action? BringLauncherToFrontRequested;

    public MainViewModel(
        SettingsViewModel settings,
        ModSyncViewModel modSync,
        UpdateModalViewModel updateModal,
        IGameLauncherService gameLauncherService,
        IClientMaintenanceService maintenanceService,
        IDiscordRpcService discordRpcService,
        ILolkaRpcService lolkaRpcService,
        IVerificationService verificationService,
        IUpdateService updateService,
        IProcessSupervisor processSupervisor,
        IConfigRepository configRepository,
        IWindowsNotificationService windowsNotificationService,
        INotificationSoundService notificationSoundService,
        ILogger<MainViewModel>? logger = null)
    {
        Settings = settings;
        ModSync = modSync;
        UpdateModal = updateModal;

        _gameLauncherService = gameLauncherService;
        _maintenanceService = maintenanceService;
        _discordRpcService = discordRpcService;
        _lolkaRpcService = lolkaRpcService;
        _verificationService = verificationService;
        _updateService = updateService;
        _processSupervisor = processSupervisor;
        _configRepository = configRepository;
        _windowsNotificationService = windowsNotificationService;
        _notificationSoundService = notificationSoundService;
        _logger = logger;

        AppVersionText = _updateService.CurrentVersion;

        var cfg = _configRepository.LoadConfig();
        LaunchMode = LaunchModeExtensions.FromKey(cfg.LaunchMode);

        Settings.PathsChanged += OnSettingsPathsChanged;
        ModSync.ToastRequested += ShowToast;
        ModSync.StatusChanged += OnModSyncStatusChanged;
        ModSync.ConfirmationRequested += OnModSyncConfirmationRequested;
        UpdateModal.ToastRequested += ShowToast;
        _windowsNotificationService.ActionActivated += OnWindowsNotificationActionActivated;

        _toastTimer.Interval = TimeSpan.FromSeconds(3.5);
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            IsToastVisible = false;
        };

        _updateCheckTimer.Interval = TimeSpan.FromSeconds(60);
        _updateCheckTimer.Tick += async (_, _) => await PeriodicCheckForUpdatesAsync();

        _modsWatchTimer.Interval = TimeSpan.FromMinutes(3);
        _modsWatchTimer.Tick += async (_, _) => await PeriodicCheckModsCatalogAsync();

        _verificationTimer.Interval = TimeSpan.FromMinutes(2);
        _verificationTimer.Tick += async (_, _) =>
        {
            _ = Task.Run(() => _lolkaRpcService.RefreshConnectionIfNeeded());
            await PingVerificationAsync();
        };
    }

    public async Task InitializeAsync()
    {
        // Неблокирующая фоновая инициализация Discord и Lolka X RPC
        _ = Task.Run(() => _discordRpcService.Initialize());
        _ = Task.Run(() => _lolkaRpcService.Initialize());

        // Параллельная загрузка списка модов и проверка обновлений для максимальной скорости старта
        await Task.WhenAll(
            ModSync.LoadCatalogAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath),
            CheckForUpdatesAsync()
        );

        MaybeNotifyModsUpdateAvailable(forceCheck: true);

        _updateCheckTimer.Start();
        _modsWatchTimer.Start();
        _verificationTimer.Start();
        _ = PingVerificationAsync();
    }

    public void ShowToast(string message, bool isError = false)
    {
        RunOnUi(() =>
        {
            ToastText = message;
            IsToastError = isError;
            IsToastVisible = true;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    [RelayCommand]
    public async Task LaunchGameAsync()
    {
        if (IsBusy || ModSync.IsDownloading || ModSync.IsLoadingCatalog) return;

        if (_processSupervisor.IsGameRunning())
        {
            MessageDialogRequested?.Invoke(
                "Игра SCUM уже запущена на вашем компьютере!\n\nПереключитесь на уже открытое окно игры.",
                "Игра уже запущена");
            return;
        }

        // Проверяем актуальность каталога модов
        if (ModSync.AvailableMods.Count == 0)
        {
            await ModSync.LoadCatalogAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
        }

        // Сверка синхронизации modstorage перед запуском
        if (ModSync.AvailableMods.Count > 0)
        {
            var (isStorageSynced, missingForStorage) =
                await ModSync.CheckSyncStatusAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);

            if (!isStorageSynced)
            {
                bool syncNow = ConfirmationRequested?.Invoke(
                    missingForStorage.Count > 0
                        ? $"Для входа на сервер не хватает {RussianTextFormatter.ModsCount(missingForStorage.Count)} в хранилище.\n\nСкачать обновления с Яндекс Диска прямо сейчас?"
                        : "Обнаружены устаревшие файлы в хранилище модов.\n\nВыполнить синхронизацию с Яндекс Диском прямо сейчас?",
                    "Требуется синхронизация") ?? false;

                if (syncNow)
                {
                    await ModSync.SynchronizeAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
                }
                return;
            }
        }

        string? exe = Settings.CurrentGamePath.FindExecutable();
        if (exe == null)
        {
            ShowToast("SCUM не найден! Укажите путь к игре.", true);
            return;
        }

        IsBusy = true;
        bool modsMovedToGame = false;
        try
        {
            if (!_gameLauncherService.IsSteamRunning())
            {
                if (_gameLauncherService.CanStartSteam(Settings.CurrentGamePath))
                {
                    bool startSteamNow = ConfirmationRequested?.Invoke(
                        "Внимание: клиент Steam сейчас не запущен!\n\nДля корректного запуска SCUM клиент Steam должен быть запущен в фоне.\n\nЗапустить Steam сейчас и затем войти в игру?",
                        "Требуется запуск Steam") ?? false;

                    if (!startSteamNow)
                    {
                        StatusText = "Запустите Steam перед стартом игры";
                        IsStatusOk = false;
                        return;
                    }

                    StatusText = "Ожидание запуска Steam...";
                    IsStatusOk = true;

                    var steamBootResult = await _gameLauncherService.EnsureSteamStartedAsync(Settings.CurrentGamePath);
                    if (steamBootResult.IsFailure)
                    {
                        MessageDialogRequested?.Invoke(
                            steamBootResult.Error ?? "Не удалось дождаться запуска Steam. Откройте Steam вручную и повторите попытку.",
                            "Требуется запуск Steam");
                        StatusText = "Ожидается запуск Steam";
                        IsStatusOk = false;
                        return;
                    }
                }
                else
                {
                    MessageDialogRequested?.Invoke(
                        "Внимание: клиент Steam не запущен или не найден!\n\nПожалуйста, запустите Steam, войдите в аккаунт и нажмите «Запустить игру» ещё раз.",
                        "Требуется запуск Steam");
                    StatusText = "Запустите Steam перед стартом игры";
                    IsStatusOk = false;
                    return;
                }
            }
            else if (!_gameLauncherService.IsSteamReady())
            {
                StatusText = "Ожидание авторизации и подключения к Steam...";
                IsStatusOk = true;

                var steamReadyResult = await _gameLauncherService.EnsureSteamStartedAsync(Settings.CurrentGamePath);
                if (steamReadyResult.IsFailure)
                {
                    MessageDialogRequested?.Invoke(
                        steamReadyResult.Error ?? "Steam ещё не завершил вход в аккаунт. Дождитесь загрузки Steam и повторите попытку.",
                        "Ожидание Steam");
                    StatusText = "Ожидается вход в Steam";
                    IsStatusOk = false;
                    return;
                }
            }

            if (ModSync.AvailableMods.Count > 0)
            {
                StatusText = "Подготовка модов к запуску игры...";
                IsStatusOk = true;
                modsMovedToGame = await ModSync.ActivateModsForGameAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
                if (!modsMovedToGame)
                {
                    return;
                }
            }

            StatusText = $"Запуск SCUM ({LaunchMode.ToKey().ToUpperInvariant()})...";
            IsStatusOk = true;

            // Фоновый пинг верификации
            _ = Task.Run(async () =>
            {
                try { await PingVerificationAsync(); }
                catch (Exception pingEx) { _logger?.LogDebug(pingEx, "Ошибка фонового пинга верификации при запуске SCUM."); }
            });

            var result = await _gameLauncherService.LaunchGameAsync(Settings.CurrentGamePath, LaunchMode);
            if (result.IsSuccess)
            {
                StatusText = "SCUM запущен · моды активны";
                IsStatusOk = true;
                ShowToast("SCUM запущен!");
                _ = Task.Run(() => _lolkaRpcService.UpdatePresence(isInGame: true, LaunchMode.ToKey().ToUpperInvariant()));
                GameLaunchedSuccessfully?.Invoke();
                StartGameExitWatcher();

                // Оптимизация памяти лаунчера: сброс неиспользуемого рабочего набора для освобождения ОЗУ игре SCUM
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    MemoryOptimizer.TrimWorkingSet();
                });
            }
            else
            {
                if (modsMovedToGame)
                {
                    await ModSync.RecallModsFromGameAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
                }

                ShowToast(result.Error ?? "Ошибка запуска", true);
                StatusText = "Ошибка запуска";
                IsStatusOk = false;
            }
        }
        catch (Exception ex)
        {
            if (modsMovedToGame)
            {
                await ModSync.RecallModsFromGameAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
            }

            ShowToast($"Ошибка запуска: {ex.Message}", true);
            StatusText = "Ошибка запуска";
            IsStatusOk = false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SynchronizeModsAsync()
    {
        bool ok = await ModSync.SynchronizeAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
        if (ok && !string.IsNullOrEmpty(ModSync.CurrentCatalogFingerprint))
        {
            _lastNotifiedModsFingerprint = ModSync.CurrentCatalogFingerprint;
        }
    }

    [RelayCommand]
    public async Task DeleteModsAsync()
    {
        await ModSync.DeleteAllModsAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
    }

    [RelayCommand]
    public void SetLaunchMode(string modeKey)
    {
        LaunchMode = LaunchModeExtensions.FromKey(modeKey);
        var cfg = _configRepository.LoadConfig();
        cfg.LaunchMode = modeKey;
        _configRepository.SaveConfig(cfg);
    }

    [RelayCommand]
    public async Task WipeClientAsync()
    {
        bool confirmed = ConfirmationRequested?.Invoke(
            "Внимание: будет полностью удалён кэш клиента SCUM (%LOCALAPPDATA%\\SCUM)!\n\nЭто действие сбросит локальные временные файлы и кэш шейдеров игры (помогает при сбоях и вылетах SCUM).\n\nПродолжить?",
            "Очистка кэша SCUM") ?? false;

        if (!confirmed) return;

        IsBusy = true;
        StatusText = "Очистка кэша SCUM...";
        try
        {
            var res = await _maintenanceService.WipeClientCacheAsync();
            if (res.IsSuccess)
            {
                string msg = res.Value.wasEmpty
                    ? "Папка кэша SCUM уже пуста.\n\nВременные файлы и кэш отсутствуют."
                    : "Очистка кэша SCUM успешно завершена!\n\nПапка %LOCALAPPDATA%\\SCUM полностью удалена.\nПри следующем запуске игра создаст новые файлы конфигурации.";

                MessageDialogRequested?.Invoke(msg, "Очистка завершена");
                ShowToast("Клиент SCUM успешно очищен!");
                StatusText = "Клиент SCUM успешно очищен";
                IsStatusOk = true;
            }
            else
            {
                ShowToast("Часть файлов заблокирована системой", true);
                StatusText = "Очистка завершена с предупреждением";
                IsStatusOk = false;
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Ошибка: {ex.Message}", true);
            StatusText = "Ошибка очистки";
            IsStatusOk = false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void CopyServerInfo()
    {
        try
        {
            Clipboard.SetText(ServerIp);
            ShowToast("IP сервера скопирован в буфер обмена!");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Не удалось скопировать адрес сервера в буфер обмена.");
        }
    }

    [RelayCommand]
    public void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            _logger?.LogWarning("Заблокирована попытка открытия недопустимого протокола/URL: '{Url}'", url);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Не удалось открыть URL '{Url}'.", url);
            ShowToast($"Не удалось открыть ссылку: {ex.Message}", true);
        }
    }

    [RelayCommand]
    public Task CheckForUpdatesAsync() => CheckForUpdatesInternalAsync(forceShow: false);

    private async Task CheckForUpdatesInternalAsync(bool forceShow)
    {
        try
        {
            if (_hasDeferredUpdatePrompt && !_processSupervisor.IsGameRunning())
            {
                _hasDeferredUpdatePrompt = false;
                UpdateModal.ForceShowPendingUpdate();
                UpdatePromptRequested?.Invoke(UpdateModal.UpdateVersion);
                return;
            }

            var update = await _updateService.CheckForUpdateAsync();
            if (update != null)
            {
                if (_processSupervisor.IsGameRunning())
                {
                    UpdateModal.SetAvailableUpdate(update, forceShow: false);
                    _hasDeferredUpdatePrompt = true;

                    if (!string.Equals(_lastNotifiedUpdateVersion, update.Version, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastNotifiedUpdateVersion = update.Version;
                        _windowsNotificationService.NotifyLauncherUpdateAvailable(update.Version, update.Changelog);
                    }
                    return;
                }

                bool shouldPrompt = UpdateModal.SetAvailableUpdate(update, forceShow);
                if ((shouldPrompt || forceShow) && !UpdateModal.IsDismissedForVersion(update.Version))
                {
                    UpdatePromptRequested?.Invoke(update.Version);
                }

                if (!string.Equals(_lastNotifiedUpdateVersion, update.Version, StringComparison.OrdinalIgnoreCase))
                {
                    _lastNotifiedUpdateVersion = update.Version;
                    _windowsNotificationService.NotifyLauncherUpdateAvailable(update.Version, update.Changelog);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Фоновая проверка обновлений завершилась исключением.");
        }
    }

    private async Task PeriodicCheckForUpdatesAsync()
    {
        if (UpdateModal.IsDownloadingUpdate || ModSync.IsDownloading) return;
        await CheckForUpdatesInternalAsync(forceShow: false);
        MemoryOptimizer.TrimWorkingSet();
    }

    private async Task PeriodicCheckModsCatalogAsync()
    {
        if (IsBusy || ModSync.IsDownloading || ModSync.IsLoadingCatalog) return;

        try
        {
            bool loaded = await ModSync.LoadCatalogAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
            if (!loaded || string.IsNullOrEmpty(ModSync.CurrentCatalogFingerprint)) return;

            if (!string.Equals(_lastNotifiedModsFingerprint, ModSync.CurrentCatalogFingerprint, StringComparison.Ordinal))
            {
                MaybeNotifyModsUpdateAvailable(forceCheck: false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Фоновая проверка каталога модов завершилась исключением.");
        }
    }

    private void MaybeNotifyModsUpdateAvailable(bool forceCheck)
    {
        string fingerprint = ModSync.CurrentCatalogFingerprint;
        if (string.IsNullOrEmpty(fingerprint)) return;

        int missingStorage = ModSync.AvailableMods.Count(m => !m.IsInStorage && !m.IsInstalled);
        if (missingStorage <= 0)
        {
            _lastNotifiedModsFingerprint = fingerprint;
            return;
        }

        if (forceCheck || !string.Equals(_lastNotifiedModsFingerprint, fingerprint, StringComparison.Ordinal))
        {
            _lastNotifiedModsFingerprint = fingerprint;
            long missingBytes = ModSync.AvailableMods
                .Where(m => !m.IsInStorage && !m.IsInstalled)
                .Sum(m => Math.Max(0, m.Size));
            _windowsNotificationService.NotifyModsUpdatedOnYandex(ModSync.AvailableCount, missingStorage, missingBytes);
        }

        if (!_processSupervisor.IsGameRunning() &&
            !string.Equals(_lastChimedModsFingerprint, fingerprint, StringComparison.Ordinal))
        {
            _lastChimedModsFingerprint = fingerprint;
            _notificationSoundService.PlayModsUpdateChime();
        }
    }

    private void StartGameExitWatcher()
    {
        _gameExitMonitorCts?.Cancel();
        _gameExitMonitorCts?.Dispose();
        _gameExitMonitorCts = new CancellationTokenSource();
        var ct = _gameExitMonitorCts.Token;

        _ = Task.Run(() => MonitorGameExitAndRecallModsAsync(ct), ct);
    }

    private async Task MonitorGameExitAndRecallModsAsync(CancellationToken ct)
    {
        try
        {
            // Ждём появления процесса SCUM (до 60 секунд на холодный старт Steam/EAC)
            bool seenRunning = false;
            for (int i = 0; i < 60; i++)
            {
                if (ct.IsCancellationRequested) return;
                if (_processSupervisor.IsGameRunning())
                {
                    seenRunning = true;
                    break;
                }
                await Task.Delay(1000, ct);
            }

            if (seenRunning)
            {
                // Требуем 10 секунд стабильного отсутствия процессов, чтобы переход от лаунчера EAC к SCUM-Win64-Shipping не считался выходом
                int consecutiveNotRunning = 0;
                while (consecutiveNotRunning < 10)
                {
                    if (ct.IsCancellationRequested) return;
                    if (_processSupervisor.IsGameRunning())
                    {
                        consecutiveNotRunning = 0;
                    }
                    else
                    {
                        consecutiveNotRunning++;
                    }
                    await Task.Delay(1000, ct);
                }
            }

            // Пауза, чтобы Windows и античит полностью освободили файловые дескрипторы после закрытия SCUM
            await Task.Delay(2000, ct);

            await ModSync.RecallModsFromGameAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath, ct);
            _ = Task.Run(() => _lolkaRpcService.UpdatePresence(isInGame: false), ct);
            MemoryOptimizer.TrimWorkingSet();

            if (_hasDeferredUpdatePrompt)
            {
                RunOnUi(() => _ = CheckForUpdatesInternalAsync(forceShow: false));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Сбой фонового отслеживания выхода SCUM для возврата модов в modstorage.");
        }
    }

    private async void OnWindowsNotificationActionActivated(WindowsNotificationAction action)
    {
        BringLauncherToFrontRequested?.Invoke();

        switch (action)
        {
            case WindowsNotificationAction.SyncMods:
                await SynchronizeModsAsync();
                break;
            case WindowsNotificationAction.UpdateLauncher:
                if (!UpdateModal.IsVisible)
                {
                    UpdateModal.ForceShowPendingUpdate();
                    if (!UpdateModal.IsVisible)
                    {
                        await CheckForUpdatesInternalAsync(forceShow: true);
                    }
                }
                break;
        }
    }

    private async Task PingVerificationAsync()
    {
        try
        {
            string? steamId = _verificationService.GetActiveSteamId64(Settings.CurrentGamePath);
            if (!string.IsNullOrEmpty(steamId))
            {
                await _verificationService.SendVerificationToAllAsync(steamId, AppVersionText, ModSync.StorageCount, ServerIp);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Не удалось отправить пакет верификации.");
        }
    }

    private async void OnSettingsPathsChanged()
    {
        await ModSync.LoadCatalogAsync(Settings.CurrentModsPath, Settings.CurrentModStoragePath);
    }

    private void OnModSyncStatusChanged(string msg, bool ok)
    {
        StatusText = msg;
        IsStatusOk = ok;
    }

    private bool OnModSyncConfirmationRequested(string msg, string title)
    {
        return ConfirmationRequested?.Invoke(msg, title) ?? true;
    }

    public void Cleanup()
    {
        Settings.PathsChanged -= OnSettingsPathsChanged;
        ModSync.ToastRequested -= ShowToast;
        ModSync.StatusChanged -= OnModSyncStatusChanged;
        ModSync.ConfirmationRequested -= OnModSyncConfirmationRequested;
        UpdateModal.ToastRequested -= ShowToast;
        _windowsNotificationService.ActionActivated -= OnWindowsNotificationActionActivated;

        _gameExitMonitorCts?.Cancel();
        _gameExitMonitorCts?.Dispose();
        _gameExitMonitorCts = null;
        _updateCheckTimer.Stop();
        _modsWatchTimer.Stop();
        _verificationTimer.Stop();
        _toastTimer.Stop();
        _discordRpcService.Dispose();
        _lolkaRpcService.Dispose();
    }

    public void Dispose() => Cleanup();
}
