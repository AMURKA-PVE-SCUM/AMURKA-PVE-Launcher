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
    private sealed class StubSteamLocator(string? steamExePath, bool uriRegistered) : ISteamClientLocator
    {
        public string? FindSteamExecutable(GamePath? gamePath = null) => steamExePath;
        public bool IsSteamUriRegistered() => uriRegistered;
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
    public void LaunchGameStartsSteamExeWithAppId513710AndExpectedArgs(LaunchMode mode, string? expectedModeFlag)
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");
        string fakeSteamExe = temp.CreateFile(@"Steam\steam.exe", "MZ");

        ProcessStartInfo? captured = null;
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(fakeSteamExe, uriRegistered: true),
            psi =>
            {
                captured = psi;
                return null;
            });

        var result = service.LaunchGame(GamePath.From(gameRoot), mode);

        Assert.True(result.IsSuccess);
        Assert.NotNull(captured);
        Assert.Equal(fakeSteamExe, captured.FileName);
        Assert.Equal(Path.GetDirectoryName(fakeSteamExe), captured.WorkingDirectory);
        Assert.False(captured.UseShellExecute);
        Assert.Equal("-applaunch", captured.ArgumentList[0]);
        Assert.Equal(AppConstants.ScumSteamAppId, captured.ArgumentList[1]);
        Assert.Contains("-nobattleye", captured.ArgumentList);
        Assert.Contains("-skipfilestreamingchecks", captured.ArgumentList);
        Assert.Contains("-nohmd", captured.ArgumentList);
        Assert.Contains("-nosplash", captured.ArgumentList);
        Assert.Contains("-fileopenlog", captured.ArgumentList);

        if (expectedModeFlag != null)
        {
            Assert.Contains(expectedModeFlag, captured.ArgumentList);
        }
    }

    [Fact]
    public void LaunchGameFallsBackToSteamProtocolUriWhenSteamExeMissingButUriRegistered()
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");

        ProcessStartInfo? captured = null;
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(steamExePath: null, uriRegistered: true),
            psi =>
            {
                captured = psi;
                return null;
            });

        var result = service.LaunchGame(GamePath.From(gameRoot), LaunchMode.Dx12);

        Assert.True(result.IsSuccess);
        Assert.NotNull(captured);
        Assert.True(captured.UseShellExecute);
        Assert.StartsWith("steam://run/513710//", captured.FileName, StringComparison.Ordinal);
        Assert.Contains("-nobattleye", captured.FileName, StringComparison.Ordinal);
        Assert.Contains("-dx12", captured.FileName, StringComparison.Ordinal);
    }

    [Fact]
    public void LaunchGameFailsAndNeverLaunchesScumExeDirectlyWhenSteamNotFound()
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");

        bool startedAnyProcess = false;
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(steamExePath: null, uriRegistered: false),
            _ =>
            {
                startedAnyProcess = true;
                return null;
            });

        var result = service.LaunchGame(GamePath.From(gameRoot), LaunchMode.Dx11);

        Assert.True(result.IsFailure);
        Assert.False(startedAnyProcess);
        Assert.Contains("Steam", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LaunchGameFailsWhenScumExecutableIsMissing()
    {
        using var temp = new TempTestDir();
        string emptyGameRoot = temp.CreateSubFolder("EmptySCUM");
        string fakeSteamExe = temp.CreateFile(@"Steam\steam.exe", "MZ");

        bool startedAnyProcess = false;
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(fakeSteamExe, uriRegistered: true),
            _ =>
            {
                startedAnyProcess = true;
                return null;
            });

        var result = service.LaunchGame(GamePath.From(emptyGameRoot), LaunchMode.Dx11);

        Assert.True(result.IsFailure);
        Assert.False(startedAnyProcess);
    }

    [Fact]
    public void LaunchGameRetriesWithUseShellExecuteOnUacElevationRequiredError()
    {
        using var temp = new TempTestDir();
        string gameRoot = temp.CreateSubFolder("SCUM");
        temp.CreateFile(@"SCUM\SCUM\Binaries\Win64\SCUM.exe", "MZ");
        string fakeSteamExe = temp.CreateFile(@"Steam\steam.exe", "MZ");

        var attempts = new List<ProcessStartInfo>();
        var service = new GameLauncherService(
            CreateDefaultStrategies(),
            new StubSteamLocator(fakeSteamExe, uriRegistered: false),
            psi =>
            {
                attempts.Add(psi);
                if (attempts.Count == 1)
                {
                    throw new Win32Exception(740);
                }
                return null;
            });

        var result = service.LaunchGame(GamePath.From(gameRoot), LaunchMode.Vulkan);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, attempts.Count);
        Assert.False(attempts[0].UseShellExecute);
        Assert.True(attempts[1].UseShellExecute);
        Assert.Equal(fakeSteamExe, attempts[1].FileName);
        Assert.Contains("-applaunch 513710", attempts[1].Arguments, StringComparison.Ordinal);
        Assert.Contains("-vulkan", attempts[1].Arguments, StringComparison.Ordinal);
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
