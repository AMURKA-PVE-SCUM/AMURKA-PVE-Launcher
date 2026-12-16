using System.IO;
using Amurka.Shared.Core.Formatting;
using AmurkaLauncher.Infrastructure.Abstractions;
using AmurkaLauncher.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmurkaLauncher.Presentation.ViewModels;

public sealed partial class UpdateModalViewModel(IUpdateService updateService) : ViewModelBase
{
    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private bool _isDownloadingUpdate;

    [ObservableProperty]
    private string _updateVersion = string.Empty;

    [ObservableProperty]
    private string _updateDescription = "Нажмите «Обновить», чтобы загрузить новую версию лаунчера.";

    [ObservableProperty]
    private double _updateProgressPercent;

    [ObservableProperty]
    private string _updateProgressLabel = "0%";

    private UpdateInfo? _currentUpdate;
    private string? _downloadedInstallerPath;
    private string? _dismissedVersion;

    public bool IsDismissedForVersion(string version) =>
        !string.IsNullOrWhiteSpace(_dismissedVersion) &&
        string.Equals(_dismissedVersion, version, StringComparison.OrdinalIgnoreCase);

    public event Action<string, bool>? ToastRequested;

    public bool SetAvailableUpdate(UpdateInfo update, bool forceShow = false)
    {
        bool isNewVersion = _currentUpdate == null ||
                            !string.Equals(_currentUpdate.Version, update.Version, StringComparison.OrdinalIgnoreCase);

        _currentUpdate = update;
        UpdateVersion = update.Version;
        if (!string.IsNullOrWhiteSpace(update.Changelog))
        {
            UpdateDescription = update.Changelog;
        }

        if (forceShow)
        {
            _dismissedVersion = null;
        }

        if (!IsDismissedForVersion(update.Version))
        {
            IsVisible = true;
            return isNewVersion || forceShow;
        }

        return false;
    }

    public void ForceShowPendingUpdate()
    {
        if (_currentUpdate == null) return;
        _dismissedVersion = null;
        IsVisible = true;
    }

    [RelayCommand]
    public async Task DownloadUpdateAsync()
    {
        if (_currentUpdate == null || IsDownloadingUpdate) return;

        if (!string.IsNullOrEmpty(_downloadedInstallerPath) && File.Exists(_downloadedInstallerPath))
        {
            updateService.InstallUpdate(_downloadedInstallerPath);
            return;
        }

        IsDownloadingUpdate = true;
        try
        {
            _downloadedInstallerPath = await updateService.DownloadUpdateAsync(
                _currentUpdate,
                (percent, downloaded, total) =>
                {
                    RunOnUi(() =>
                    {
                        UpdateProgressPercent = percent;
                        UpdateProgressLabel = $"{percent}% ({RussianTextFormatter.FormatBytes(downloaded)} / {RussianTextFormatter.FormatBytes(total)})";
                    });
                });

            UpdateDescription = "Загрузка завершена. Запуск установщика...";
            await Task.Delay(400);
            if (!string.IsNullOrEmpty(_downloadedInstallerPath))
            {
                updateService.InstallUpdate(_downloadedInstallerPath);
                System.Windows.Application.Current?.Shutdown();
            }
        }
        catch (Exception ex)
        {
            ToastRequested?.Invoke($"Ошибка загрузки обновления: {ex.Message}", true);
            UpdateDescription = "Ошибка загрузки обновления. Повторите попытку.";
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    [RelayCommand]
    public void Dismiss()
    {
        if (!string.IsNullOrWhiteSpace(UpdateVersion))
        {
            _dismissedVersion = UpdateVersion;
        }
        IsVisible = false;
    }
}
