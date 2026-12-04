using Amurka.Shared.Core.Domain.Results;
using AmurkaLauncher.Core.Domain.Enums;
using AmurkaLauncher.Core.Domain.ValueObjects;

namespace AmurkaLauncher.Infrastructure.Abstractions;

public interface IGameLauncherService
{
    bool IsSteamRunning();
    bool IsSteamReady();
    bool CanStartSteam(GamePath gamePath);
    Task<Result> EnsureSteamStartedAsync(GamePath gamePath, CancellationToken ct = default);
    Result LaunchGame(GamePath gamePath, LaunchMode mode);
    Task<Result> LaunchGameAsync(GamePath gamePath, LaunchMode mode, CancellationToken ct = default);
}
