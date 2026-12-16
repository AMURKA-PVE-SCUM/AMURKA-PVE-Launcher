namespace AmurkaLauncher.Infrastructure.Abstractions;

public enum WindowsNotificationAction
{
    OpenLauncher,
    SyncMods,
    UpdateLauncher
}

public interface IWindowsNotificationService
{
    event Action<WindowsNotificationAction>? ActionActivated;

    void Initialize();

    void NotifyModsUpdatedOnYandex(int totalMods, int missingForStorageCount, long missingBytes);

    void NotifyLauncherUpdateAvailable(string version, string releaseNotesSummary);

    void NotifySyncCompleted(int downloadedToStorage, int deployedToGame, int removed);

    void NotifyDeployNeededBeforeLaunch(int missingInGame);

    string BuildToastXmlPayload(
        string title,
        string body,
        string attribution,
        string launchAction,
        string? primaryActionArg,
        string? primaryButtonText,
        string? secondaryActionArg = null,
        string? secondaryButtonText = null,
        bool silentAudio = false);
}
