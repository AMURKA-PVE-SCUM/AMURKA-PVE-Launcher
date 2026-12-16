using System.IO;
using Amurka.Shared.IO;

namespace AmurkaLauncher.Core.Domain.ValueObjects;

/// <summary>
/// Путь к локальному хранилищу скачанных модов (modstorage), откуда моды разворачиваются в ~mods перед игрой.
/// </summary>
public readonly record struct ModStoragePath
{
    public string Value { get; }

    public bool IsEmpty => string.IsNullOrWhiteSpace(Value);

    private ModStoragePath(string value)
    {
        Value = value;
    }

    public static ModStoragePath From(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return new ModStoragePath(string.Empty);

        var validated = PathSecurityGuard.ValidateInstallDirectory(rawPath);
        if (validated.IsFailure || string.IsNullOrWhiteSpace(validated.Value))
            return new ModStoragePath(string.Empty);

        return new ModStoragePath(validated.Value);
    }

    public static ModStoragePath ResolveDefaultForLauncher()
    {
        // Хранилище modstorage размещается в папке, куда пользователь установил лаунчер.
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string? processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath) &&
                Path.GetFileName(processPath).Equals("AMURKA PVE Launcher.exe", StringComparison.OrdinalIgnoreCase))
            {
                string? exeDir = Path.GetDirectoryName(processPath);
                if (!string.IsNullOrWhiteSpace(exeDir))
                {
                    baseDir = exeDir;
                }
            }

            string localLauncherStorage = Path.Combine(baseDir, "modstorage");
            if (CanCreateOrWriteDirectory(localLauncherStorage))
            {
                return new ModStoragePath(localLauncherStorage);
            }
        }
        catch (Exception)
        {
            // Fallback в %LOCALAPPDATA%
        }

        string localAppData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AMURKA-PVE",
            "modstorage");
        return new ModStoragePath(localAppData);
    }

    public static ModStoragePath ResolveDefaultForGame(GamePath gamePath)
    {
        _ = gamePath;
        return ResolveDefaultForLauncher();
    }

    private static bool CanCreateOrWriteDirectory(string path)
    {
        try
        {
            var validated = PathSecurityGuard.ValidateInstallDirectory(path);
            if (validated.IsFailure)
                return false;

            Directory.CreateDirectory(path);
            string probe = Path.Combine(path, $".amurka_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            return false;
        }
    }

    public static implicit operator string(ModStoragePath path) => path.Value;

    public override string ToString() => Value;

    public bool DirectoryExists() => !IsEmpty && Directory.Exists(Value);

    public void EnsureCreated()
    {
        if (IsEmpty || Directory.Exists(Value)) return;

        try
        {
            Directory.CreateDirectory(Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ошибка доступа будет обработана на этапе синхронизации
        }
    }
}
