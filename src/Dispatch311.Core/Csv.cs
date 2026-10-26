using System.Globalization;
using System.Text;

namespace Dispatch311.Core;

/// <summary>Minimal RFC 4180 reader (quoted fields, doubled quotes, commas and newlines inside quotes).</summary>
public static class Csv
{
    public static IEnumerable<string[]> Read(TextReader reader)
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false, any = false;
        int ch;
        while ((ch = reader.Read()) != -1)
        {
            char c = (char)ch;
            any = true;
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (reader.Peek() == '"') { sb.Append('"'); reader.Read(); }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else if (c == '\n')
            {
                fields.Add(sb.ToString()); sb.Clear();
                yield return fields.ToArray();
                fields.Clear(); any = false;
            }
            else if (c != '\r') sb.Append(c);
        }
        if (inQuotes) throw new FormatException("unterminated quoted field");
        if (any) { fields.Add(sb.ToString()); yield return fields.ToArray(); }
    }

    /// <summary>Loads Chicago Data Portal 311 rows (CSV export of dataset v6vf-nfxy) as labeled requests.</summary>
    public static IEnumerable<LabeledRequest> LoadChicago311(TextReader reader)
    {
        string[]? header = null;
        foreach (var row in Read(reader))
        {
            if (header is null) { header = row; continue; }
            if (row.Length != header.Length) throw new FormatException($"row has {row.Length} fields, header has {header.Length}");
            string Get(string name) => row[Array.IndexOf(header, name)];
            static double? Num(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
            static DateTime? Time(string s) =>
                DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
            var created = Time(Get("created_date")) ?? throw new FormatException("missing created_date");
            var req = new ServiceRequest(Get("sr_number"), Get("sr_type"), created, Num(Get("latitude")), Num(Get("longitude")),
                                         string.IsNullOrWhiteSpace(Get("street_address")) ? null : Get("street_address"));
            bool dup = Get("duplicate").Equals("true", StringComparison.OrdinalIgnoreCase);
            string? parent = string.IsNullOrWhiteSpace(Get("parent_sr_number")) ? null : Get("parent_sr_number");
            yield return new LabeledRequest(req, Time(Get("closed_date")), dup, parent);
        }
    }
}
