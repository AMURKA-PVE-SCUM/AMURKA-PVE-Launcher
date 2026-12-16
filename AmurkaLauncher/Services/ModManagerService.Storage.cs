using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amurka.Shared.Core.Domain.Results;
using Amurka.Shared.IO;
using AmurkaLauncher.Core.Domain.Results;
using AmurkaLauncher.Core.Domain.ValueObjects;
using AmurkaLauncher.Core.Serialization;
using AmurkaLauncher.Models;
using Microsoft.Extensions.Logging;

namespace AmurkaLauncher.Services;

public sealed partial class ModManagerService
{
    public const string StorageStateFile = ".amurka-storage.json";

    public static string ComputeCatalogFingerprint(IEnumerable<ModItem> mods)
    {
        var entries = mods
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => $"{m.Name.Trim().ToLowerInvariant()}|{m.Size}|{m.Sha.Trim().ToLowerInvariant()}");

        string payload = string.Join('\n', entries);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task RefreshStorageStateAsync(
        IEnumerable<ModItem> mods,
        ModStoragePath storagePath,
        CancellationToken ct = default)
    {
        ValidateStoragePath(storagePath.Value);
        var modList = mods.ToList();

        if (!Directory.Exists(storagePath.Value))
        {
            foreach (var mod in modList)
            {
                mod.IsInStorage = false;
            }
            return;
        }

        var state = ReadStateCore(storagePath.Value, StorageStateFile);
        bool stateDirty = false;
        var activeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in modList)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(mod.Name))
            {
                mod.IsInStorage = false;
                continue;
            }

            activeNames.Add(mod.Name);
            string? filePath = PathSecurityGuard.ResolveSafeChildPath(storagePath.Value, mod.Name);
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                mod.IsInStorage = false;
                if (state.Remove(mod.Name)) stateDirty = true;
                continue;
            }

            var fi = new FileInfo(filePath);
            if (fi.Length != mod.Size)
            {
                mod.IsInStorage = false;
                if (state.Remove(mod.Name)) stateDirty = true;
                continue;
            }

            if (state.TryGetValue(mod.Name, out var managed) &&
                managed.MatchesSignature(fi.Length, fi.LastWriteTimeUtc.Ticks) &&
                (string.IsNullOrWhiteSpace(mod.Sha) || managed.MatchesHash(mod.Sha)))
            {
                mod.IsInStorage = true;
                continue;
            }

            bool hashValid = string.IsNullOrWhiteSpace(mod.Sha) ||
                             await VerifyFileHashMatchesAsync(filePath, mod.Sha, ct);

            mod.IsInStorage = hashValid;
            if (hashValid)
            {
                state[mod.Name] = ManagedMod.Create(mod.Name, mod.Category, mod.Sha, fi.Length, fi.LastWriteTimeUtc);
                stateDirty = true;
            }
            else if (state.Remove(mod.Name))
            {
                stateDirty = true;
            }
        }

        foreach (string trackedKey in state.Keys.Where(k => !activeNames.Contains(k)).ToList())
        {
            string? trackedPath = PathSecurityGuard.ResolveSafeChildPath(storagePath.Value, trackedKey);
            if (string.IsNullOrWhiteSpace(trackedPath) || !File.Exists(trackedPath))
            {
                state.Remove(trackedKey);
                stateDirty = true;
            }
        }

        if (stateDirty)
        {
            WriteStateCore(storagePath.Value, state, StorageStateFile);
        }
    }

    public async Task<(bool isSynced, List<ModItem> missingOrCorrupt, List<string> obsoleteFiles)> CheckStorageSynchronizationAsync(
        List<ModItem> catalog,
        ModStoragePath storagePath,
        CancellationToken ct = default)
    {
        await RefreshStorageStateAsync(catalog, storagePath, ct);
        var missingOrCorrupt = catalog.Where(m => !m.IsInStorage).ToList();
        var obsoleteFiles = FindUntrackedOrObsoleteStorageFiles(catalog, storagePath);
        bool isSynced = missingOrCorrupt.Count == 0 && obsoleteFiles.Count == 0;
        return (isSynced, missingOrCorrupt, obsoleteFiles);
    }

    public async Task<Result<(int success, int errors)>> DownloadToStorageAsync(
        List<ModItem> mods,
        ModStoragePath storagePath,
        IProgress<SyncProgressReport> progress,
        CancellationToken ct = default)
    {
        try
        {
            ValidateStoragePath(storagePath.Value);
            Directory.CreateDirectory(storagePath.Value);

            await _syncLock.WaitAsync(ct);
            try
            {
                await RefreshStorageStateAsync(mods, storagePath, ct);
                var toDownload = mods.Where(m => !m.IsInStorage).ToList();

                if (toDownload.Count == 0)
                {
                    progress.Report(new SyncProgressReport(100, string.Empty, 0, 0, "Хранилище модов актуально."));
                    return Result<(int success, int errors)>.Success((0, 0));
                }

                long totalBytes = toDownload.Sum(m => Math.Max(0, m.Size));
                long completedBytesBeforeCurrent = 0;
                int successCount = 0;
                int errorCount = 0;
                var state = ReadStateCore(storagePath.Value, StorageStateFile);

                for (int i = 0; i < toDownload.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    ModItem mod = toDownload[i];

                    string? finalPath = PathSecurityGuard.ResolveSafeChildPath(storagePath.Value, mod.Name);
                    if (string.IsNullOrWhiteSpace(finalPath))
                    {
                        errorCount++;
                        continue;
                    }

                    string? parentDir = Path.GetDirectoryName(finalPath);
                    if (!string.IsNullOrWhiteSpace(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    string tempPartPath = finalPath + ".part";
                    int indexDisplay = i + 1;

                    try
                    {
                        progress.Report(new SyncProgressReport(
                            totalBytes > 0 ? (int)Math.Clamp(completedBytesBeforeCurrent * 100 / totalBytes, 0, 99) : 0,
                            mod.Name,
                            completedBytesBeforeCurrent,
                            totalBytes,
                            $"Загрузка в хранилище ({indexDisplay}/{toDownload.Count}): {mod.Name}"));

                        await ExecuteDownloadWithRetriesAsync(mod, tempPartPath, written =>
                        {
                            long combined = completedBytesBeforeCurrent + written;
                            int pct = totalBytes > 0 ? (int)Math.Clamp(combined * 100 / totalBytes, 0, 99) : 0;
                            progress.Report(new SyncProgressReport(
                                pct,
                                mod.Name,
                                combined,
                                totalBytes,
                                $"Загрузка в хранилище ({indexDisplay}/{toDownload.Count}): {mod.Name}"));
                        }, ct);

                        var partInfo = new FileInfo(tempPartPath);
                        if (mod.Size > 0 && partInfo.Length != mod.Size)
                        {
                            throw new IOException($"Размер файла '{mod.Name}' не совпадает: ожидалось {mod.Size}, получено {partInfo.Length}.");
                        }

                        if (!string.IsNullOrWhiteSpace(mod.Sha) &&
                            !await VerifyFileHashMatchesAsync(tempPartPath, mod.Sha, ct))
                        {
                            throw new InvalidDataException($"Контрольная сумма файла '{mod.Name}' не прошла проверку.");
                        }

                        File.Move(tempPartPath, finalPath, overwrite: true);
                        var finalInfo = new FileInfo(finalPath);
                        mod.IsInStorage = true;
                        state[mod.Name] = ManagedMod.Create(mod.Name, mod.Category, mod.Sha, finalInfo.Length, finalInfo.LastWriteTimeUtc);
                        WriteStateCore(storagePath.Value, state, StorageStateFile);

                        completedBytesBeforeCurrent += Math.Max(0, mod.Size);
                        successCount++;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Ошибка загрузки '{ModName}' в modstorage.", mod.Name);
                        try { if (File.Exists(tempPartPath)) File.Delete(tempPartPath); } catch { }
                        errorCount++;
                    }
                }

                progress.Report(new SyncProgressReport(
                    100,
                    string.Empty,
                    totalBytes,
                    totalBytes,
                    errorCount == 0
                        ? $"Загружено в modstorage: {successCount} мод(ов)."
                        : $"Загружено: {successCount}, ошибок: {errorCount}."));

                return Result<(int success, int errors)>.Success((successCount, errorCount));
            }
            finally
            {
                _syncLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return Result<(int success, int errors)>.Failure("Загрузка в хранилище отменена.");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Сбой DownloadToStorageAsync.");
            return Result<(int success, int errors)>.Failure(ex.Message);
        }
    }

    public async Task<Result<(int moved, int skipped, int removed)>> MoveStorageToModsAsync(
        List<ModItem> catalog,
        ModStoragePath storagePath,
        ModsPath modsPath,
        IProgress<SyncProgressReport> progress,
        CancellationToken ct = default)
    {
        try
        {
            ValidateStoragePath(storagePath.Value);
            ValidateModsPath(modsPath.Value);

            Directory.CreateDirectory(storagePath.Value);
            Directory.CreateDirectory(modsPath.Value);

            await _syncLock.WaitAsync(ct);
            try
            {
                int removed = RemoveUntrackedFilesUnlocked(catalog, modsPath.Value, StateFile);

                var installedState = ReadStateCore(modsPath.Value, StateFile);
                var storageState = ReadStateCore(storagePath.Value, StorageStateFile);
                var storageByFileName = Directory.Exists(storagePath.Value)
                    ? Directory.EnumerateFiles(storagePath.Value, "*", SearchOption.AllDirectories)
                        .Where(f => PathSecurityGuard.HasModExtension(Path.GetFileName(f)))
                        .GroupBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                var toMove = new List<(ModItem Mod, string SrcPath, string DestPath)>();
                int skipped = 0;

                foreach (var mod in catalog)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(mod.Name)) continue;

                    string? destPath = PathSecurityGuard.ResolveSafeChildPath(modsPath.Value, mod.Name);
                    if (string.IsNullOrWhiteSpace(destPath)) continue;

                    bool alreadyInGame = await IsFileVerifiedWithRetriesAsync(destPath, mod, installedState, ct);
                    if (alreadyInGame)
                    {
                        mod.IsInstalled = true;
                        skipped++;
                    }
                    else
                    {
                        string? srcPath = PathSecurityGuard.ResolveSafeChildPath(storagePath.Value, mod.Name);
                        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
                        {
                            string leafName = Path.GetFileName(mod.Name);
                            if (!storageByFileName.TryGetValue(leafName, out srcPath))
                            {
                                srcPath = null;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
                        {
                            return Result<(int moved, int skipped, int removed)>.Failure(
                                $"В хранилище отсутствует мод «{mod.Name}». Нажмите «Синхронизировать» для скачивания.");
                        }

                        bool srcValid = await IsFileVerifiedWithRetriesAsync(srcPath, mod, storageState, ct);
                        if (!srcValid)
                        {
                            return Result<(int moved, int skipped, int removed)>.Failure(
                                $"В хранилище повреждён мод «{mod.Name}». Нажмите «Синхронизировать» для восстановления.");
                        }

                        mod.IsInstalled = false;
                        toMove.Add((mod, srcPath, destPath));
                    }
                }

                if (toMove.Count == 0)
                {
                    WriteStateCore(modsPath.Value, installedState, StateFile);
                    CleanupModsTempAndEmptyDirs(storagePath.Value);
                    progress.Report(new SyncProgressReport(100, string.Empty, 0, 0, "Моды готовы к запуску игры."));
                    return Result<(int moved, int skipped, int removed)>.Success((0, skipped, removed));
                }

                long totalBytesToMove = toMove.Sum(x => Math.Max(0, x.Mod.Size));
                long bytesProcessedSoFar = 0;
                int moved = 0;

                try
                {
                    for (int i = 0; i < toMove.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (mod, srcPath, destPath) = toMove[i];

                        int indexDisplay = i + 1;
                        await MoveModFileWithRetriesAsync(srcPath, destPath, mod, fileBytes =>
                        {
                            long combined = bytesProcessedSoFar + fileBytes;
                            int pct = totalBytesToMove > 0 ? (int)Math.Clamp(combined * 100 / totalBytesToMove, 0, 99) : 0;
                            progress.Report(new SyncProgressReport(
                                pct,
                                mod.Name,
                                combined,
                                totalBytesToMove,
                                $"Перемещение в ~mods ({indexDisplay}/{toMove.Count}): {mod.Name}"));
                        }, ct);

                        var destInfo = new FileInfo(destPath);
                        installedState[mod.Name] = ManagedMod.Create(mod.Name, mod.Category, mod.Sha, destInfo.Length, destInfo.LastWriteTimeUtc);
                        storageState.Remove(mod.Name);
                        mod.IsInstalled = true;
                        mod.IsInStorage = false;
                        bytesProcessedSoFar += Math.Max(0, mod.Size);
                        moved++;
                    }
                }
                finally
                {
                    WriteStateCore(modsPath.Value, installedState, StateFile);
                    WriteStateCore(storagePath.Value, storageState, StorageStateFile);
                    CleanupModsTempAndEmptyDirs(storagePath.Value);
                }

                progress.Report(new SyncProgressReport(
                    100,
                    string.Empty,
                    totalBytesToMove,
                    totalBytesToMove,
                    $"Перемещено в ~mods: {moved}, пропущено: {skipped}, удалено лишних: {removed}."));

                return Result<(int moved, int skipped, int removed)>.Success((moved, skipped, removed));
            }
            finally
            {
                _syncLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return Result<(int moved, int skipped, int removed)>.Failure("Перемещение модов в ~mods отменено.");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Сбой MoveStorageToModsAsync.");
            return Result<(int moved, int skipped, int removed)>.Failure(ex.Message);
        }
    }

    public bool HasModsToMigrateFromGame(List<ModItem> catalog, ModsPath modsPath)
    {
        if (modsPath.IsEmpty || !Directory.Exists(modsPath.Value))
        {
            return false;
        }

        var installedState = ReadStateCore(modsPath.Value, StateFile);
        if (installedState.Count > 0)
        {
            foreach (string key in installedState.Keys)
            {
                string? candidate = PathSecurityGuard.ResolveSafeChildPath(modsPath.Value, key);
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return true;
                }
            }
        }

        var expectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expectedLeafNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in catalog)
        {
            if (string.IsNullOrWhiteSpace(mod.Name)) continue;
            expectedNames.Add(mod.Name);
            expectedLeafNames.Add(Path.GetFileName(mod.Name));
        }

        foreach (string fullPath in Directory.EnumerateFiles(modsPath.Value, "*", SearchOption.AllDirectories))
        {
            string fileName = Path.GetFileName(fullPath);
            if (!PathSecurityGuard.HasModExtension(fileName)) continue;

            string rel = Path.GetRelativePath(modsPath.Value, fullPath).Replace('\\', '/');
            if (expectedNames.Contains(rel) || expectedLeafNames.Contains(fileName))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<Result<(int movedBack, int cleaned)>> RecallModsToStorageAsync(
        List<ModItem> catalog,
        ModStoragePath storagePath,
        ModsPath modsPath,
        IProgress<SyncProgressReport>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            if (storagePath.IsEmpty || modsPath.IsEmpty || !Directory.Exists(modsPath.Value))
            {
                return Result<(int movedBack, int cleaned)>.Success((0, 0));
            }

            ValidateStoragePath(storagePath.Value);
            ValidateModsPath(modsPath.Value);
            Directory.CreateDirectory(storagePath.Value);

            await _syncLock.WaitAsync(ct);
            try
            {
                var installedState = ReadStateCore(modsPath.Value, StateFile);
                var storageState = ReadStateCore(storagePath.Value, StorageStateFile);
                var catalogByName = catalog
                    .Where(m => !string.IsNullOrWhiteSpace(m.Name))
                    .ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);

                var filesByFileName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string file in Directory.EnumerateFiles(modsPath.Value, "*", SearchOption.AllDirectories))
                {
                    string fileName = Path.GetFileName(file);
                    if (PathSecurityGuard.HasModExtension(fileName) && !filesByFileName.ContainsKey(fileName))
                    {
                        filesByFileName[fileName] = file;
                    }
                }

                var candidateNames = new HashSet<string>(catalogByName.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (string key in installedState.Keys)
                {
                    candidateNames.Add(key);
                }

                var matchedSrcPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var existingToRecall = new List<(string Name, ModItem? Mod, string SrcPath)>();
                foreach (string name in candidateNames)
                {
                    string? srcPath = PathSecurityGuard.ResolveSafeChildPath(modsPath.Value, name);
                    if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
                    {
                        string leafName = Path.GetFileName(name);
                        if (!filesByFileName.TryGetValue(leafName, out srcPath))
                        {
                            srcPath = null;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(srcPath) &&
                        File.Exists(srcPath) &&
                        matchedSrcPaths.Add(srcPath))
                    {
                        catalogByName.TryGetValue(name, out var mod);
                        existingToRecall.Add((name, mod, srcPath));
                    }
                }

                long totalBytes = existingToRecall.Sum(x => x.Mod?.Size ?? new FileInfo(x.SrcPath).Length);
                long processedBytes = 0;
                int movedBack = 0;
                int cleaned = 0;
                bool hasCatalog = catalog.Count > 0;

                try
                {
                    for (int i = 0; i < existingToRecall.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (name, catalogMod, srcPath) = existingToRecall[i];
                        long srcSize = catalogMod?.Size ?? new FileInfo(srcPath).Length;

                        // При offline-возврате (catalog пустой) используем метаданные из installedState вместо удаления
                        ModItem? effectiveMod = catalogMod;
                        if (effectiveMod == null && !hasCatalog && installedState.TryGetValue(name, out var recorded))
                        {
                            effectiveMod = new ModItem
                            {
                                Name = recorded.Name,
                                Category = recorded.Category,
                                Sha = recorded.Sha,
                                Size = recorded.Size
                            };
                        }

                        if (effectiveMod == null)
                        {
                            // Устаревший управляемый мод из предыдущего запуска: удаляем из ~mods
                            await DeleteFileWithRetriesAsync(srcPath, ct);
                            installedState.Remove(name);
                            cleaned++;
                            processedBytes += srcSize;
                            continue;
                        }

                        string? destPath = PathSecurityGuard.ResolveSafeChildPath(storagePath.Value, name);
                        if (string.IsNullOrWhiteSpace(destPath))
                        {
                            continue;
                        }

                        bool alreadyInStorage = await IsFileVerifiedWithRetriesAsync(destPath, effectiveMod, storageState, ct);
                        if (alreadyInStorage)
                        {
                            await DeleteFileWithRetriesAsync(srcPath, ct);
                            installedState.Remove(name);
                            if (catalogMod != null)
                            {
                                catalogMod.IsInstalled = false;
                                catalogMod.IsInStorage = true;
                            }
                            cleaned++;
                            processedBytes += srcSize;
                            continue;
                        }

                        int indexDisplay = i + 1;
                        bool srcMatches = await IsFileVerifiedWithRetriesAsync(srcPath, effectiveMod, installedState, ct);
                        if (!srcMatches)
                        {
                            // Повреждённый/устаревший файл в ~mods не переносим в modstorage, просто очищаем ~mods
                            await DeleteFileWithRetriesAsync(srcPath, ct);
                            installedState.Remove(name);
                            if (catalogMod != null)
                            {
                                catalogMod.IsInstalled = false;
                            }
                            cleaned++;
                            processedBytes += srcSize;
                            continue;
                        }

                        await MoveModFileWithRetriesAsync(srcPath, destPath, effectiveMod, fileBytes =>
                        {
                            if (progress == null) return;
                            long combined = processedBytes + fileBytes;
                            int pct = totalBytes > 0 ? (int)Math.Clamp(combined * 100 / totalBytes, 0, 99) : 0;
                            progress.Report(new SyncProgressReport(
                                pct,
                                effectiveMod.Name,
                                combined,
                                totalBytes,
                                $"Возврат в хранилище ({indexDisplay}/{existingToRecall.Count}): {effectiveMod.Name}"));
                        }, ct);

                        var destInfo = new FileInfo(destPath);
                        storageState[effectiveMod.Name] = ManagedMod.Create(effectiveMod.Name, effectiveMod.Category, effectiveMod.Sha, destInfo.Length, destInfo.LastWriteTimeUtc);
                        installedState.Remove(effectiveMod.Name);
                        if (catalogMod != null)
                        {
                            catalogMod.IsInstalled = false;
                            catalogMod.IsInStorage = true;
                        }
                        movedBack++;
                        processedBytes += srcSize;
                    }
                }
                finally
                {
                    WriteStateCore(storagePath.Value, storageState, StorageStateFile);
                    if (installedState.Count == 0)
                    {
                        string installedStateFile = Path.Combine(modsPath.Value, StateFile);
                        try { if (File.Exists(installedStateFile)) File.Delete(installedStateFile); } catch { }
                    }
                    else
                    {
                        WriteStateCore(modsPath.Value, installedState, StateFile);
                    }

                    CleanupModsTempAndEmptyDirs(modsPath.Value);
                    CleanupModsTempAndEmptyDirs(storagePath.Value);
                }

                progress?.Report(new SyncProgressReport(
                    100,
                    string.Empty,
                    totalBytes,
                    totalBytes,
                    $"Возвращено в хранилище: {movedBack}, очищено: {cleaned}."));

                return Result<(int movedBack, int cleaned)>.Success((movedBack, cleaned));
            }
            finally
            {
                _syncLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return Result<(int movedBack, int cleaned)>.Failure("Возврат модов в хранилище отменён.");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Ошибка возврата модов из ~mods в modstorage.");
            return Result<(int movedBack, int cleaned)>.Failure(ex.Message);
        }
    }

    private void CleanupModsTempAndEmptyDirs(string modsRoot)
    {
        try
        {
            foreach (string partFile in Directory.EnumerateFiles(modsRoot, "*.part", SearchOption.AllDirectories))
            {
                try { File.Delete(partFile); } catch { }
            }

            foreach (string dir in Directory.EnumerateDirectories(modsRoot, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir, recursive: false);
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Не удалось подчистить временные файлы/подпапки в '{ModsRoot}'.", modsRoot);
        }
    }

    private async Task MoveModFileWithRetriesAsync(
        string srcPath,
        string destPath,
        ModItem? mod,
        Action<long>? onBytes,
        CancellationToken ct)
    {
        string? destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        string? srcRoot = Path.GetPathRoot(Path.GetFullPath(srcPath));
        string? destRoot = Path.GetPathRoot(Path.GetFullPath(destPath));
        bool sameVolume = !string.IsNullOrWhiteSpace(srcRoot) &&
                          string.Equals(srcRoot, destRoot, StringComparison.OrdinalIgnoreCase);

        const int maxAttempts = 5;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (sameVolume)
                {
                    File.Move(srcPath, destPath, overwrite: true);
                    long len = mod?.Size ?? new FileInfo(destPath).Length;
                    onBytes?.Invoke(len);
                    return;
                }

                string destPartPath = destPath + ".part";
                try
                {
                    await CopyAndVerifyModAsync(srcPath, destPartPath, mod, bytes => onBytes?.Invoke(bytes), ct);
                    File.Move(destPartPath, destPath, overwrite: true);
                    await DeleteFileWithRetriesAsync(srcPath, ct);
                    return;
                }
                catch
                {
                    try { if (File.Exists(destPartPath)) File.Delete(destPartPath); } catch { }
                    throw;
                }
            }
            catch (IOException ex) when (attempt < maxAttempts)
            {
                _logger?.LogDebug(ex, "Файл '{SrcPath}' временно занят; повтор ({Attempt}/{Max})...", srcPath, attempt, maxAttempts);
                await Task.Delay(TimeSpan.FromMilliseconds(450 * attempt), ct);
            }
            catch (UnauthorizedAccessException ex) when (attempt < maxAttempts)
            {
                _logger?.LogDebug(ex, "Доступ к '{SrcPath}' временно ограничен; повтор ({Attempt}/{Max})...", srcPath, attempt, maxAttempts);
                await Task.Delay(TimeSpan.FromMilliseconds(450 * attempt), ct);
            }
        }
    }

    private async Task DeleteFileWithRetriesAsync(string path, CancellationToken ct)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < maxAttempts)
            {
                _logger?.LogDebug(ex, "Повтор удаления '{Path}' ({Attempt}/{Max})...", path, attempt, maxAttempts);
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct);
            }
        }
    }

    public List<string> FindUntrackedOrObsoleteStorageFiles(List<ModItem> catalog, ModStoragePath storagePath)
        => FindUntrackedFilesCore(catalog, storagePath.Value, StorageStateFile);

    public Task<int> RemoveObsoleteFromStorageAsync(
        List<ModItem> catalog,
        ModStoragePath storagePath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ValidateStoragePath(storagePath.Value);
        int removed = RemoveUntrackedFilesUnlocked(catalog, storagePath.Value, StorageStateFile);
        return Task.FromResult(removed);
    }

    public int DeleteAllStorageMods(ModStoragePath storagePath)
    {
        ValidateStoragePath(storagePath.Value);
        if (!Directory.Exists(storagePath.Value)) return 0;

        int deleted = 0;
        foreach (string file in Directory.EnumerateFiles(storagePath.Value, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            if (name.Equals(StorageStateFile, StringComparison.OrdinalIgnoreCase)) continue;
            if (!PathSecurityGuard.HasModExtension(name) && !name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                File.Delete(file);
                if (PathSecurityGuard.HasModExtension(name)) deleted++;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Не удалось удалить файл из modstorage: {File}", file);
            }
        }

        string stateFilePath = Path.Combine(storagePath.Value, StorageStateFile);
        try { if (File.Exists(stateFilePath)) File.Delete(stateFilePath); } catch { }
        CleanupModsTempAndEmptyDirs(storagePath.Value);
        return deleted;
    }

    private async Task ExecuteDownloadWithRetriesAsync(
        ModItem mod,
        string tempPartPath,
        Action<long> onBytes,
        CancellationToken ct)
    {
        const int maxAttempts = 4;
        Exception? lastException = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DownloadSingleFileAsync(mod, tempPartPath, onBytes, ct);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastException = ex;
                _logger?.LogWarning(ex, "Попытка {Attempt}/{Max} загрузки '{ModName}' завершилась с ошибкой.", attempt, maxAttempts, mod.Name);
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
            }
            catch (Exception ex)
            {
                lastException = ex;
            }
        }

        throw lastException ?? new IOException($"Не удалось загрузить мод '{mod.Name}'.");
    }

    private static async Task<bool> IsFileVerifiedWithRetriesAsync(
        string filePath,
        ModItem mod,
        Dictionary<string, ManagedMod> state,
        CancellationToken ct)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await IsFileVerifiedAgainstStateAsync(filePath, mod, state, ct);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), ct);
            }
        }

        return await IsFileVerifiedAgainstStateAsync(filePath, mod, state, ct);
    }

    private static async Task<bool> IsFileVerifiedAgainstStateAsync(
        string filePath,
        ModItem mod,
        Dictionary<string, ManagedMod> state,
        CancellationToken ct)
    {
        if (!File.Exists(filePath)) return false;

        var fi = new FileInfo(filePath);
        if (fi.Length != mod.Size) return false;

        if (state.TryGetValue(mod.Name, out var managed) &&
            managed.MatchesSignature(fi.Length, fi.LastWriteTimeUtc.Ticks) &&
            (string.IsNullOrWhiteSpace(mod.Sha) || managed.MatchesHash(mod.Sha)))
        {
            return true;
        }

        bool valid = string.IsNullOrWhiteSpace(mod.Sha) ||
                     await VerifyFileHashMatchesAsync(filePath, mod.Sha, ct);

        if (valid)
        {
            state[mod.Name] = ManagedMod.Create(mod.Name, mod.Category, mod.Sha, fi.Length, fi.LastWriteTimeUtc);
        }

        return valid;
    }

    private static async Task CopyAndVerifyModAsync(
        string srcPath,
        string destPartPath,
        ModItem? mod,
        Action<long> onCopiedBytes,
        CancellationToken ct)
    {
        const int localCopyBufferSize = 2 * 1024 * 1024;
        const long progressReportIntervalBytes = 4 * 1024 * 1024;

        long srcLength = new FileInfo(srcPath).Length;
        string expectedSha = mod?.Sha ?? string.Empty;
        long expectedSize = mod?.Size ?? 0;
        bool checkGitSha1 = expectedSha.Length == 40;
        bool checkSha256 = expectedSha.Length == 64;

        using IncrementalHash? hasher = checkSha256
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
            : checkGitSha1
                ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1)
                : null;

        if (checkGitSha1 && hasher != null)
        {
            byte[] header = Encoding.ASCII.GetBytes($"blob {srcLength}\0");
            hasher.AppendData(header);
        }

        await using var input = new FileStream(
            srcPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            localCopyBufferSize,
            FileOptions.SequentialScan);

        await using var output = new FileStream(
            destPartPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            localCopyBufferSize,
            FileOptions.SequentialScan);

        if (srcLength > 0)
        {
            output.SetLength(srcLength);
            output.Seek(0, SeekOrigin.Begin);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(localCopyBufferSize);
        long totalCopied = 0;
        long lastReported = 0;
        try
        {
            int bytesRead;
            while ((bytesRead = await input.ReadAsync(buffer.AsMemory(0, localCopyBufferSize), ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                hasher?.AppendData(buffer, 0, bytesRead);
                totalCopied += bytesRead;

                if (totalCopied - lastReported >= progressReportIntervalBytes || totalCopied >= srcLength)
                {
                    lastReported = totalCopied;
                    onCopiedBytes(totalCopied);
                }
            }

            await output.FlushAsync(ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (expectedSize > 0 && totalCopied != expectedSize)
        {
            throw new IOException($"Ошибка копирования '{mod?.Name ?? Path.GetFileName(srcPath)}': скопировано {totalCopied} из {expectedSize} байт.");
        }

        if (hasher != null)
        {
            string actualHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualHash, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Контрольная сумма '{mod?.Name ?? Path.GetFileName(srcPath)}' после переноса не совпала.");
            }
        }
    }

    private static void ValidateStoragePath(string storagePath)
    {
        var validated = PathSecurityGuard.ValidateInstallDirectory(storagePath);
        if (validated.IsFailure || string.IsNullOrWhiteSpace(validated.Value))
        {
            throw new InvalidOperationException(validated.Error ?? "Укажите корректный путь к хранилищу модов (modstorage).");
        }
    }

    private static List<string> FindUntrackedFilesCore(List<ModItem> catalog, string rootPath, string stateFileName)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return [];
        }

        var expectedNames = new HashSet<string>(
            catalog.Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(m => m.Name),
            StringComparer.OrdinalIgnoreCase);

        var result = new List<string>();
        foreach (string fullPath in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
        {
            string fileName = Path.GetFileName(fullPath);
            if (fileName.Equals(stateFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!PathSecurityGuard.HasModExtension(fileName)) continue;

            string relative = Path.GetRelativePath(rootPath, fullPath).Replace('\\', '/');
            if (!expectedNames.Contains(relative) && !expectedNames.Contains(fileName))
            {
                result.Add(relative);
            }
        }

        return result;
    }

    private int RemoveUntrackedFilesUnlocked(List<ModItem> catalog, string rootPath, string stateFileName)
    {
        if (!Directory.Exists(rootPath)) return 0;

        var obsolete = FindUntrackedFilesCore(catalog, rootPath, stateFileName);
        if (obsolete.Count == 0) return 0;

        var state = ReadStateCore(rootPath, stateFileName);
        bool stateDirty = false;
        int removedCount = 0;

        foreach (string rel in obsolete)
        {
            string? full = PathSecurityGuard.ResolveSafeChildPath(rootPath, rel);
            if (string.IsNullOrWhiteSpace(full) || !File.Exists(full)) continue;

            try
            {
                File.Delete(full);
                removedCount++;
                if (state.Remove(rel) || state.Remove(Path.GetFileName(rel)))
                {
                    stateDirty = true;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Не удалось удалить устаревший мод '{File}'.", full);
            }
        }

        if (stateDirty)
        {
            WriteStateCore(rootPath, state, stateFileName);
        }

        return removedCount;
    }

    private Dictionary<string, ManagedMod> ReadStateCore(string directory, string stateFileName)
    {
        if (stateFileName.Equals(StateFile, StringComparison.OrdinalIgnoreCase))
        {
            return ReadState(directory);
        }

        string statePath = Path.Combine(directory, stateFileName);
        if (!File.Exists(statePath))
        {
            return new Dictionary<string, ManagedMod>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            string json = File.ReadAllText(statePath, Encoding.UTF8).TrimStart();
            if (json.StartsWith('['))
            {
                var list = JsonSerializer.Deserialize(json, LauncherJsonContext.Default.ListManagedMod);
                var dict = new Dictionary<string, ManagedMod>(StringComparer.OrdinalIgnoreCase);
                if (list != null)
                {
                    foreach (var entry in list)
                    {
                        if (!string.IsNullOrWhiteSpace(entry.Name))
                        {
                            dict[entry.Name] = entry;
                        }
                    }
                }
                return dict;
            }

            var loaded = JsonSerializer.Deserialize(json, LauncherJsonContext.Default.DictionaryStringManagedMod);
            return loaded != null
                ? new Dictionary<string, ManagedMod>(loaded, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ManagedMod>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Не удалось прочитать файл состояния '{StatePath}'.", statePath);
            return new Dictionary<string, ManagedMod>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void WriteStateCore(string directory, Dictionary<string, ManagedMod> state, string stateFileName)
    {
        if (stateFileName.Equals(StateFile, StringComparison.OrdinalIgnoreCase))
        {
            WriteState(directory, state);
            return;
        }

        try
        {
            Directory.CreateDirectory(directory);
            string statePath = Path.Combine(directory, stateFileName);
            string tmpPath = statePath + ".tmp";
            string json = JsonSerializer.Serialize(state, LauncherJsonContext.Default.DictionaryStringManagedMod);
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, statePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Не удалось сохранить файл состояния '{StateFile}'.", stateFileName);
        }
    }
}
