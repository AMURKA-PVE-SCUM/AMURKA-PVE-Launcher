using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using AmurkaLauncher.Core.Domain.Results;
using AmurkaLauncher.Core.Domain.ValueObjects;
using AmurkaLauncher.Infrastructure.Abstractions;
using AmurkaLauncher.Models;
using AmurkaLauncher.Presentation.ViewModels;
using AmurkaLauncher.Services;
using ModSync.Tests.TestHelpers;
using Xunit;

namespace ModSync.Tests;

public sealed class ModStorageAndDeployTests
{
    [Fact]
    public async Task DownloadToStorageAndMoveToModsThenRecallOnExitWorksEndToEnd()
    {
        using var temp = new TempTestDir();
        ModStoragePath storagePath = ModStoragePath.From(temp.CreateSubFolder("modstorage"));
        ModsPath modsPath = ModsPath.From(temp.CreateSubFolder("~mods"));

        byte[] payload = Encoding.UTF8.GetBytes("AMURKA-MODSTORAGE-PAK-PAYLOAD-V2");
        string sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var catalog = new List<ModItem>
        {
            new()
            {
                Name = "AmurkaCore.pak",
                DownloadUrl = "https://downloader.disk.yandex.ru/fake/AmurkaCore.pak",
                Size = payload.Length,
                Sha = sha256,
                Category = "Core"
            }
        };

        using var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });
        using var client = new HttpClient(handler);
        using var svc = new ModManagerService(client);

        var reports = new List<SyncProgressReport>();
        var progress = new SyncProgressCollector(reports);

        // 1. Скачивание в modstorage не трогает ~mods
        var downloadRes = await svc.DownloadToStorageAsync(catalog, storagePath, progress);
        Assert.True(downloadRes.IsSuccess);
        Assert.Equal((1, 0), downloadRes.Value);
        Assert.True(catalog[0].IsInStorage);
        Assert.True(File.Exists(Path.Combine(storagePath.Value, "AmurkaCore.pak")));
        Assert.False(File.Exists(Path.Combine(modsPath.Value, "AmurkaCore.pak")));

        // 2. При запуске игры моды перемещаются в ~mods
        var moveRes = await svc.MoveStorageToModsAsync(catalog, storagePath, modsPath, progress);
        Assert.True(moveRes.IsSuccess);
        Assert.Equal((1, 0, 0), moveRes.Value);
        Assert.True(catalog[0].IsInstalled);
        Assert.False(catalog[0].IsInStorage);
        Assert.True(File.Exists(Path.Combine(modsPath.Value, "AmurkaCore.pak")));
        Assert.False(File.Exists(Path.Combine(storagePath.Value, "AmurkaCore.pak")));
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(modsPath.Value, "AmurkaCore.pak")));

        // 3. При выходе из игры моды возвращаются в modstorage и убираются из ~mods
        var recallRes = await svc.RecallModsToStorageAsync(catalog, storagePath, modsPath, progress);
        Assert.True(recallRes.IsSuccess);
        Assert.Equal((1, 0), recallRes.Value);
        Assert.False(catalog[0].IsInstalled);
        Assert.True(catalog[0].IsInStorage);
        Assert.False(File.Exists(Path.Combine(modsPath.Value, "AmurkaCore.pak")));
        Assert.False(File.Exists(Path.Combine(modsPath.Value, ".amurka-installed.json")));
        Assert.True(File.Exists(Path.Combine(storagePath.Value, "AmurkaCore.pak")));
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(storagePath.Value, "AmurkaCore.pak")));
    }

    [Fact]
    public async Task MoveStorageToModsRemovesObsoleteModsAndReplacesCorruptedFile()
    {
        using var temp = new TempTestDir();
        ModStoragePath storagePath = ModStoragePath.From(temp.CreateSubFolder("modstorage"));
        ModsPath modsPath = ModsPath.From(temp.CreateSubFolder("~mods"));

        byte[] validBytes = Encoding.UTF8.GetBytes("VALID-SERVER-MOD-BYTES-123456");
        string sha256 = Convert.ToHexString(SHA256.HashData(validBytes)).ToLowerInvariant();
        await File.WriteAllBytesAsync(Path.Combine(storagePath.Value, "ModA.pak"), validBytes);

        // Corrupt target ModA.pak + obsolete OldMod.pak inside ~mods
        byte[] corruptBytes = Encoding.UTF8.GetBytes("XXXXX-SERVER-MOD-BYTES-123456");
        await File.WriteAllBytesAsync(Path.Combine(modsPath.Value, "ModA.pak"), corruptBytes);
        await File.WriteAllBytesAsync(Path.Combine(modsPath.Value, "OldMod.pak"), Encoding.UTF8.GetBytes("old"));

        var catalog = new List<ModItem>
        {
            new()
            {
                Name = "ModA.pak",
                DownloadUrl = "https://example.invalid/ModA.pak",
                Size = validBytes.Length,
                Sha = sha256
            }
        };

        using var svc = new ModManagerService();
        var progress = new SyncProgressCollector([]);

        var result = await svc.MoveStorageToModsAsync(catalog, storagePath, modsPath, progress);
        Assert.True(result.IsSuccess);
        Assert.Equal((1, 0, 1), result.Value);
        Assert.False(File.Exists(Path.Combine(modsPath.Value, "OldMod.pak")));
        Assert.False(File.Exists(Path.Combine(storagePath.Value, "ModA.pak")));
        Assert.Equal(validBytes, await File.ReadAllBytesAsync(Path.Combine(modsPath.Value, "ModA.pak")));
    }

    [Fact]
    public async Task RecallModsToStorageDeletesDuplicatesWhenAlreadyStored()
    {
        using var temp = new TempTestDir();
        ModStoragePath storagePath = ModStoragePath.From(temp.CreateSubFolder("modstorage"));
        ModsPath modsPath = ModsPath.From(temp.CreateSubFolder("~mods"));

        byte[] modBytes = Encoding.UTF8.GetBytes("PERSISTENT-STORAGE-MOD");
        string sha256 = Convert.ToHexString(SHA256.HashData(modBytes)).ToLowerInvariant();
        await File.WriteAllBytesAsync(Path.Combine(storagePath.Value, "Persist.pak"), modBytes);
        await File.WriteAllBytesAsync(Path.Combine(modsPath.Value, "Persist.pak"), modBytes);

        var catalog = new List<ModItem>
        {
            new() { Name = "Persist.pak", Size = modBytes.Length, Sha = sha256 }
        };

        using var svc = new ModManagerService();
        var recall = await svc.RecallModsToStorageAsync(catalog, storagePath, modsPath);

        Assert.True(recall.IsSuccess);
        Assert.Equal((0, 1), recall.Value);
        Assert.False(File.Exists(Path.Combine(modsPath.Value, "Persist.pak")));
        Assert.True(File.Exists(Path.Combine(storagePath.Value, "Persist.pak")));
        Assert.True(catalog[0].IsInStorage);
        Assert.False(catalog[0].IsInstalled);
    }

    [Fact]
    public async Task MigratesLegacyInstalledModsWithoutReDownloadingEvenFromSubfolders()
    {
        using var temp = new TempTestDir();
        ModStoragePath storagePath = ModStoragePath.From(temp.CreateSubFolder("modstorage"));
        ModsPath modsPath = ModsPath.From(temp.CreateSubFolder("~mods"));

        byte[] coreBytes = Encoding.UTF8.GetBytes("LEGACY-CORE-MOD-OK");
        string coreSha = Convert.ToHexString(SHA256.HashData(coreBytes)).ToLowerInvariant();
        await File.WriteAllBytesAsync(Path.Combine(modsPath.Value, "AmurkaCore.pak"), coreBytes);

        byte[] optBytes = Encoding.UTF8.GetBytes("LEGACY-SUBFOLDER-MOD-OK");
        string optSha = Convert.ToHexString(SHA256.HashData(optBytes)).ToLowerInvariant();
        string subDir = Directory.CreateDirectory(Path.Combine(modsPath.Value, "Weapons")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(subDir, "OptionalPack.pak"), optBytes);

        // Stale v1 of UpdatedMod.pak (size/hash differs from catalog v2) + obsolete OldWeapon.pak recorded in state
        await File.WriteAllBytesAsync(Path.Combine(modsPath.Value, "UpdatedMod.pak"), Encoding.UTF8.GetBytes("OLD-V1"));
        await File.WriteAllBytesAsync(Path.Combine(modsPath.Value, "OldWeapon.pak"), Encoding.UTF8.GetBytes("OBSOLETE"));

        byte[] updatedV2Bytes = Encoding.UTF8.GetBytes("NEW-V2-PAYLOAD-BYTES");
        string updatedV2Sha = Convert.ToHexString(SHA256.HashData(updatedV2Bytes)).ToLowerInvariant();

        var catalog = new List<ModItem>
        {
            new() { Name = "AmurkaCore.pak", Size = coreBytes.Length, Sha = coreSha },
            new() { Name = "OptionalPack.pak", Size = optBytes.Length, Sha = optSha },
            new() { Name = "UpdatedMod.pak", Size = updatedV2Bytes.Length, Sha = updatedV2Sha }
        };

        using var svc = new ModManagerService();
        ((AmurkaLauncher.Infrastructure.Abstractions.IInstalledStateRepository)svc).WriteState(
            modsPath,
            new Dictionary<string, ManagedMod>
            {
                ["OldWeapon.pak"] = ManagedMod.Create("OldWeapon.pak", string.Empty, "0000", 8, DateTime.UtcNow)
            });

        Assert.True(svc.HasModsToMigrateFromGame(catalog, modsPath));

        var recall = await svc.RecallModsToStorageAsync(catalog, storagePath, modsPath);

        Assert.True(recall.IsSuccess);
        Assert.Equal((2, 2), recall.Value);
        Assert.False(svc.HasModsToMigrateFromGame(catalog, modsPath));
        Assert.True(File.Exists(Path.Combine(storagePath.Value, "AmurkaCore.pak")));
        Assert.True(File.Exists(Path.Combine(storagePath.Value, "OptionalPack.pak")));
        Assert.False(File.Exists(Path.Combine(storagePath.Value, "UpdatedMod.pak")));
        Assert.False(File.Exists(Path.Combine(modsPath.Value, "AmurkaCore.pak")));
        Assert.False(File.Exists(Path.Combine(modsPath.Value, "OldWeapon.pak")));
        Assert.False(File.Exists(Path.Combine(modsPath.Value, ".amurka-installed.json")));
        Assert.False(Directory.Exists(subDir));
        Assert.True(Directory.Exists(modsPath.Value));
        Assert.True(catalog[0].IsInStorage);
        Assert.True(catalog[1].IsInStorage);
        Assert.False(catalog[2].IsInStorage);
    }

    [Fact]
    public void ResolveDefaultForLauncherUsesLocalAppBaseDirectory()
    {
        ModStoragePath path = ModStoragePath.ResolveDefaultForLauncher();
        Assert.False(path.IsEmpty);

        string expectedLocal = Path.TrimEndingDirectorySeparator(Path.Combine(AppContext.BaseDirectory, "modstorage"));
        Assert.Equal(expectedLocal, Path.TrimEndingDirectorySeparator(path.Value), ignoreCase: true);
    }

    [Fact]
    public void ComputeCatalogFingerprintDetectsAdditionsRemovalsAndShaUpdates()
    {
        var a = new ModItem { Name = "Mod1.pak", Size = 100, Sha = "aaa" };
        var b = new ModItem { Name = "Mod2.pak", Size = 200, Sha = "bbb" };

        string fp1 = ModManagerService.ComputeCatalogFingerprint([a, b]);
        string fpReordered = ModManagerService.ComputeCatalogFingerprint([b, a]);
        Assert.Equal(fp1, fpReordered);

        var bUpdated = new ModItem { Name = "Mod2.pak", Size = 200, Sha = "ccc" };
        string fpUpdated = ModManagerService.ComputeCatalogFingerprint([a, bUpdated]);
        Assert.NotEqual(fp1, fpUpdated);

        string fpRemoved = ModManagerService.ComputeCatalogFingerprint([a]);
        Assert.NotEqual(fp1, fpRemoved);
    }

    [Fact]
    public async Task DeleteAllModsAsyncRemovesOnlyFromModStorageAndLeavesGameModsFolderUntouched()
    {
        using var temp = new TempTestDir();
        ModStoragePath storagePath = ModStoragePath.From(temp.CreateSubFolder("modstorage"));
        ModsPath modsPath = ModsPath.From(temp.CreateSubFolder("~mods"));

        string storageModDir = Path.Combine(storagePath.Value, "Packs");
        Directory.CreateDirectory(storageModDir);
        string storageModFile = Path.Combine(storageModDir, "AmurkaCore.pak");
        string storagePartFile = Path.Combine(storagePath.Value, "Partial.pak.part");
        byte[] modBytes = "AMURKA-STORAGE-PAK"u8.ToArray();
        await File.WriteAllBytesAsync(storageModFile, modBytes);
        await File.WriteAllBytesAsync(storagePartFile, "part"u8.ToArray());

        string customGameMod = Path.Combine(modsPath.Value, "PlayerCustomMod.pak");
        await File.WriteAllBytesAsync(customGameMod, "CUSTOM"u8.ToArray());

        var catalog = new List<ModItem>
        {
            new()
            {
                Name = "Packs/AmurkaCore.pak",
                Size = modBytes.Length,
                Sha = Convert.ToHexString(SHA256.HashData(modBytes)).ToLowerInvariant(),
                Category = "Core"
            }
        };

        using var svc = new ModManagerService();
        var vm = new ModSyncViewModel(
            svc,
            new StaticCatalogRepository(catalog),
            new IdleProcessSupervisor());

        string? capturedConfirmMessage = null;
        vm.ConfirmationRequested += (msg, _) =>
        {
            capturedConfirmMessage = msg;
            return true;
        };

        Assert.True(await vm.LoadCatalogAsync(modsPath, storagePath));
        Assert.Equal(1, vm.StorageCount);

        await vm.DeleteAllModsAsync(modsPath, storagePath);

        Assert.NotNull(capturedConfirmMessage);
        Assert.Contains("из хранилища модов", capturedConfirmMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(storageModFile));
        Assert.False(File.Exists(storagePartFile));
        Assert.False(Directory.Exists(storageModDir));
        Assert.True(Directory.Exists(storagePath.Value));
        Assert.True(File.Exists(customGameMod));
        Assert.Equal(0, vm.StorageCount);
    }

    [Fact]
    public async Task RecallModsToStorageWithEmptyCatalogPreservesInstalledModsOffline()
    {
        using var temp = new TempTestDir();
        ModStoragePath storagePath = ModStoragePath.From(temp.CreateSubFolder("modstorage"));
        ModsPath modsPath = ModsPath.From(temp.CreateSubFolder("~mods"));

        byte[] pakBytes = "OFFLINE-RECALL-PAK-CONTENT"u8.ToArray();
        string sha = Convert.ToHexString(SHA256.HashData(pakBytes)).ToLowerInvariant();
        string inModsDir = Path.Combine(modsPath.Value, "Packs");
        Directory.CreateDirectory(inModsDir);
        string modFile = Path.Combine(inModsDir, "OfflineRecover.pak");
        await File.WriteAllBytesAsync(modFile, pakBytes);

        // Записываем состояние установленного мода так, как будто игра закрылась при недоступном каталоге
        using var svc = new ModManagerService();
        var item = new ModItem { Name = "Packs/OfflineRecover.pak", Category = "Core", Size = pakBytes.Length, Sha = sha, IsInstalled = true };
        ((IInstalledStateRepository)svc).RecordVerifiedMods([item], modsPath);

        var recall = await svc.RecallModsToStorageAsync([], storagePath, modsPath);

        Assert.True(recall.IsSuccess);
        Assert.Equal((1, 0), recall.Value);
        Assert.False(File.Exists(modFile));
        Assert.False(Directory.Exists(inModsDir));
        Assert.True(File.Exists(Path.Combine(storagePath.Value, "Packs", "OfflineRecover.pak")));
    }

    [Fact]
    public async Task ActivateModsForGameRollsBackAlreadyMovedModsIfActivationFailsMidWay()
    {
        using var temp = new TempTestDir();
        ModStoragePath storagePath = ModStoragePath.From(temp.CreateSubFolder("modstorage"));
        ModsPath modsPath = ModsPath.From(temp.CreateSubFolder("~mods"));

        byte[] goodBytes = "GOOD-MOD-PAYLOAD"u8.ToArray();
        string goodSha = Convert.ToHexString(SHA256.HashData(goodBytes)).ToLowerInvariant();
        await File.WriteAllBytesAsync(Path.Combine(storagePath.Value, "FirstMod.pak"), goodBytes);

        var catalog = new List<ModItem>
        {
            new() { Name = "FirstMod.pak", Category = "Core", Size = goodBytes.Length, Sha = goodSha },
            new() { Name = "MissingSecondMod.pak", Category = "Core", Size = 128, Sha = new string('a', 64) }
        };

        using var svc = new ModManagerService();
        var vm = new ModSyncViewModel(svc, new StaticCatalogRepository(catalog), new IdleProcessSupervisor());
        Assert.True(await vm.LoadCatalogAsync(modsPath, storagePath));

        bool activated = await vm.ActivateModsForGameAsync(modsPath, storagePath);

        Assert.False(activated);
        Assert.True(File.Exists(Path.Combine(storagePath.Value, "FirstMod.pak")));
        Assert.False(File.Exists(Path.Combine(modsPath.Value, "FirstMod.pak")));
        Assert.Equal(1, vm.StorageCount);
        Assert.Equal(0, vm.InstalledCount);
    }

    private sealed class StaticCatalogRepository(List<ModItem> items) : IModCatalogRepository
    {
        public List<ModCategory> GetDefaultCategories() => [];
        public Task<List<ModItem>> FetchAvailableModsAsync(IEnumerable<ModCategory>? categories = null, CancellationToken ct = default)
            => Task.FromResult(items);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class IdleProcessSupervisor : IProcessSupervisor
    {
        public bool IsGameRunning() => false;
        public void KillGameProcesses() { }
        public Task<bool> WaitForGameExitAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class SyncProgressCollector(List<SyncProgressReport> sink) : IProgress<SyncProgressReport>
    {
        public void Report(SyncProgressReport value) => sink.Add(value);
    }
}
