namespace AmurkaLauncher.Infrastructure.Abstractions;

public interface INotificationSoundService
{
    void PlayModsUpdateChime();

    byte[] BuildSoftUpdateChimeWav();
}
