using System.Globalization;
using System.Text.Json.Nodes;

namespace Rdc.Platform.Http;

/// <summary>One CSV cell: always quoted, and spreadsheet formula injection neutralised.</summary>
public static class CsvCell
{
    public static string Of(object? v)
    {
        var s = v switch
        {
            null => "",
            DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
            JsonNode n => n.ToJsonString(),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? "",
        };
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0], StringComparison.Ordinal)) s = "'" + s;
        return "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
