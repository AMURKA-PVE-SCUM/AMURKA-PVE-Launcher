using System.ComponentModel;
using System.Diagnostics;
using Amurka.Shared.Core.Constants;
using AmurkaLauncher.Core.Domain.Enums;
using AmurkaLauncher.Core.Domain.ValueObjects;
using AmurkaLauncher.Infrastructure.Abstractions;
using AmurkaLauncher.Infrastructure.Services.Game;
using AmurkaLauncher.Infrastructure.Services.Game.Strategies;
using AmurkaLauncher.Services;
using ModSync.Tests.TestHelpers;
using Xunit;

namespace ModSync.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class GameLauncherSteamTests
{
    private sealed class StubSteamLocator(
        string? steamExePath,
        bool uriRegistered,
        Func<bool>? isRunning = null,
        Func<bool>? isReady = null) : ISteamClientLocator
    {
        public string? FindSteamExecutable(GamePath? gamePath = null) => steamExePath;
        public bool IsSteamUriRegistered() => uriRegistered;
        public bool IsSteamRunning() => isRunning?.Invoke() ?? false;
        public bool IsSteamReady() => isReady?.Invoke() ?? IsSteamRunning();
    }

    private static ILaunchStrategy[] CreateDefaultStrategies() =>
    [
        new Dx11LaunchStrategy(),
        new Dx12LaunchStrategy(),
        new VulkanLaunchStrategy()
    ];

    [Theory]
    [InlineData(LaunchMode.Dx11, null)]
    [InlineData(LaunchMode.Dx12, "-dx12")]
    [InlineData(LaunchMode.Vulkan, "-vulkan")]
    public async Task LaunchGameAsyncStartsScumExeDirectlyWithArgsWhenSteamIsRunning(
        LaunchMode mode,
        string? expectedModeFlag)
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        string scumExe = temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");

        var launches = new List<ProcessStartInfo>();
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(steamExePath: null, uriRegistered: false, isRunning: () => true, isReady: () => true),
            psi =>
            {
                launches.Add(psi);
                return null;
            });

        var result = await service.LaunchGameAsync(GamePath.From(gameRoot), mode);

        Assert.True(result.IsSuccess);
        Assert.Single(launches);
        Assert.Equal(scumExe, launches[0].FileName);
        Assert.Equal(Path.GetDirectoryName(scumExe), launches[0].WorkingDirectory);
        Assert.False(launches[0].UseShellExecute);
        Assert.Equal(AppConstants.ScumSteamAppId, launches[0].Environment["SteamAppId"]);
        Assert.Equal(AppConstants.ScumSteamAppId, launches[0].Environment["SteamGameId"]);
        Assert.Contains("-nobattleye", launches[0].ArgumentList);
        Assert.Contains("-skipfilestreamingchecks", launches[0].ArgumentList);
        Assert.Contains("-nohmd", launches[0].ArgumentList);
        Assert.Contains("-nosplash", launches[0].ArgumentList);
        Assert.Contains("-fileopenlog", launches[0].ArgumentList);

        if (expectedModeFlag != null)
        {
            Assert.Contains(expectedModeFlag, launches[0].ArgumentList);
        }
    }

    [Fact]
    public async Task LaunchGameAsyncFailsWithSteamWarningWhenSteamNotRunning()
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");
        string fakeSteamExe = temp.CreateFile(@"Steam\steam.exe", "MZ");

        bool startedAnyProcess = false;
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(fakeSteamExe, uriRegistered: true, isRunning: () => false),
            _ =>
            {
                startedAnyProcess = true;
                return null;
            });

        var result = await service.LaunchGameAsync(GamePath.From(gameRoot), LaunchMode.Dx11);

        Assert.True(result.IsFailure);
        Assert.False(startedAnyProcess);
        Assert.Contains("Steam", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnsureSteamStartedAsyncStartsSteamCleanlyAndWaitsUntilReadyBeforeLaunchingGame()
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        string scumExe = temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");
        string fakeSteamExe = temp.CreateFile(@"Steam\steam.exe", "MZ");

        bool running = false;
        int readyChecks = 0;
        var launches = new List<ProcessStartInfo>();

        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(
                fakeSteamExe,
                uriRegistered: true,
                isRunning: () => running,
                isReady: () =>
                {
                    readyChecks++;
                    return running && readyChecks >= 2;
                }),
            psi =>
            {
                launches.Add(psi);
                if (string.Equals(psi.FileName, fakeSteamExe, StringComparison.OrdinalIgnoreCase))
                {
                    running = true;
                }
                return null;
            },
            coldBootTimeout: TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromMilliseconds(10),
            networkStabilizationDelay: TimeSpan.FromMilliseconds(20));

        var steamResult = await service.EnsureSteamStartedAsync(GamePath.From(gameRoot));
        Assert.True(steamResult.IsSuccess);

        var gameResult = await service.LaunchGameAsync(GamePath.From(gameRoot), LaunchMode.Vulkan);
        Assert.True(gameResult.IsSuccess);

        Assert.Equal(2, launches.Count);
        Assert.Equal(fakeSteamExe, launches[0].FileName);
        Assert.True(launches[0].UseShellExecute);
        Assert.True(string.IsNullOrEmpty(launches[0].Arguments));

        Assert.Equal(scumExe, launches[1].FileName);
        Assert.False(launches[1].UseShellExecute);
        Assert.Equal(AppConstants.ScumSteamAppId, launches[1].Environment["SteamAppId"]);
        Assert.Contains("-vulkan", launches[1].ArgumentList);
    }

    [Fact]
    public async Task EnsureSteamStartedAsyncWaitsWhenSteamRunningButNotYetLoggedIn()
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");
        string fakeSteamExe = temp.CreateFile(@"Steam\steam.exe", "MZ");

        int checks = 0;
        bool spawnedProcess = false;
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(
                fakeSteamExe,
                uriRegistered: true,
                isRunning: () => true,
                isReady: () => ++checks >= 3),
            _ =>
            {
                spawnedProcess = true;
                return null;
            },
            coldBootTimeout: TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromMilliseconds(10),
            networkStabilizationDelay: TimeSpan.FromMilliseconds(10));

        var result = await service.EnsureSteamStartedAsync(GamePath.From(gameRoot));

        Assert.True(result.IsSuccess);
        Assert.False(spawnedProcess);
        Assert.True(checks >= 3);
    }

    [Fact]
    public async Task EnsureSteamStartedAsyncFailsWhenSteamMissingFromSystem()
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");

        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(steamExePath: null, uriRegistered: false, isRunning: () => false),
            _ => null);

        var result = await service.EnsureSteamStartedAsync(GamePath.From(gameRoot));

        Assert.True(result.IsFailure);
        Assert.Contains("Steam", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LaunchGameAsyncFailsWhenScumExecutableIsMissing()
    {
        using var temp = new TempTestDir();
        string emptyGameRoot = temp.CreateSubFolder("EmptySCUM");

        bool startedAnyProcess = false;
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(steamExePath: null, uriRegistered: false, isRunning: () => true),
            _ =>
            {
                startedAnyProcess = true;
                return null;
            });

        var result = await service.LaunchGameAsync(GamePath.From(emptyGameRoot), LaunchMode.Dx11);

        Assert.True(result.IsFailure);
        Assert.False(startedAnyProcess);
    }

    [Fact]
    public async Task LaunchGameAsyncRetriesWithUseShellExecuteOnUacError740()
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        string scumExe = temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");

        var attempts = new List<ProcessStartInfo>();
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(steamExePath: null, uriRegistered: false, isRunning: () => true),
            psi =>
            {
                attempts.Add(psi);
                if (attempts.Count == 1)
                {
                    throw new Win32Exception(740);
                }
                return null;
            });

        var result = await service.LaunchGameAsync(GamePath.From(gameRoot), LaunchMode.Dx12);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, attempts.Count);
        Assert.False(attempts[0].UseShellExecute);
        Assert.True(attempts[1].UseShellExecute);
        Assert.Equal(scumExe, attempts[1].FileName);
        Assert.Contains("-nobattleye", attempts[1].Arguments, StringComparison.Ordinal);
        Assert.Contains("-dx12", attempts[1].Arguments, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"D:\\Steam\\steam.exe\" -- \"%1\"", @"D:\Steam\steam.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steam.exe -- %1", @"C:\Program Files (x86)\Steam\steam.exe")]
    [InlineData("d:/steam/steam.exe", @"d:\steam\steam.exe")]
    [InlineData("", null)]
    [InlineData("\"unterminated", null)]
    public void ExtractExecutableFromCommandParsesRegistryFormats(string rawCommand, string? expectedPath)
    {
        string? actual = SteamClientLocator.ExtractExecutableFromCommand(rawCommand);
        Assert.Equal(expectedPath, actual);
    }
}
