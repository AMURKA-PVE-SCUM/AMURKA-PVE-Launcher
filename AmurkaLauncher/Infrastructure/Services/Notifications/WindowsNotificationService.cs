using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Windows;
using Amurka.Shared.Core.Constants;
using Amurka.Shared.Core.Formatting;
using AmurkaLauncher.Infrastructure.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace AmurkaLauncher.Infrastructure.Services.Notifications;

public sealed class WindowsNotificationService(
    ITrayManagerService trayManagerService,
    IProcessSupervisor processSupervisor,
    ILogger<WindowsNotificationService>? logger = null) : IWindowsNotificationService
{
    private const string ModsGroup = "mods";
    private const string ModsUpdateTag = "mods-update";
    private const string ModsSyncDoneTag = "mods-sync-done";
    private const string LauncherUpdateGroup = "updates";
    private const string LauncherUpdateTag = "launcher-update";

    private string? _cachedLogoPath;
    private bool _initialized;

    public event Action<WindowsNotificationAction>? ActionActivated;

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppConstants.ToastAppUserModelId);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Не удалось установить AUMID текущего процесса.");
        }

        _cachedLogoPath = EnsureToastLogoExtracted();
        EnsureRegistryAumidEntry(_cachedLogoPath);
    }

    public void NotifyModsUpdatedOnYandex(int totalMods, int missingForStorageCount, long missingBytes)
    {
        string sizeText = RussianTextFormatter.FormatBytes(missingBytes);
        string title = "Обновление модов AMURKA PVE";
        string body = missingForStorageCount > 0
            ? $"На Яндекс Диске доступны обновления: требуется скачать {RussianTextFormatter.ModsCount(missingForStorageCount)} из {totalMods} ({sizeText})."
            : $"Список модов на Яндекс Диске изменён (всего {RussianTextFormatter.ModsCount(totalMods)}). Требуется синхронизация.";

        string xml = BuildToastXmlPayload(
            title,
            body,
            "Яндекс Диск · AMURKA PVE",
            "action=sync",
            "action=sync",
            "Синхронизировать",
            "action=open",
            "Открыть лаунчер",
            silentAudio: true);

        ShowToastOrFallback(xml, ModsUpdateTag, ModsGroup, title, body);
    }

    public void NotifyLauncherUpdateAvailable(string version, string releaseNotesSummary)
    {
        string summary = string.IsNullOrWhiteSpace(releaseNotesSummary)
            ? "Доступна новая сборка лаунчера с улучшениями и исправлениями."
            : releaseNotesSummary.Trim();
        if (summary.Length > 160)
        {
            summary = summary[..157] + "...";
        }

        string title = $"Доступно обновление лаунчера v{version}";
        string xml = BuildToastXmlPayload(
            title,
            summary,
            $"AMURKA PVE v{AppConstants.Version} → v{version}",
            "action=update",
            "action=update",
            "Обновить сейчас",
            "action=open",
            "Открыть");

        ShowToastOrFallback(xml, LauncherUpdateTag, LauncherUpdateGroup, title, summary);
    }

    public void NotifySyncCompleted(int downloadedToStorage, int deployedToGame, int removed)
    {
        string title = "Моды синхронизированы";
        string body = $"Скачано: {RussianTextFormatter.ModsCount(downloadedToStorage)}, применено в игру: {deployedToGame}, удалено лишних: {removed}.";

        string xml = BuildToastXmlPayload(
            title,
            body,
            "AMURKA PVE · Готово к запуску",
            "action=open",
            null,
            null);

        ShowToastOrFallback(xml, ModsSyncDoneTag, ModsGroup, title, body);
    }

    public void NotifyDeployNeededBeforeLaunch(int missingInGame)
    {
        string title = "Подготовка модов к запуску";
        string body = $"Перенос {RussianTextFormatter.ModsCount(missingInGame)} в папку ~mods перед запуском SCUM.";

        string xml = BuildToastXmlPayload(
            title,
            body,
            "AMURKA PVE · Подготовка ~mods",
            "action=open",
            null,
            null);

        ShowToastOrFallback(xml, ModsSyncDoneTag, ModsGroup, title, body);
    }

    public string BuildToastXmlPayload(
        string title,
        string body,
        string attribution,
        string launchAction,
        string? primaryActionArg,
        string? primaryButtonText,
        string? secondaryActionArg = null,
        string? secondaryButtonText = null,
        bool silentAudio = false)
    {
        string escTitle = EscapeXml(title);
        string escBody = EscapeXml(body);
        string escAttribution = EscapeXml(attribution);
        string escLaunch = EscapeXml(launchAction);

        var sb = new StringBuilder();
        sb.Append("<toast launch=\"").Append(escLaunch).Append("\">");
        sb.Append("<visual><binding template=\"ToastGeneric\">");

        string? logoPath = _cachedLogoPath;
        if (!string.IsNullOrWhiteSpace(logoPath) && File.Exists(logoPath))
        {
            sb.Append("<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"")
              .Append(EscapeXml(new Uri(logoPath).AbsoluteUri))
              .Append("\" />");
        }

        sb.Append("<text>").Append(escTitle).Append("</text>");
        sb.Append("<text>").Append(escBody).Append("</text>");

        if (!string.IsNullOrWhiteSpace(escAttribution))
        {
            sb.Append("<text placement=\"attribution\">").Append(escAttribution).Append("</text>");
        }

        sb.Append("</binding></visual>");

        if (!string.IsNullOrWhiteSpace(primaryButtonText) && !string.IsNullOrWhiteSpace(primaryActionArg))
        {
            sb.Append("<actions>");
            sb.Append("<action content=\"")
              .Append(EscapeXml(primaryButtonText))
              .Append("\" arguments=\"")
              .Append(EscapeXml(primaryActionArg))
              .Append("\" activationType=\"foreground\" />");

            if (!string.IsNullOrWhiteSpace(secondaryButtonText) && !string.IsNullOrWhiteSpace(secondaryActionArg))
            {
                sb.Append("<action content=\"")
                  .Append(EscapeXml(secondaryButtonText))
                  .Append("\" arguments=\"")
                  .Append(EscapeXml(secondaryActionArg))
                  .Append("\" activationType=\"foreground\" />");
            }

            sb.Append("</actions>");
        }

        if (silentAudio)
        {
            sb.Append("<audio silent=\"true\" />");
        }

        sb.Append("</toast>");
        return sb.ToString();
    }

    private void ShowToastOrFallback(string xmlPayload, string tag, string group, string fallbackTitle, string fallbackBody)
    {
        if (!_initialized) Initialize();

        bool suppressPopupDuringGame = processSupervisor.IsGameRunning();

        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            {
                trayManagerService.ShowBalloonNotification(fallbackTitle, fallbackBody);
                return;
            }

            var doc = new XmlDocument();
            doc.LoadXml(xmlPayload);

            var toast = new ToastNotification(doc)
            {
                Tag = tag,
                Group = group,
                ExpirationTime = DateTimeOffset.UtcNow.AddHours(12),
                SuppressPopup = suppressPopupDuringGame
            };

            toast.Activated += (_, args) => HandleToastActivated(args);
            ToastNotificationManager.CreateToastNotifier(AppConstants.ToastAppUserModelId).Show(toast);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Не удалось показать WinRT Toast ({Tag}); используется трей-уведомление.", tag);
            if (!suppressPopupDuringGame)
            {
                trayManagerService.ShowBalloonNotification(fallbackTitle, fallbackBody);
            }
        }
    }

    private void HandleToastActivated(object rawArgs)
    {
        string arguments = (rawArgs as ToastActivatedEventArgs)?.Arguments ?? string.Empty;
        WindowsNotificationAction action = arguments switch
        {
            string s when s.Contains("action=sync", StringComparison.OrdinalIgnoreCase) => WindowsNotificationAction.SyncMods,
            string s when s.Contains("action=update", StringComparison.OrdinalIgnoreCase) => WindowsNotificationAction.UpdateLauncher,
            _ => WindowsNotificationAction.OpenLauncher
        };

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ActionActivated?.Invoke(action));
        }
        else
        {
            ActionActivated?.Invoke(action);
        }
    }

    private string? EnsureToastLogoExtracted()
    {
        try
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "amurka-launcher");
            Directory.CreateDirectory(folder);

            string targetPath = Path.Combine(folder, "toast-icon.png");
            if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
            {
                return targetPath;
            }

            if (Application.Current == null) return null;

            var resourceInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Resources/icon.png", UriKind.Absolute));
            if (resourceInfo?.Stream == null) return null;

            using Stream src = resourceInfo.Stream;
            string tmp = targetPath + ".tmp";
            using (var fs = File.Create(tmp))
            {
                src.CopyTo(fs);
            }
            File.Move(tmp, targetPath, overwrite: true);
            return targetPath;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Не удалось извлечь иконку для Windows Toast.");
            return null;
        }
    }

    private void EnsureRegistryAumidEntry(string? logoPath)
    {
        try
        {
            string subKey = $@"Software\Classes\AppUserModelId\{AppConstants.ToastAppUserModelId}";
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(subKey, writable: true);
            key.SetValue("DisplayName", AppConstants.AppName, RegistryValueKind.String);
            key.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);

            string? iconValue = !string.IsNullOrWhiteSpace(logoPath) && File.Exists(logoPath)
                ? logoPath
                : Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(iconValue))
            {
                key.SetValue("IconUri", iconValue, RegistryValueKind.String);
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Не удалось зарегистрировать HKCU AppUserModelId для Toast.");
        }
    }

    private static string EscapeXml(string value) =>
        SecurityElement.Escape(value) ?? string.Empty;

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);
}
