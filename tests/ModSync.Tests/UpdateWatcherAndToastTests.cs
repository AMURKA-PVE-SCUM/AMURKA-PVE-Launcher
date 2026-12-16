using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Xml.Linq;
using Amurka.Shared.Core.Formatting;
using AmurkaLauncher.Infrastructure.Abstractions;
using AmurkaLauncher.Infrastructure.Services.Notifications;
using AmurkaLauncher.Models;
using AmurkaLauncher.Presentation.ViewModels;
using AmurkaLauncher.Services;
using ModSync.Tests.TestHelpers;
using Xunit;

namespace ModSync.Tests;

public sealed class UpdateWatcherAndToastTests
{
    [Fact]
    public async Task UpdateServiceAddsCacheBustingAndNoCacheHeadersToRawRequest()
    {
        HttpRequestMessage? capturedRequest = null;
        const string launcherJson = """{"version":"3.2.5","file":"AMURKA-PVE-Launcher-Setup-3.2.5.exe","size":2048}""";

        using var handler = new FakeHandler(req =>
        {
            capturedRequest = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(launcherJson, Encoding.UTF8, "application/json")
            };
        });
        using var client = new HttpClient(handler);
        var updater = new UpdateService(client) { VersionOverride = "3.2.0" };

        UpdateInfo? info = await updater.CheckForUpdateAsync();

        Assert.NotNull(info);
        Assert.NotNull(capturedRequest);
        Assert.Contains("cb=", capturedRequest!.RequestUri!.Query, StringComparison.Ordinal);
        Assert.True(capturedRequest.Headers.CacheControl?.NoCache);
        Assert.True(capturedRequest.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public void UpdateModalTracksDismissedVersionAndSupportsForceShow()
    {
        var vm = new UpdateModalViewModel(new StubUpdateService());

        var v321 = new UpdateInfo { Version = "3.2.1", Changelog = "Fix 1" };
        bool notified = vm.SetAvailableUpdate(v321);
        Assert.True(notified);
        Assert.True(vm.IsVisible);

        vm.Dismiss();
        Assert.False(vm.IsVisible);
        Assert.True(vm.IsDismissedForVersion("3.2.1"));

        // Polling same dismissed version again does not reopen modal unsolicited
        bool secondNotify = vm.SetAvailableUpdate(v321);
        Assert.False(secondNotify);
        Assert.False(vm.IsVisible);

        // User-triggered ForceShowPendingUpdate restores visibility
        vm.ForceShowPendingUpdate();
        Assert.True(vm.IsVisible);
        Assert.False(vm.IsDismissedForVersion("3.2.1"));

        // Higher version re-alerts even if older version was dismissed
        vm.Dismiss();
        var v322 = new UpdateInfo { Version = "3.2.2", Changelog = "Fix 2" };
        Assert.True(vm.SetAvailableUpdate(v322));
        Assert.True(vm.IsVisible);
    }

    [Fact]
    public void WindowsNotificationServiceBuildsValidEscapedToastXmlWithButtons()
    {
        var service = new WindowsNotificationService(new StubTrayManager(), new StubProcessSupervisor());

        string xml = service.BuildToastXmlPayload(
            "Обновление <AMURKA> & PVE",
            "Доступно 3 мода & 1 обновление > 2 ГБ",
            "Яндекс Диск • modstorage",
            "action=sync",
            "action=sync",
            "Синхронизировать",
            "action=open",
            "Открыть");

        XDocument doc = XDocument.Parse(xml);
        Assert.Equal("toast", doc.Root?.Name.LocalName);
        Assert.Equal("action=sync", doc.Root?.Attribute("launch")?.Value);

        var texts = doc.Descendants("text").Select(t => t.Value).ToList();
        Assert.Contains("Обновление <AMURKA> & PVE", texts);
        Assert.Contains("Доступно 3 мода & 1 обновление > 2 ГБ", texts);
        Assert.Contains("Яндекс Диск • modstorage", texts);

        var actions = doc.Descendants("action").Select(a => a.Attribute("arguments")?.Value).ToList();
        Assert.Equal(["action=sync", "action=open"], actions);
    }

    [Fact]
    public void WindowsNotificationServiceUsesSilentAudioWhenRequested()
    {
        var service = new WindowsNotificationService(new StubTrayManager(), new StubProcessSupervisor());

        string xml = service.BuildToastXmlPayload(
            "Обновление модов",
            "Доступны обновления",
            "Яндекс Диск",
            "action=sync",
            "action=sync",
            "Синхронизировать",
            silentAudio: true);

        XDocument doc = XDocument.Parse(xml);
        var audio = doc.Descendants("audio").SingleOrDefault();
        Assert.NotNull(audio);
        Assert.Equal("true", audio!.Attribute("silent")?.Value);
    }

    [Fact]
    public void SoftChimeSoundServiceGeneratesValidLowVolumeWaveStream()
    {
        var soundService = new SoftChimeSoundService();
        byte[] wav = soundService.BuildSoftUpdateChimeWav();

        Assert.True(wav.Length > 44_000);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));

        int sampleRate = BitConverter.ToInt32(wav, 24);
        short bitsPerSample = BitConverter.ToInt16(wav, 34);
        Assert.Equal(44_100, sampleRate);
        Assert.Equal(16, bitsPerSample);

        int peak = 0;
        for (int i = 44; i + 1 < wav.Length; i += 2)
        {
            short sample = BitConverter.ToInt16(wav, i);
            peak = Math.Max(peak, Math.Abs((int)sample));
        }

        // Приятный тихий сигнал: слышимый, но строго ниже 20% максимальной громкости
        Assert.InRange(peak, 2_000, 6_500);
    }

    [Theory]
    [InlineData(1, "1 мод")]
    [InlineData(2, "2 мода")]
    [InlineData(4, "4 мода")]
    [InlineData(5, "5 модов")]
    [InlineData(11, "11 модов")]
    [InlineData(14, "14 модов")]
    [InlineData(21, "21 мод")]
    [InlineData(22, "22 мода")]
    [InlineData(89, "89 модов")]
    public void RussianTextFormatterPluralizesModsCorrectly(int count, string expected)
    {
        Assert.Equal(expected, RussianTextFormatter.ModsCount(count));
    }

    [Theory]
    [InlineData(1, "1 файл")]
    [InlineData(3, "3 файла")]
    [InlineData(12, "12 файлов")]
    [InlineData(25, "25 файлов")]
    public void RussianTextFormatterPluralizesFilesCorrectly(int count, string expected)
    {
        Assert.Equal(expected, RussianTextFormatter.FilesCount(count));
    }

    [Theory]
    [InlineData(1, "1 ошибка")]
    [InlineData(2, "2 ошибки")]
    [InlineData(5, "5 ошибок")]
    [InlineData(11, "11 ошибок")]
    public void RussianTextFormatterPluralizesErrorsCorrectly(int count, string expected)
    {
        Assert.Equal(expected, RussianTextFormatter.ErrorsCount(count));
    }

    [Theory]
    [InlineData(0, "0 Б")]
    [InlineData(512, "512 Б")]
    [InlineData(1536, "1,5 КБ")]
    [InlineData(3242700800L, "3,02 ГБ")]
    public void RussianTextFormatterFormatsBytesWithRussianUnits(long bytes, string expected)
    {
        string formatted = RussianTextFormatter.FormatBytes(bytes);
        Assert.Equal(expected.Replace(',', '.'), formatted.Replace(',', '.'));
    }

    private sealed class StubUpdateService : IUpdateService
    {
        public string CurrentVersion => "3.2.0";
        public Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default) => Task.FromResult<UpdateInfo?>(null);
        public Task<string> DownloadUpdateAsync(UpdateInfo update, Action<int, long, long> onProgress, CancellationToken ct = default) => Task.FromResult(string.Empty);
        public void InstallUpdate(string installerPath) { }
    }

    private sealed class StubTrayManager : ITrayManagerService
    {
        public void Initialize(Window ownerWindow, Action restoreCallback, Action exitCallback) { }
        public void ShowBalloonNotification(string title, string text) { }
        public void MinimizeToTray(bool showBalloon = true) { }
        public void RestoreFromTray() { }
        public void Dispose() { }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class StubProcessSupervisor : IProcessSupervisor
    {
        public bool IsGameRunning() => false;
        public void KillGameProcesses() { }
        public Task<bool> WaitForGameExitAsync(CancellationToken ct = default) => Task.FromResult(true);
    }
}
