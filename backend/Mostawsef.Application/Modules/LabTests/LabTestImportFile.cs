using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Mostawsef.Application.Common;
using Mostawsef.Contracts.Common;
using Mostawsef.Contracts.LabTests;

namespace Mostawsef.Application.Modules.LabTests;

/// <summary>One Name/Price/Code row from the import file before validation (Code is optional).</summary>
internal readonly record struct LabTestImportRawRow(int RowNumber, string? Name, string? PriceText, string? Code);

/// <summary>
/// Reads the lab-test import CSV or Excel (.xlsx) file: Name, Price (template shape <c>$12.00</c>), optional Code.
/// Code is the third column so older Name/Price files still import unchanged.
/// Stops after <see cref="LabTestRules.ImportEmptyStopRows"/> empty rows past the last filled row.
/// </summary>
internal static class LabTestImportFile
{
    public static List<LabTestImportRawRow> ReadRows(Stream stream, string? fileName)
    {
        if (stream.CanSeek && stream.Length > LabTestRules.MaxImportBytes)
        {
            throw AppException.Validation("File", ErrorCodes.TooLarge);
        }

        var extension = Path.GetExtension(fileName ?? string.Empty).TrimStart('.').ToLowerInvariant();
        if (extension is not ("csv" or "xlsx" or ""))
        {
            throw AppException.Validation("File", ErrorCodes.Invalid);
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        if (buffer.Length == 0)
        {
            throw AppException.Validation("File", ErrorCodes.Required);
        }

        if (buffer.Length > LabTestRules.MaxImportBytes)
        {
            throw AppException.Validation("File", ErrorCodes.TooLarge);
        }

        buffer.Position = 0;
        return extension == "xlsx" ? ReadXlsx(buffer) : ReadCsv(buffer);
    }

    /// <summary>
    /// Parses a template-style price (<c>$0.08</c>, <c>2.00</c>, <c>$1,234.50</c>) into minor units.
    /// Commas are thousands separators only; European <c>12,50</c> is not accepted.
    /// </summary>
    public static bool TryParsePrice(string? text, out long minorUnits)
    {
        minorUnits = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '$')
        {
            span = span[1..].TrimStart();
        }

        if (span.Length == 0)
        {
            return false;
        }

        Span<char> cleaned = stackalloc char[span.Length];
        var n = 0;
        foreach (var c in span)
        {
            if (c is ',' or ' ')
            {
                continue;
            }

            cleaned[n++] = c;
        }

        if (!decimal.TryParse(
                cleaned[..n],
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var major)
            || major < 0)
        {
            return false;
        }

        minorUnits = Money.ToMinor(major);
        return minorUnits <= LabTestRules.MaxAmount;
    }

    /// <summary>True only when both cells look like column titles (avoids dropping a first test named "Test").</summary>
    public static bool IsHeaderRow(string? name, string? price)
    {
        var n = (name ?? string.Empty).Trim();
        var p = (price ?? string.Empty).Trim();
        if (n.Length == 0 || p.Length == 0)
        {
            return false;
        }

        return LooksLikeNameHeader(n) && LooksLikePriceHeader(p);
    }

    private static bool LooksLikeNameHeader(string value) =>
        value.Equals("name", StringComparison.OrdinalIgnoreCase)
        || value.Equals("test name", StringComparison.OrdinalIgnoreCase)
        || value.Equals("test", StringComparison.OrdinalIgnoreCase)
        || value.Equals("اسم", StringComparison.OrdinalIgnoreCase)
        || value.Equals("اسم التحليل", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikePriceHeader(string value) =>
        value.Equals("price", StringComparison.OrdinalIgnoreCase)
        || value.Equals("lab cost", StringComparison.OrdinalIgnoreCase)
        || value.Equals("cost", StringComparison.OrdinalIgnoreCase)
        || value.Equals("labcost", StringComparison.OrdinalIgnoreCase)
        || value.Equals("السعر", StringComparison.OrdinalIgnoreCase)
        || value.Equals("التكلفة", StringComparison.OrdinalIgnoreCase)
        || value.Equals("تكلفة المعمل", StringComparison.OrdinalIgnoreCase);

    private static List<LabTestImportRawRow> ReadCsv(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var rows = new List<LabTestImportRawRow>();
        var rowNumber = 0;
        var consecutiveEmpty = 0;
        var seenData = false;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            rowNumber++;
            var (name, price, code) = ParseCsvLine(line);
            if (!AppendRow(rows, ref seenData, ref consecutiveEmpty, rowNumber, name, price, code))
            {
                break;
            }
        }

        return rows;
    }

    private static List<LabTestImportRawRow> ReadXlsx(Stream stream)
    {
        try
        {
            using var workbook = new XLWorkbook(stream);
            var sheet = workbook.Worksheets.FirstOrDefault()
                ?? throw AppException.Validation("File", ErrorCodes.Invalid);

            var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 0;
            var rows = new List<LabTestImportRawRow>();
            var consecutiveEmpty = 0;
            var seenData = false;
            for (var rowNumber = 1; rowNumber <= lastRow; rowNumber++)
            {
                var name = CellText(sheet.Cell(rowNumber, 1));
                var price = CellText(sheet.Cell(rowNumber, 2));
                var code = CellText(sheet.Cell(rowNumber, 3));
                if (!AppendRow(rows, ref seenData, ref consecutiveEmpty, rowNumber, name, price, code))
                {
                    break;
                }
            }

            return rows;
        }
        catch (AppException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            throw AppException.Validation("File", ErrorCodes.Invalid);
        }
    }

    /// <returns>False when the reader should stop (too many empty rows after data).</returns>
    private static bool AppendRow(
        List<LabTestImportRawRow> rows,
        ref bool seenData,
        ref int consecutiveEmpty,
        int rowNumber,
        string? name,
        string? price,
        string? code)
    {
        if (!seenData && IsHeaderRow(name, price))
        {
            return true;
        }

        if (IsBlank(name) && IsBlank(price) && IsBlank(code))
        {
            if (!seenData)
            {
                return true;
            }

            consecutiveEmpty++;
            return consecutiveEmpty < LabTestRules.ImportEmptyStopRows;
        }

        seenData = true;
        consecutiveEmpty = 0;
        rows.Add(new LabTestImportRawRow(rowNumber, name, price, code));
        if (rows.Count > LabTestRules.MaxImportRows)
        {
            throw AppException.Validation("File", ErrorCodes.TooLarge);
        }

        return true;
    }

    private static string? CellText(IXLCell cell)
    {
        var value = cell.Value;
        if (value.IsBlank)
        {
            return null;
        }

        if (value.IsNumber)
        {
            return value.GetNumber().ToString("0.############################", CultureInfo.InvariantCulture);
        }

        if (value.IsText)
        {
            var text = value.GetText().Trim();
            return text.Length == 0 ? null : text;
        }

        if (value.IsBoolean)
        {
            return value.GetBoolean() ? "TRUE" : "FALSE";
        }

        if (value.IsDateTime)
        {
            return value.GetDateTime().ToString("O", CultureInfo.InvariantCulture);
        }

        if (value.IsTimeSpan)
        {
            return value.GetTimeSpan().ToString("c", CultureInfo.InvariantCulture);
        }

        var formatted = cell.GetFormattedString().Trim();
        return formatted.Length == 0 ? null : formatted;
    }

    private static (string? Name, string? Price, string? Code) ParseCsvLine(string line)
    {
        var fields = new List<string>(3);
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = true;
                    break;
                case ',':
                    fields.Add(current.ToString());
                    current.Clear();
                    break;
                default:
                    current.Append(c);
                    break;
            }
        }

        fields.Add(current.ToString());
        return (
            fields.Count > 0 ? fields[0].Trim() : null,
            fields.Count > 1 ? fields[1].Trim() : null,
            fields.Count > 2 ? fields[2].Trim() : null);
    }

    private static bool IsBlank(string? value) => string.IsNullOrWhiteSpace(value);
}
