using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Amurka.Shared.Core.Formatting;
using AmurkaLauncher.Core.Domain.Results;
using AmurkaLauncher.Core.Domain.ValueObjects;
using AmurkaLauncher.Infrastructure.Abstractions;
using AmurkaLauncher.Models;
using Microsoft.Extensions.Logging;

namespace AmurkaLauncher.Presentation.ViewModels;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed partial class ModSyncViewModel : ViewModelBase
{
    private readonly IModSyncEngine _modSyncEngine;
    private readonly IModCatalogRepository _catalogRepository;
    private readonly IProcessSupervisor _processSupervisor;
    private readonly ILogger<ModSyncViewModel>? _logger;

    private List<ModItem> _availableMods = [];
    private List<ManagedMod> _obsoleteMods = [];

    [ObservableProperty]
    private int _availableCount;

    [ObservableProperty]
    private int _storageCount;

    [ObservableProperty]
    private int _installedCount;

    public string CurrentCatalogFingerprint { get; private set; } = string.Empty;

    [ObservableProperty]
    private bool _isSyncBannerVisible;

    [ObservableProperty]
    private string _syncBannerTitle = string.Empty;

    [ObservableProperty]
    private string _syncBannerDescription = string.Empty;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private bool _isLoadingCatalog;

    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private string _downloadCurrentFile = string.Empty;

    [ObservableProperty]
    private string _downloadStageText = string.Empty;

    [ObservableProperty]
    private string _downloadBytesSummary = string.Empty;

    [ObservableProperty]
    private string _downloadProgressLabel = string.Empty;

    public event Action<string, bool>? ToastRequested;
    public event Action<string, bool>? StatusChanged;
    public event Func<string, string, bool>? ConfirmationRequested;

    public ModSyncViewModel(
        IModSyncEngine modSyncEngine,
        IModCatalogRepository catalogRepository,
        IProcessSupervisor processSupervisor,
        ILogger<ModSyncViewModel>? logger = null)
    {
        _modSyncEngine = modSyncEngine;
        _catalogRepository = catalogRepository;
        _processSupervisor = processSupervisor;
        _logger = logger;
    }

    public List<ModItem> AvailableMods => _availableMods;

    public async Task<bool> LoadCatalogAsync(ModsPath modsPath, ModStoragePath storagePath, CancellationToken ct = default)
    {
        if (IsDownloading || IsLoadingCatalog) return false;

        IsLoadingCatalog = true;
        StatusChanged?.Invoke("Проверка версий модов...", true);

        try
        {
            _availableMods = await _catalogRepository.FetchAvailableModsAsync(null, ct);
            CurrentCatalogFingerprint = Services.ModManagerService.ComputeCatalogFingerprint(_availableMods);

            if (!storagePath.IsEmpty)
            {
                await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath, ct);
            }
            else
            {
                foreach (var mod in _availableMods) mod.IsInStorage = false;
            }

            if (!modsPath.IsEmpty)
            {
                await _modSyncEngine.RefreshInstalledStateAsync(_availableMods, modsPath, ct);
                _obsoleteMods = await _modSyncEngine.FindObsoleteModsAsync(_availableMods, modsPath, ct);

                if (!_processSupervisor.IsGameRunning() && !storagePath.IsEmpty &&
                    _modSyncEngine.HasModsToMigrateFromGame(_availableMods, modsPath))
                {
                    IsDownloading = true;
                    try
                    {
                        var migrationProgress = CreateProgressReporter("Перенос модов в хранилище", "Перенос модов");
                        var migrationResult = await _modSyncEngine.RecallModsToStorageAsync(
                            _availableMods,
                            storagePath,
                            modsPath,
                            migrationProgress,
                            ct);

                        await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath, ct);
                        await _modSyncEngine.RefreshInstalledStateAsync(_availableMods, modsPath, ct);
                        _obsoleteMods = await _modSyncEngine.FindObsoleteModsAsync(_availableMods, modsPath, ct);

                        if (migrationResult.IsFailure)
                        {
                            ToastRequested?.Invoke($"Не удалось перенести моды в хранилище: {migrationResult.Error}", true);
                        }
                        else if (migrationResult.Value.movedBack > 0)
                        {
                            ToastRequested?.Invoke($"Перенесено в хранилище: {RussianTextFormatter.ModsCount(migrationResult.Value.movedBack)}", false);
                        }
                    }
                    finally
                    {
                        IsDownloading = false;
                        DownloadCurrentFile = string.Empty;
                        DownloadStageText = string.Empty;
                        DownloadBytesSummary = string.Empty;
                    }
                }
            }
            else
            {
                foreach (var mod in _availableMods) mod.IsInstalled = false;
                _obsoleteMods = [];
            }

            UpdateCounts();
            RefreshBanner(modsPath, storagePath);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Ошибка загрузки каталога модов.");

            if (!_processSupervisor.IsGameRunning() && !storagePath.IsEmpty && !modsPath.IsEmpty &&
                _modSyncEngine.HasModsToMigrateFromGame([], modsPath))
            {
                try
                {
                    await _modSyncEngine.RecallModsToStorageAsync([], storagePath, modsPath, null, ct);
                }
                catch (Exception recallEx)
                {
                    _logger?.LogWarning(recallEx, "Не удалось выполнить офлайн-возврат модов в хранилище.");
                }
            }

            StatusChanged?.Invoke($"Ошибка: {ex.Message}", false);
            ToastRequested?.Invoke("Не удалось загрузить список модов", true);
            return false;
        }
        finally
        {
            IsLoadingCatalog = false;
            _ = Task.Delay(500, CancellationToken.None).ContinueWith(_ => Amurka.Shared.Platform.MemoryOptimizer.TrimWorkingSet(), TaskScheduler.Default);
        }
    }

    public void UpdateCounts()
    {
        AvailableCount = _availableMods.Count;
        // СКАЧАНО включает моды в modstorage и временно перемещённые в ~mods во время игры
        StorageCount = _availableMods.Count(m => m.IsInStorage || m.IsInstalled);
        InstalledCount = _availableMods.Count(m => m.IsInstalled);
    }

    public void RefreshBanner(ModsPath modsPath, ModStoragePath storagePath)
    {
        if (_availableMods.Count == 0) return;

        if (storagePath.IsEmpty)
        {
            SyncBannerTitle = "Хранилище модов недоступно";
            SyncBannerDescription = "Не удалось подготовить локальную папку для хранения модов.";
            StatusChanged?.Invoke("Ошибка локального хранилища модов", false);
            IsSyncBannerVisible = true;
            return;
        }

        int missingCount = _availableMods.Count(m => !m.IsInStorage && !m.IsInstalled);
        var extraInStorage = _modSyncEngine.FindUntrackedOrObsoleteStorageFiles(_availableMods, storagePath);

        if (missingCount > 0 || extraInStorage.Count > 0)
        {
            long missingBytes = _availableMods.Where(m => !m.IsInStorage && !m.IsInstalled).Sum(m => Math.Max(0, m.Size));
            SyncBannerTitle = "Доступны обновления модов на Яндекс Диске";
            if (extraInStorage.Count > 0)
            {
                SyncBannerDescription = $"К загрузке: {RussianTextFormatter.ModsCount(missingCount)} ({RussianTextFormatter.FormatBytes(missingBytes)}) · Устаревших: {extraInStorage.Count}";
            }
            else if (missingCount == _availableMods.Count)
            {
                SyncBannerDescription = $"Готово к загрузке: {RussianTextFormatter.ModsCount(missingCount)} ({RussianTextFormatter.FormatBytes(missingBytes)})";
            }
            else
            {
                SyncBannerDescription = $"Необходимо скачать: {missingCount} из {_availableMods.Count} ({RussianTextFormatter.FormatBytes(missingBytes)})";
            }
            StatusChanged?.Invoke(
                missingCount == _availableMods.Count
                    ? $"Требуется скачать {RussianTextFormatter.ModsCount(missingCount)}"
                    : $"Требуется обновить {RussianTextFormatter.ModsCount(missingCount)} из {_availableMods.Count}",
                false);
            IsSyncBannerVisible = true;
            return;
        }

        if (modsPath.IsEmpty)
        {
            SyncBannerTitle = "Укажите путь к папке SCUM";
            SyncBannerDescription = $"Скачаны все моды ({RussianTextFormatter.ModsCount(_availableMods.Count)}). Укажите папку с игрой SCUM.";
            StatusChanged?.Invoke("Укажите путь к игре в настройках", false);
            IsSyncBannerVisible = true;
            return;
        }

        IsSyncBannerVisible = false;
        StatusChanged?.Invoke(
            _processSupervisor.IsGameRunning()
                ? "SCUM запущен · моды активны"
                : "Моды скачаны и готовы к запуску игры",
            true);
    }

    public async Task<(bool isStorageSynced, List<ModItem> missingForStorage)> CheckSyncStatusAsync(
        ModsPath modsPath,
        ModStoragePath storagePath,
        CancellationToken ct = default)
    {
        if (storagePath.IsEmpty || _availableMods.Count == 0)
        {
            return (false, _availableMods);
        }

        await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath, ct);
        if (!modsPath.IsEmpty)
        {
            await _modSyncEngine.RefreshInstalledStateAsync(_availableMods, modsPath, ct);
        }

        var missing = _availableMods.Where(m => !m.IsInStorage && !m.IsInstalled).ToList();
        var extra = _modSyncEngine.FindUntrackedOrObsoleteStorageFiles(_availableMods, storagePath);
        return (missing.Count == 0 && extra.Count == 0, missing);
    }

    public async Task<bool> SynchronizeAsync(ModsPath modsPath, ModStoragePath storagePath, CancellationToken ct = default)
    {
        if (IsDownloading || IsLoadingCatalog) return false;

        if (storagePath.IsEmpty)
        {
            ToastRequested?.Invoke("Не удалось подготовить папку modstorage", true);
            return false;
        }

        if (_processSupervisor.IsGameRunning())
        {
            ToastRequested?.Invoke("Закройте SCUM перед синхронизацией модов", true);
            return false;
        }

        IsDownloading = true;
        int downloaded = 0;
        int errors = 0;
        int storageRemoved = 0;

        try
        {
            if (_availableMods.Count == 0)
            {
                _availableMods = await _catalogRepository.FetchAvailableModsAsync(null, ct);
                CurrentCatalogFingerprint = Services.ModManagerService.ComputeCatalogFingerprint(_availableMods);
            }

            if (!modsPath.IsEmpty)
            {
                await _modSyncEngine.RecallModsToStorageAsync(_availableMods, storagePath, modsPath, null, ct);
            }

            await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath, ct);
            var missingInStorage = _availableMods.Where(m => !m.IsInStorage).ToList();

            var downloadProgress = CreateProgressReporter("Загрузка в хранилище", "Загрузка модов");

            if (missingInStorage.Count > 0)
            {
                var downloadResult = await _modSyncEngine.DownloadToStorageAsync(missingInStorage, storagePath, downloadProgress, ct);
                if (downloadResult.IsSuccess)
                {
                    downloaded = downloadResult.Value.success;
                    errors = downloadResult.Value.errors;
                }
                else
                {
                    errors = missingInStorage.Count;
                }
            }

            if (errors == 0)
            {
                storageRemoved = await _modSyncEngine.RemoveObsoleteFromStorageAsync(_availableMods, storagePath, ct);
                await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath, ct);
            }

            UpdateCounts();
            RefreshBanner(modsPath, storagePath);

            if (errors > 0)
            {
                ToastRequested?.Invoke($"Не удалось завершить обновление: {RussianTextFormatter.ErrorsCount(errors)}. Повторите попытку.", true);
                StatusChanged?.Invoke("Загрузка модов не завершена", false);
                return false;
            }

            int totalChanges = downloaded + storageRemoved;
            if (totalChanges == 0)
            {
                ToastRequested?.Invoke("Все моды уже скачаны и актуальны", false);
                StatusChanged?.Invoke("Моды скачаны и готовы к запуску игры", true);
            }
            else
            {
                string toast = storageRemoved > 0
                    ? $"Синхронизация завершена: скачано {RussianTextFormatter.ModsCount(downloaded)}, удалено устаревших: {storageRemoved}"
                    : $"Синхронизация завершена: скачано {RussianTextFormatter.ModsCount(downloaded)}";
                ToastRequested?.Invoke(toast, false);
                StatusChanged?.Invoke($"Моды обновлены (+{downloaded}, -{storageRemoved})", true);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Ошибка синхронизации модов.");
            ToastRequested?.Invoke($"Ошибка: {ex.Message}", true);
            StatusChanged?.Invoke("Ошибка скачивания", false);
            return false;
        }
        finally
        {
            IsDownloading = false;
            DownloadCurrentFile = string.Empty;
            DownloadStageText = string.Empty;
            DownloadBytesSummary = string.Empty;
            _ = Task.Delay(500, CancellationToken.None).ContinueWith(_ => Amurka.Shared.Platform.MemoryOptimizer.TrimWorkingSet(), TaskScheduler.Default);
        }
    }

    public async Task<bool> ActivateModsForGameAsync(ModsPath modsPath, ModStoragePath storagePath, CancellationToken ct = default)
    {
        if (IsDownloading || IsLoadingCatalog) return false;
        if (storagePath.IsEmpty || modsPath.IsEmpty) return false;

        RunOnUi(() => IsDownloading = true);
        try
        {
            var moveProgress = CreateProgressReporter("Перемещение в ~mods", "Подготовка модов");
            var result = await _modSyncEngine.MoveStorageToModsAsync(_availableMods, storagePath, modsPath, moveProgress, ct);
            if (result.IsFailure)
            {
                if (!_processSupervisor.IsGameRunning())
                {
                    try
                    {
                        await _modSyncEngine.RecallModsToStorageAsync(_availableMods, storagePath, modsPath, null, CancellationToken.None);
                    }
                    catch (Exception rollbackEx)
                    {
                        _logger?.LogWarning(rollbackEx, "Ошибка отката частично перемещённых модов обратно в хранилище.");
                    }
                }

                await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath, CancellationToken.None);
                await _modSyncEngine.RefreshInstalledStateAsync(_availableMods, modsPath, CancellationToken.None);
                UpdateCounts();
                RefreshBanner(modsPath, storagePath);

                ToastRequested?.Invoke(result.Error ?? "Ошибка перемещения модов в ~mods", true);
                StatusChanged?.Invoke("Ошибка подготовки ~mods", false);
                return false;
            }

            await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath, ct);
            await _modSyncEngine.RefreshInstalledStateAsync(_availableMods, modsPath, ct);
            UpdateCounts();
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Ошибка перемещения модов из хранилища в ~mods.");
            ToastRequested?.Invoke($"Ошибка подготовки модов: {ex.Message}", true);
            return false;
        }
        finally
        {
            RunOnUi(() =>
            {
                IsDownloading = false;
                DownloadCurrentFile = string.Empty;
                DownloadStageText = string.Empty;
                DownloadBytesSummary = string.Empty;
            });
        }
    }

    public async Task RecallModsFromGameAsync(ModsPath modsPath, ModStoragePath storagePath, CancellationToken ct = default)
    {
        if (storagePath.IsEmpty || modsPath.IsEmpty) return;

        bool hasPendingRecall = _modSyncEngine.HasModsToMigrateFromGame(_availableMods, modsPath);
        if (hasPendingRecall)
        {
            RunOnUi(() => IsDownloading = true);
        }

        try
        {
            var recallProgress = hasPendingRecall
                ? CreateProgressReporter("Возврат модов в хранилище", "Возврат модов")
                : null;

            var result = await _modSyncEngine.RecallModsToStorageAsync(_availableMods, storagePath, modsPath, recallProgress, ct);
            await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath, ct);
            await _modSyncEngine.RefreshInstalledStateAsync(_availableMods, modsPath, ct);
            _obsoleteMods = await _modSyncEngine.FindObsoleteModsAsync(_availableMods, modsPath, ct);

            UpdateCounts();
            RefreshBanner(modsPath, storagePath);

            if (result.IsFailure)
            {
                ToastRequested?.Invoke($"Не удалось вернуть моды в хранилище: {result.Error}", true);
                StatusChanged?.Invoke("Не все моды возвращены в хранилище", false);
            }
            else if (result.Value.movedBack > 0)
            {
                ToastRequested?.Invoke($"Моды возвращены в хранилище ({RussianTextFormatter.ModsCount(result.Value.movedBack)})", false);
                _logger?.LogInformation("После закрытия SCUM возвращено в хранилище: {Moved}, очищено из ~mods: {Cleaned}.",
                    result.Value.movedBack, result.Value.cleaned);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Не удалось полностью вернуть моды из ~mods в хранилище.");
            ToastRequested?.Invoke("Не удалось полностью вернуть моды в хранилище", true);
        }
        finally
        {
            if (hasPendingRecall)
            {
                RunOnUi(() =>
                {
                    IsDownloading = false;
                    DownloadCurrentFile = string.Empty;
                    DownloadStageText = string.Empty;
                    DownloadBytesSummary = string.Empty;
                });
            }
        }
    }

    public async Task DeleteAllModsAsync(ModsPath modsPath, ModStoragePath storagePath)
    {
        if (IsDownloading || IsLoadingCatalog) return;

        if (_processSupervisor.IsGameRunning())
        {
            ToastRequested?.Invoke("Закройте SCUM перед удалением модов", true);
            return;
        }

        if (storagePath.IsEmpty)
        {
            ToastRequested?.Invoke("Хранилище модов недоступно", true);
            return;
        }

        bool confirmed = ConfirmationRequested?.Invoke(
            "Вы действительно хотите удалить все скачанные моды из хранилища модов?\n\nПапка ~mods затронута не будет.",
            "Подтверждение удаления") ?? true;

        if (!confirmed) return;

        try
        {
            int removedStorage = _modSyncEngine.DeleteAllStorageMods(storagePath);

            await _modSyncEngine.RefreshStorageStateAsync(_availableMods, storagePath);
            if (!modsPath.IsEmpty)
            {
                await _modSyncEngine.RefreshInstalledStateAsync(_availableMods, modsPath);
                _obsoleteMods = await _modSyncEngine.FindObsoleteModsAsync(_availableMods, modsPath);
            }
            else
            {
                foreach (var mod in _availableMods) mod.IsInstalled = false;
                _obsoleteMods = [];
            }

            UpdateCounts();
            RefreshBanner(modsPath, storagePath);

            string summary = removedStorage > 0
                ? $"Удалено из хранилища: {RussianTextFormatter.FilesCount(removedStorage)}"
                : "Хранилище модов уже пусто";
            ToastRequested?.Invoke(summary, false);
            StatusChanged?.Invoke(summary, true);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Ошибка удаления модов из хранилища.");
            ToastRequested?.Invoke($"Ошибка удаления: {ex.Message}", true);
        }
    }

    private Progress<SyncProgressReport> CreateProgressReporter(string defaultStage, string statusPrefix) =>
        new(report =>
        {
            RunOnUi(() =>
            {
                DownloadProgressPercent = report.Percent;
                DownloadCurrentFile = string.IsNullOrWhiteSpace(report.CurrentFile)
                    ? defaultStage
                    : report.CurrentFile;
                DownloadStageText = string.IsNullOrWhiteSpace(report.StatusText)
                    ? defaultStage
                    : report.StatusText;
                DownloadBytesSummary = report.TotalBytes > 0
                    ? $"{RussianTextFormatter.FormatBytes(report.DownloadedBytes)} / {RussianTextFormatter.FormatBytes(report.TotalBytes)}"
                    : string.Empty;
                DownloadProgressLabel = report.TotalBytes > 0
                    ? $"{DownloadCurrentFile} — {DownloadBytesSummary}"
                    : DownloadStageText;
                StatusChanged?.Invoke($"{statusPrefix}: {report.Percent}%", true);
            });
        });

    [RelayCommand]
    public void DismissBanner()
    {
        IsSyncBannerVisible = false;
    }
}
