// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;

namespace Microsoft.Agents.A365.DevTools.Cli.Services.Dedup;

/// <summary>One mapping row: the SDK agent registration and the connected-platform source agent ID to set on it.</summary>
/// <param name="Line">1-based line number in the file where the row starts.</param>
public sealed record DedupMappingRow(int Line, string SdkRegistrationId, string SourceAgentId);

/// <summary>Result of <see cref="DedupMapping.Parse"/>. Callers must not apply anything when <see cref="Errors"/> is non-empty.</summary>
public sealed record DedupMappingParseResult(IReadOnlyList<DedupMappingRow> Rows, IReadOnlyList<string> Errors);

/// <summary>
/// Parses the dedup mapping CSV (often exported from Excel). A header row is required; the
/// <c>sdkRegistrationId</c> and <c>sourceAgentId</c> columns are matched ignoring case and may appear
/// in any order, other columns are ignored. The separator (<c>,</c> or <c>;</c>) is detected from the
/// header line. Supports a UTF-8 BOM, RFC 4180 double-quoted values, CRLF/LF line endings, and skips
/// blank lines and rows whose cells are all empty.
/// </summary>
public static class DedupMapping
{
    public const string SdkRegistrationIdColumn = "sdkRegistrationId";
    public const string SourceAgentIdColumn = "sourceAgentId";

    public static DedupMappingParseResult Parse(string csvText)
    {
        ArgumentNullException.ThrowIfNull(csvText);

        var text = csvText.Length > 0 && csvText[0] == '\uFEFF' ? csvText[1..] : csvText;
        var separator = DetectSeparator(text);
        var records = ReadRecords(text, separator, out var readError);
        if (readError != null)
            return Failure(readError);

        var nonBlank = records.Where(r => r.Fields.Any(f => f.Length > 0)).ToList();
        if (nonBlank.Count == 0)
            return Failure($"The mapping file is empty; a header row with '{SdkRegistrationIdColumn}' and '{SourceAgentIdColumn}' columns is required.");

        var header = nonBlank[0];
        var errors = new List<string>();
        var sdkIndex = FindColumn(header, SdkRegistrationIdColumn, errors);
        var sourceIndex = FindColumn(header, SourceAgentIdColumn, errors);
        if (errors.Count > 0)
            return new DedupMappingParseResult([], errors);

        var rows = new List<DedupMappingRow>();
        var firstLineById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in nonBlank.Skip(1))
        {
            var sdkId = FieldAt(record.Fields, sdkIndex);
            var sourceId = FieldAt(record.Fields, sourceIndex);

            if (sdkId.Length == 0 || sourceId.Length == 0)
            {
                var blank = sdkId.Length == 0 ? SdkRegistrationIdColumn : SourceAgentIdColumn;
                errors.Add($"'{blank}' is blank on line {record.Line}.");
                continue;
            }

            if (firstLineById.TryGetValue(sdkId, out var firstLine))
            {
                errors.Add($"'{SdkRegistrationIdColumn}' value '{sdkId}' on line {record.Line} duplicates line {firstLine}.");
                continue;
            }

            firstLineById[sdkId] = record.Line;
            rows.Add(new DedupMappingRow(record.Line, sdkId, sourceId));
        }

        return new DedupMappingParseResult(rows, errors);
    }

    private static DedupMappingParseResult Failure(string error) => new([], [error]);

    private static int FindColumn(CsvRecord header, string name, List<string> errors)
    {
        var matches = header.Fields
            .Select((field, index) => (field, index))
            .Where(x => string.Equals(x.field, name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 1)
            return matches[0].index;

        errors.Add(matches.Count == 0
            ? $"The header on line {header.Line} is missing the required column '{name}'. Found: {string.Join(", ", header.Fields.Select(f => $"'{f}'"))}."
            : $"The header on line {header.Line} has more than one '{name}' column.");
        return -1;
    }

    private static string FieldAt(IReadOnlyList<string> fields, int index) => index < fields.Count ? fields[index] : string.Empty;

    /// <summary>Picks <c>;</c> when the first non-blank line has more unquoted semicolons than commas, else <c>,</c>.</summary>
    private static char DetectSeparator(string text)
    {
        var headerLine = text.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? string.Empty;
        int commas = 0, semicolons = 0;
        var inQuotes = false;
        foreach (var c in headerLine)
        {
            if (c == '"') inQuotes = !inQuotes;
            else if (!inQuotes && c == ',') commas++;
            else if (!inQuotes && c == ';') semicolons++;
        }
        return semicolons > commas ? ';' : ',';
    }

    private sealed record CsvRecord(int Line, IReadOnlyList<string> Fields);

    private static List<CsvRecord> ReadRecords(string text, char separator, out string? error)
    {
        error = null;
        var records = new List<CsvRecord>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        int line = 1, recordLine = 1;

        void EndField()
        {
            fields.Add(field.ToString().Trim());
            field.Clear();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    if (c == '\n') line++;
                    field.Append(c);
                }
                continue;
            }

            if (c == '"' && IsWhiteSpace(field))
            {
                // A quote opens a quoted value only at the start of a field (leading spaces allowed).
                field.Clear();
                inQuotes = true;
            }
            else if (c == separator)
            {
                EndField();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                EndField();
                records.Add(new CsvRecord(recordLine, fields));
                fields = [];
                line++;
                recordLine = line;
            }
            else
            {
                field.Append(c);
            }
        }

        if (inQuotes)
        {
            error = $"A quoted value starting on line {recordLine} is never closed.";
            return [];
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            EndField();
            records.Add(new CsvRecord(recordLine, fields));
        }

        return records;
    }

    private static bool IsWhiteSpace(StringBuilder sb)
    {
        for (var i = 0; i < sb.Length; i++)
        {
            if (!char.IsWhiteSpace(sb[i])) return false;
        }
        return true;
    }
}
