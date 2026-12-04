using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Amurka.Shared.Core.Constants;
using Amurka.Shared.Core.Domain.Results;
using AmurkaLauncher.Core.Domain.Enums;
using AmurkaLauncher.Core.Domain.ValueObjects;
using AmurkaLauncher.Infrastructure.Abstractions;
using AmurkaLauncher.Infrastructure.Services.Game;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AmurkaLauncher.Services;

/// <summary>
/// Запускает SCUM строго через клиент Steam (AppID 513710), передавая выбранный графический API и аргументы оптимизации.
/// </summary>
public sealed class GameLauncherService : IGameLauncherService
{
    private readonly FrozenDictionary<LaunchMode, ILaunchStrategy> _strategies;
    private readonly ILaunchStrategy _fallbackStrategy;
    private readonly ISteamClientLocator _steamLocator;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;
    private readonly ILogger<GameLauncherService>? _logger;

    [ActivatorUtilitiesConstructor]
    public GameLauncherService(
        IEnumerable<ILaunchStrategy> launchStrategies,
        ISteamClientLocator? steamLocator = null,
        ILogger<GameLauncherService>? logger = null)
        : this(launchStrategies, steamLocator ?? CreateDefaultSteamLocator(), Process.Start, logger)
    {
    }

    public GameLauncherService(
        IEnumerable<ILaunchStrategy> launchStrategies,
        ISteamClientLocator steamLocator,
        Func<ProcessStartInfo, Process?> processStarter,
        ILogger<GameLauncherService>? logger = null)
    {
        _strategies = launchStrategies.ToFrozenDictionary(s => s.Mode);
        _fallbackStrategy = _strategies.GetValueOrDefault(LaunchMode.Dx11) ?? _strategies.Values.First();
        _steamLocator = steamLocator;
        _processStarter = processStarter;
        _logger = logger;
    }

    public GameLauncherService() : this([
        new Infrastructure.Services.Game.Strategies.Dx11LaunchStrategy(),
        new Infrastructure.Services.Game.Strategies.Dx12LaunchStrategy(),
        new Infrastructure.Services.Game.Strategies.VulkanLaunchStrategy()
    ])
    {
    }

    private static SteamClientLocator CreateDefaultSteamLocator()
    {
        if (OperatingSystem.IsWindows())
            return new SteamClientLocator();

        throw new PlatformNotSupportedException("Steam locator supports Windows only.");
    }

    public Result LaunchGame(GamePath gamePath, LaunchMode mode)
    {
        string? exePath = gamePath.FindExecutable();
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return Result.Failure("Исполняемый файл SCUM.exe не найден");
        }

        var strategy = _strategies.GetValueOrDefault(mode, _fallbackStrategy);

        try
        {
            string? steamExe = _steamLocator.FindSteamExecutable(gamePath);
            if (!string.IsNullOrWhiteSpace(steamExe) && File.Exists(steamExe))
            {
                return LaunchViaSteamExecutable(steamExe, strategy);
            }

            if (_steamLocator.IsSteamUriRegistered())
            {
                return LaunchViaSteamProtocol(strategy);
            }

            _logger?.LogError("Клиент Steam не найден. Прямой запуск SCUM.exe отключен для гарантии запуска через Steam.");
            return Result.Failure("Клиент Steam не найден! Установите Steam или запустите его перед стартом игры.");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Ошибка запуска SCUM через Steam.");
            return Result.Failure($"Ошибка запуска через Steam: {ex.Message}");
        }
    }

    public void LaunchGame(string exePath, string mode)
    {
        var result = LaunchGame(GamePath.From(Path.GetDirectoryName(exePath)), LaunchModeExtensions.FromKey(mode));
        if (result.IsFailure)
        {
            throw new InvalidOperationException(result.Error);
        }
    }

    private Result LaunchViaSteamExecutable(string steamExe, ILaunchStrategy strategy)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = steamExe,
            WorkingDirectory = Path.GetDirectoryName(steamExe) ?? string.Empty,
            UseShellExecute = false
        };

        startInfo.ArgumentList.Add("-applaunch");
        startInfo.ArgumentList.Add(AppConstants.ScumSteamAppId);
        strategy.EnrichProcessStartInfo(startInfo);

        _logger?.LogInformation("Запуск SCUM через Steam ({SteamExe}) с режимом {Mode}.", steamExe, strategy.Mode);

        try
        {
            _processStarter(startInfo);
        }
        catch (Win32Exception winEx) when (winEx.NativeErrorCode == 740)
        {
            // Fallback с системным шеллом при требовании повышения прав UAC для steam.exe
            var elevatedStartInfo = new ProcessStartInfo
            {
                FileName = steamExe,
                WorkingDirectory = Path.GetDirectoryName(steamExe) ?? string.Empty,
                UseShellExecute = true,
                Arguments = string.Join(' ', startInfo.ArgumentList.Select(QuoteIfNeeded))
            };
            _processStarter(elevatedStartInfo);
        }

        return Result.Success();
    }

    private Result LaunchViaSteamProtocol(ILaunchStrategy strategy)
    {
        var argsProbe = new ProcessStartInfo();
        strategy.EnrichProcessStartInfo(argsProbe);

        string joinedArgs = string.Join(' ', argsProbe.ArgumentList);
        string steamUri = $"steam://run/{AppConstants.ScumSteamAppId}//{Uri.EscapeDataString(joinedArgs)}/";

        _logger?.LogInformation("steam.exe не найден напрямую; запуск SCUM через Steam URI ({Mode}).", strategy.Mode);

        _processStarter(new ProcessStartInfo
        {
            FileName = steamUri,
            UseShellExecute = true
        });

        return Result.Success();
    }

    private static string QuoteIfNeeded(string arg) =>
        arg.Contains(' ') ? $"\"{arg}\"" : arg;
}
