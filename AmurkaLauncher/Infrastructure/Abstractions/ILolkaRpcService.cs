namespace AmurkaLauncher.Infrastructure.Abstractions;

/// <summary>
/// Управляет локальным Rich Presence для клиента Lolka X поверх совместимого IPC-протокола.
/// </summary>
public interface ILolkaRpcService : IDisposable
{
    void Initialize();
    void UpdatePresence(bool isInGame, string? launchModeLabel = null);
    void RefreshConnectionIfNeeded();
}
