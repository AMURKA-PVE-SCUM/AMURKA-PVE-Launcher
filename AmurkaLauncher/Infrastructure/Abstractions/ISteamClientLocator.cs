using AmurkaLauncher.Core.Domain.ValueObjects;

namespace AmurkaLauncher.Infrastructure.Abstractions;

/// <summary>
/// Поиск установленного клиента Steam и проверка регистрации URI-схемы steam://.
/// </summary>
public interface ISteamClientLocator
{
    string? FindSteamExecutable(GamePath? gamePath = null);
    bool IsSteamUriRegistered();
    bool IsSteamRunning();
    bool IsSteamReady();
}
