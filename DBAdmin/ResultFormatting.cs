using System.Globalization;
using System.IO;
using System.Text;

namespace DBAdmin;

internal static class ResultFormatting
{
    public static string? Format(object value) => value switch
    {
        DBNull => null,
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        IFormattable formatted => formatted.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    public static async Task ExportAsync(string path, ResultSet result)
    {
        await using var writer = new StreamWriter(path, false, new UTF8Encoding(true));
        await writer.WriteLineAsync(string.Join(",", result.Columns.Select(Quote)));
        foreach (var row in result.Rows)
            await writer.WriteLineAsync(string.Join(",", row.Select(cell => cell is null ? "" : Quote(cell))));
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}
