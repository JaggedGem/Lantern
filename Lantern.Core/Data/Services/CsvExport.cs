using System.Globalization;
using System.Text;

namespace Lantern.Data.Services;

/// <summary>
/// Minimal, correct CSV writing: RFC-4180 quoting, consistent invariant formatting,
/// headers for every report. Exports report projections, never raw database entities.
/// </summary>
public static class CsvExport
{
    public static string Build(string title, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string?>> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine(title);
        AppendRecord(builder, headers);
        foreach (var row in rows)
            AppendRecord(builder, row);
        return builder.ToString();
    }

    public static async Task WriteFileAsync(
        string path,
        string title,
        IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyList<string?>> rows,
        CancellationToken token = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var content = Build(title, headers, rows);
        // UTF-8 with BOM so Excel detects the encoding when double-clicked.
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), token).ConfigureAwait(false);
    }

    public static string Number(double? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? string.Empty;

    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Timestamp(DateTime value) => value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static void AppendRecord(StringBuilder builder, IReadOnlyList<string?> values)
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (index > 0) builder.Append(',');
            builder.Append(Escape(values[index]));
        }
        builder.AppendLine();
    }

    private static string Escape(string? value)
    {
        value ??= string.Empty;
        var requiresQuoting = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        return requiresQuoting ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
