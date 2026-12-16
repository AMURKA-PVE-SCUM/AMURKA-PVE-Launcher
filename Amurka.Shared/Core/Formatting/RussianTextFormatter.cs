namespace Amurka.Shared.Core.Formatting;

/// <summary>
/// Помощник для грамматически верного склонения числительных и форматирования размеров на русском языке.
/// </summary>
public static class RussianTextFormatter
{
    public static string Pluralize(int count, string one, string few, string many)
    {
        int abs = Math.Abs(count);
        int mod100 = abs % 100;
        if (mod100 is >= 11 and <= 19)
        {
            return many;
        }

        return (abs % 10) switch
        {
            1 => one,
            >= 2 and <= 4 => few,
            _ => many
        };
    }

    public static string ModsCount(int count) =>
        $"{count} {Pluralize(count, "мод", "мода", "модов")}";

    public static string FilesCount(int count) =>
        $"{count} {Pluralize(count, "файл", "файла", "файлов")}";

    public static string ErrorsCount(int count) =>
        $"{count} {Pluralize(count, "ошибка", "ошибки", "ошибок")}";

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 Б";

        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        int unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }
}
