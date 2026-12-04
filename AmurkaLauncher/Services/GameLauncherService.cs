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
/// Запускает SCUM.exe напрямую с выбранными параметрами графического API и оптимизации,
/// предварительно гарантируя полную инициализацию и сетевую готовность клиента Steam.
/// </summary>
public sealed class GameLauncherService : IGameLauncherService
{
    private static readonly TimeSpan DefaultColdBootTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultNetworkStabilizationDelay = TimeSpan.FromSeconds(3);

    private readonly FrozenDictionary<LaunchMode, ILaunchStrategy> _strategies;
    private readonly ILaunchStrategy _fallbackStrategy;
    private readonly ISteamClientLocator _steamLocator;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;
    private readonly TimeSpan _coldBootTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _networkStabilizationDelay;
    private readonly ILogger<GameLauncherService>? _logger;

    [ActivatorUtilitiesConstructor]
    public GameLauncherService(
        IEnumerable<ILaunchStrategy> launchStrategies,
        ISteamClientLocator? steamLocator = null,
        ILogger<GameLauncherService>? logger = null)
        : this(
            launchStrategies,
            steamLocator ?? CreateDefaultSteamLocator(),
            Process.Start,
            DefaultColdBootTimeout,
            DefaultPollInterval,
            DefaultNetworkStabilizationDelay,
            logger)
    {
    }

    public GameLauncherService(
        IEnumerable<ILaunchStrategy> launchStrategies,
        ISteamClientLocator steamLocator,
        Func<ProcessStartInfo, Process?> processStarter,
        TimeSpan? coldBootTimeout = null,
        TimeSpan? pollInterval = null,
        TimeSpan? networkStabilizationDelay = null,
        ILogger<GameLauncherService>? logger = null)
    {
        _strategies = launchStrategies.ToFrozenDictionary(s => s.Mode);
        _fallbackStrategy = _strategies.GetValueOrDefault(LaunchMode.Dx11) ?? _strategies.Values.First();
        _steamLocator = steamLocator;
        _processStarter = processStarter;
        _coldBootTimeout = coldBootTimeout ?? DefaultColdBootTimeout;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _networkStabilizationDelay = networkStabilizationDelay ?? DefaultNetworkStabilizationDelay;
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

    public bool IsSteamRunning() => _steamLocator.IsSteamRunning();

    public bool IsSteamReady() => _steamLocator.IsSteamReady();

    public bool CanStartSteam(GamePath gamePath)
    {
        string? steamExe = _steamLocator.FindSteamExecutable(gamePath);
        return (!string.IsNullOrWhiteSpace(steamExe) && File.Exists(steamExe)) || _steamLocator.IsSteamUriRegistered();
    }

    public async Task<Result> EnsureSteamStartedAsync(GamePath gamePath, CancellationToken ct = default)
    {
        if (_steamLocator.IsSteamReady())
            return Result.Success();

        string? steamExe = _steamLocator.FindSteamExecutable(gamePath);
        bool hasSteamExe = !string.IsNullOrWhiteSpace(steamExe) && File.Exists(steamExe);
        bool uriRegistered = _steamLocator.IsSteamUriRegistered();

        if (!hasSteamExe && !uriRegistered)
        {
            return Result.Failure("Клиент Steam не найден! Установите Steam и войдите в аккаунт перед запуском игры.");
        }

        try
        {
            if (!_steamLocator.IsSteamRunning())
            {
                if (hasSteamExe)
                {
                    _logger?.LogInformation("Запуск клиента Steam ({SteamExe}) перед стартом SCUM.", steamExe);
                    using Process? bootProcess = _processStarter(new ProcessStartInfo
                    {
                        FileName = steamExe!,
                        WorkingDirectory = Path.GetDirectoryName(steamExe!) ?? string.Empty,
                        UseShellExecute = true
                    });
                }
                else
                {
                    _logger?.LogInformation("Запуск клиента Steam через протокол steam://open/main.");
                    using Process? uriProcess = _processStarter(new ProcessStartInfo
                    {
                        FileName = "steam://open/main",
                        UseShellExecute = true
                    });
                }
            }

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < _coldBootTimeout)
            {
                ct.ThrowIfCancellationRequested();
                if (_steamLocator.IsSteamReady())
                {
                    // Даем Steam несколько секунд после авторизации на установление сетевой сессии (CM/Auth Ticket),
                    // чтобы сетевое подключение внутри SCUM сразу работало корректно.
                    if (_networkStabilizationDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_networkStabilizationDelay, ct);
                    }
                    return Result.Success();
                }

                await Task.Delay(_pollInterval, ct);
            }

            if (_steamLocator.IsSteamRunning())
            {
                return Result.Failure("Steam запущен, но вход в аккаунт ещё не выполнен. Войдите в Steam и нажмите «ЗАПУСТИТЬ ИГРУ» повторно.");
            }

            return Result.Failure("Не удалось дождаться запуска Steam. Откройте Steam вручную и повторите попытку.");
        }
        catch (OperationCanceledException)
        {
            return Result.Failure("Ожидание запуска Steam отменено.");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Ошибка при запуске клиента Steam.");
            return Result.Failure($"Не удалось запустить Steam: {ex.Message}");
        }
    }

    public Task<Result> LaunchGameAsync(GamePath gamePath, LaunchMode mode, CancellationToken ct = default)
        => Task.FromResult(LaunchGame(gamePath, mode));

    public Result LaunchGame(GamePath gamePath, LaunchMode mode)
    {
        string? exePath = gamePath.FindExecutable();
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return Result.Failure("Исполняемый файл SCUM.exe не найден");
        }

        if (!_steamLocator.IsSteamRunning())
        {
            return Result.Failure("Клиент Steam не запущен! Пожалуйста, запустите Steam перед стартом игры.");
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                UseShellExecute = false
            };

            // Передаем AppID SCUM для стабильной инициализации Steamworks (сетевая сессия и тикеты авторизации)
            startInfo.Environment["SteamAppId"] = AppConstants.ScumSteamAppId;
            startInfo.Environment["SteamGameId"] = AppConstants.ScumSteamAppId;

            var strategy = _strategies.GetValueOrDefault(mode, _fallbackStrategy);
            strategy.EnrichProcessStartInfo(startInfo);

            _logger?.LogInformation("Прямой запуск {ExePath} (режим {Mode}) при активном Steam.", exePath, strategy.Mode);

            try
            {
                using Process? gameProcess = _processStarter(startInfo);
            }
            catch (Win32Exception winEx) when (winEx.NativeErrorCode == 740)
            {
                // Fallback с системным шеллом для запроса повышения прав UAC
                var elevatedStartInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                    UseShellExecute = true,
                    Arguments = string.Join(' ', startInfo.ArgumentList.Select(QuoteIfNeeded))
                };
                using Process? elevatedProcess = _processStarter(elevatedStartInfo);
            }

            return Result.Success();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Ошибка запуска SCUM.exe.");
            return Result.Failure($"Ошибка запуска: {ex.Message}");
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

    private static string QuoteIfNeeded(string arg) =>
        arg.Contains(' ') ? $"\"{arg}\"" : arg;
}
