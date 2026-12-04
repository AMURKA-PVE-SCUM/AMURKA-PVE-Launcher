using System.Diagnostics;
using System.IO;
using Amurka.Shared.Platform;
using AmurkaLauncher.Core.Domain.ValueObjects;
using AmurkaLauncher.Infrastructure.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AmurkaLauncher.Infrastructure.Services.Game;

/// <summary>
/// Поиск установленного клиента Steam в системе Windows.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class SteamClientLocator(ILogger<SteamClientLocator>? logger = null) : ISteamClientLocator
{
    private const string SteamExeName = "steam.exe";

    public string? FindSteamExecutable(GamePath? gamePath = null)
    {
        // 1. Активный процесс steam.exe (самый точный источник)
        string? runningExe = FindFromRunningSteamProcess();
        if (runningExe != null)
            return runningExe;

        // 2. Ключи реестра Valve\Steam (SteamExe, SteamPath, InstallPath)
        string? registryExe = FindFromValveRegistry();
        if (registryExe != null)
            return registryExe;

        // 3. Обработчик протокола steam:// в реестре Windows
        string? protocolExe = FindFromUriHandlerRegistry();
        if (protocolExe != null)
            return protocolExe;

        // 4. Подъем по дереву каталогов от папки игры (если SCUM лежит в Steam\steamapps\common\SCUM)
        if (gamePath is { IsEmpty: false })
        {
            string? ancestorExe = FindFromGameAncestors(gamePath.Value.Value);
            if (ancestorExe != null)
                return ancestorExe;
        }

        // 5. Стандартные каталоги установки на фиксированных дисках
        return FindFromStandardDriveLocations();
    }

    public bool IsSteamUriRegistered()
    {
        try
        {
            if (ReadDefaultRegistryValue(Registry.CurrentUser, @"Software\Classes\steam\shell\open\command") is { Length: > 0 })
                return true;

            if (ReadDefaultRegistryValue(Registry.ClassesRoot, @"steam\shell\open\command") is { Length: > 0 })
                return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            logger?.LogDebug(ex, "Ошибка проверки регистрации URI-схемы steam://.");
        }

        return false;
    }

    public bool IsSteamRunning() => ProcessManagerHelper.IsAnyProcessRunning("steam");

    public bool IsSteamReady()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            if (key is null)
                return false;

            int pid = key.GetValue("pid") is int p ? p : 0;
            int activeUser = key.GetValue("ActiveUser") is int u ? u : 0;
            if (pid <= 0 || activeUser == 0)
                return false;

            // Сверяем PID из реестра с реально живым процессом steam.exe,
            // чтобы не сработать на устаревшей записи ActiveProcess от прошлого запуска.
            Process[] steamProcesses = Process.GetProcessesByName("steam");
            try
            {
                return steamProcesses.Any(proc => proc.Id == pid && !proc.HasExited);
            }
            finally
            {
                foreach (Process proc in steamProcesses) proc.Dispose();
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            logger?.LogDebug(ex, "Ошибка проверки готовности процесса Steam.");
            return false;
        }
    }

    public static string? ExtractExecutableFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        string trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote <= 1)
                return null;

            return NormalizePathOrNull(trimmed[1..closingQuote]);
        }

        int exeIndex = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIndex >= 0)
        {
            return NormalizePathOrNull(trimmed[..(exeIndex + 4)]);
        }

        return null;
    }

    private string? FindFromRunningSteamProcess()
    {
        try
        {
            foreach (Process proc in Process.GetProcessesByName("steam"))
            {
                using (proc)
                {
                    try
                    {
                        string? modulePath = proc.MainModule?.FileName;
                        if (IsValidSteamExe(modulePath))
                            return Path.GetFullPath(modulePath!);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogDebug(ex, "Не удалось прочитать путь процесса steam.");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Ошибка перечисления процессов steam.");
        }

        return null;
    }

    private string? FindFromValveRegistry()
    {
        string?[] directExeCandidates =
        [
            ReadRegistryValue(Registry.CurrentUser, @"Software\Valve\Steam", "SteamExe"),
            ReadRegistryValue(Registry.CurrentUser, @"Software\Valve\Steam\ActiveProcess", "SteamClientDll")
        ];

        if (IsValidSteamExe(directExeCandidates[0]))
            return Path.GetFullPath(directExeCandidates[0]!.Replace('/', '\\'));

        string?[] folderCandidates =
        [
            ReadRegistryValue(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            ReadRegistryValue(Registry.CurrentUser, @"Software\Valve\Steam\ActiveProcess", "SteamPath"),
            ReadRegistryValue(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            ReadRegistryValue(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath")
        ];

        foreach (string? folder in folderCandidates)
        {
            if (string.IsNullOrWhiteSpace(folder))
                continue;

            string candidate = Path.Combine(folder.Replace('/', '\\'), SteamExeName);
            if (IsValidSteamExe(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    private string? FindFromUriHandlerRegistry()
    {
        string?[] commands =
        [
            ReadDefaultRegistryValue(Registry.CurrentUser, @"Software\Classes\steam\shell\open\command"),
            ReadDefaultRegistryValue(Registry.ClassesRoot, @"steam\shell\open\command")
        ];

        foreach (string? cmd in commands)
        {
            string? exe = ExtractExecutableFromCommand(cmd);
            if (IsValidSteamExe(exe))
                return Path.GetFullPath(exe!);
        }

        return null;
    }

    private static string? FindFromGameAncestors(string gameRoot)
    {
        try
        {
            var dir = new DirectoryInfo(gameRoot);
            for (int depth = 0; depth < 6 && dir != null; depth++)
            {
                string candidate = Path.Combine(dir.FullName, SteamExeName);
                if (IsValidSteamExe(candidate))
                    return candidate;

                dir = dir.Parent;
            }
        }
        catch (Exception)
        {
            return null;
        }

        return null;
    }

    private string? FindFromStandardDriveLocations()
    {
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    continue;

                string root = drive.RootDirectory.FullName;
                string[] candidates =
                [
                    Path.Combine(root, "Program Files (x86)", "Steam", SteamExeName),
                    Path.Combine(root, "Program Files", "Steam", SteamExeName),
                    Path.Combine(root, "Steam", SteamExeName),
                    Path.Combine(root, "Games", "Steam", SteamExeName)
                ];

                foreach (string candidate in candidates)
                {
                    if (IsValidSteamExe(candidate))
                        return Path.GetFullPath(candidate);
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Ошибка сканирования дисков при поиске Steam.");
        }

        return null;
    }

    private string? ReadRegistryValue(RegistryKey hive, string subKey, string valueName)
    {
        try
        {
            using RegistryKey? key = hive.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            logger?.LogDebug(ex, "Ошибка чтения ключа реестра '{SubKey}'.", subKey);
            return null;
        }
    }

    private string? ReadDefaultRegistryValue(RegistryKey hive, string subKey)
        => ReadRegistryValue(hive, subKey, string.Empty);

    private static string? NormalizePathOrNull(string path)
    {
        try
        {
            string normalized = path.Trim().Replace('/', '\\');
            return Path.GetFullPath(normalized);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsValidSteamExe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            string normalized = path.Trim().Replace('/', '\\');
            return File.Exists(normalized) &&
                   Path.GetFileName(normalized).Equals(SteamExeName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
