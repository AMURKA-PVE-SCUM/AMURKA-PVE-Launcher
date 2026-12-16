using Amurka.Shared.Core.Domain.Results;
using AmurkaLauncher.Core.Domain.Results;
using AmurkaLauncher.Core.Domain.ValueObjects;
using AmurkaLauncher.Models;

namespace AmurkaLauncher.Infrastructure.Abstractions;

public interface IModSyncEngine
{
    Task RefreshInstalledStateAsync(IEnumerable<ModItem> mods, ModsPath modsPath, CancellationToken ct = default);
    Task RefreshStorageStateAsync(IEnumerable<ModItem> mods, ModStoragePath storagePath, CancellationToken ct = default);
    Task<(bool isSynced, List<ModItem> missingOrCorrupt, List<string> obsoleteFiles)> CheckSynchronizationAsync(
        List<ModItem> catalog,
        ModsPath modsPath,
        CancellationToken ct = default);
    Task<(bool isSynced, List<ModItem> missingOrCorrupt, List<string> obsoleteFiles)> CheckStorageSynchronizationAsync(
        List<ModItem> catalog,
        ModStoragePath storagePath,
        CancellationToken ct = default);
    Task<Result<(int success, int errors)>> DownloadAllModsAsync(
        List<ModItem> mods,
        ModsPath modsPath,
        IProgress<SyncProgressReport> progress,
        CancellationToken ct = default);
    Task<Result<(int success, int errors)>> DownloadToStorageAsync(
        List<ModItem> mods,
        ModStoragePath storagePath,
        IProgress<SyncProgressReport> progress,
        CancellationToken ct = default);
    Task<Result<(int moved, int skipped, int removed)>> MoveStorageToModsAsync(
        List<ModItem> catalog,
        ModStoragePath storagePath,
        ModsPath modsPath,
        IProgress<SyncProgressReport> progress,
        CancellationToken ct = default);
    Task<Result<(int movedBack, int cleaned)>> RecallModsToStorageAsync(
        List<ModItem> catalog,
        ModStoragePath storagePath,
        ModsPath modsPath,
        IProgress<SyncProgressReport>? progress = null,
        CancellationToken ct = default);
    bool HasModsToMigrateFromGame(List<ModItem> catalog, ModsPath modsPath);
    List<string> FindUntrackedOrObsoleteFiles(List<ModItem> catalog, ModsPath modsPath);
    List<string> FindUntrackedOrObsoleteStorageFiles(List<ModItem> catalog, ModStoragePath storagePath);
    Task<int> RemoveObsoleteAndUntrackedModsAsync(List<ModItem> catalog, ModsPath modsPath, CancellationToken ct = default);
    Task<int> RemoveObsoleteFromStorageAsync(List<ModItem> catalog, ModStoragePath storagePath, CancellationToken ct = default);
    Task<List<ManagedMod>> FindObsoleteModsAsync(List<ModItem> catalog, ModsPath modsPath, CancellationToken ct = default);
    int DeleteAllMods(ModsPath modsPath);
    int DeleteAllStorageMods(ModStoragePath storagePath);
}
