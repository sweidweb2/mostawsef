using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Text;
using Mostawsef.Contracts.Common;

namespace Mostawsef.Contracts.LabTests;

/// <summary>Limits shared by the API and the desktop forms. Amounts are minor units of the clinic currency.</summary>
public static class LabTestRules
{
    public const int CodeMaxLength = 20;
    public const int NameMaxLength = 150;

    /// <summary>1,000,000.00 in the clinic currency.</summary>
    public const long MaxAmount = 100_000_000;

    /// <summary>Hard cap on non-empty import rows so a huge sheet cannot stall the API.</summary>
    public const int MaxImportRows = 500;

    /// <summary>Largest import upload the API and parser accept (bytes).</summary>
    public const int MaxImportBytes = 2 * 1024 * 1024;

    /// <summary>After the last filled row, this many empty rows in a row ends the file.</summary>
    public const int ImportEmptyStopRows = 10;
}

/// <summary>
/// Excel template the Admin portal writes locally for import: Name, $ price, Code. The Name and Code columns are
/// formatted as Text so Excel keeps leading zeros (<c>007</c>) and does not turn names into dates. Code may be left
/// empty: an existing test keeps its code and a new test gets a generated one. Code is last so older Name/Price files
/// (CSV or Excel) still import.
/// </summary>
public static class LabTestImportTemplate
{
    public const string FileName = "lab-tests-import-template.xlsx";

    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string Ct = "application/vnd.openxmlformats-officedocument.spreadsheetml";

    /// <summary>A minimal .xlsx (one sheet: header + one sample row). Cell styles: 1 = Text, 2 = bold Text header.</summary>
    public static byte[] CreateXlsx()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml",
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                $"<Override PartName=\"/xl/workbook.xml\" ContentType=\"{Ct}.sheet.main+xml\"/>" +
                $"<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"{Ct}.worksheet+xml\"/>" +
                $"<Override PartName=\"/xl/styles.xml\" ContentType=\"{Ct}.styles+xml\"/>" +
                "</Types>");
            Add(zip, "_rels/.rels",
                $"<Relationships xmlns=\"{PackageRel}\">" +
                $"<Relationship Id=\"rId1\" Type=\"{Rel}/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "</Relationships>");
            Add(zip, "xl/workbook.xml",
                $"<workbook xmlns=\"{Main}\" xmlns:r=\"{Rel}\">" +
                "<sheets><sheet name=\"Lab tests\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Add(zip, "xl/_rels/workbook.xml.rels",
                $"<Relationships xmlns=\"{PackageRel}\">" +
                $"<Relationship Id=\"rId1\" Type=\"{Rel}/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                $"<Relationship Id=\"rId2\" Type=\"{Rel}/styles\" Target=\"styles.xml\"/>" +
                "</Relationships>");
            Add(zip, "xl/styles.xml",
                $"<styleSheet xmlns=\"{Main}\">" +
                "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font>" +
                "<font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
                "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill>" +
                "<fill><patternFill patternType=\"gray125\"/></fill></fills>" +
                "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
                "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
                "<cellXfs count=\"3\">" +
                "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
                "<xf numFmtId=\"49\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
                "<xf numFmtId=\"49\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\" applyFont=\"1\"/>" +
                "</cellXfs>" +
                "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
                "</styleSheet>");
            Add(zip, "xl/worksheets/sheet1.xml",
                $"<worksheet xmlns=\"{Main}\">" +
                "<cols>" +
                "<col min=\"1\" max=\"1\" width=\"40\" style=\"1\" customWidth=\"1\"/>" +
                "<col min=\"2\" max=\"2\" width=\"14\" customWidth=\"1\"/>" +
                "<col min=\"3\" max=\"3\" width=\"18\" style=\"1\" customWidth=\"1\"/>" +
                "</cols><sheetData>" +
                "<row r=\"1\">" + Cell("A1", "Name", 2) + Cell("B1", "Price", 2) + Cell("C1", "Code", 2) + "</row>" +
                "<row r=\"2\">" + Cell("A2", "Complete blood count", 1) + Cell("B2", "$12.00", 0) + Cell("C2", "CBC", 1) + "</row>" +
                "</sheetData></worksheet>");
        }

        return buffer.ToArray();
    }

    private static string Cell(string reference, string text, int style) =>
        $"<c r=\"{reference}\" t=\"inlineStr\" s=\"{style}\"><is><t>{text}</t></is></c>";

    private static void Add(ZipArchive zip, string path, string xml)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        writer.Write(xml);
    }
}

public record LabTestDto(
    Guid Id,
    string Code,
    string Name,
    long LabCost,
    bool IsActive,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    string? UpdatedBy,
    int Version);

public record CreateLabTestRequest
{
    [Required(ErrorMessage = ErrorCodes.Required)]
    [MaxLength(LabTestRules.CodeMaxLength, ErrorMessage = ErrorCodes.MaxLength)]
    public string Code { get; init; } = string.Empty;

    [Required(ErrorMessage = ErrorCodes.Required)]
    [MaxLength(LabTestRules.NameMaxLength, ErrorMessage = ErrorCodes.MaxLength)]
    public string Name { get; init; } = string.Empty;

    [Required(ErrorMessage = ErrorCodes.Required)]
    [Range(0, LabTestRules.MaxAmount, ErrorMessage = ErrorCodes.Range)]
    public long? LabCost { get; init; }
}

/// <summary>Version is the value from LabTestDto; a stale one returns 409 concurrency_conflict.</summary>
public record UpdateLabTestRequest
{
    [Required(ErrorMessage = ErrorCodes.Required)]
    [MaxLength(LabTestRules.CodeMaxLength, ErrorMessage = ErrorCodes.MaxLength)]
    public string Code { get; init; } = string.Empty;

    [Required(ErrorMessage = ErrorCodes.Required)]
    [MaxLength(LabTestRules.NameMaxLength, ErrorMessage = ErrorCodes.MaxLength)]
    public string Name { get; init; } = string.Empty;

    [Required(ErrorMessage = ErrorCodes.Required)]
    [Range(0, LabTestRules.MaxAmount, ErrorMessage = ErrorCodes.Range)]
    public long? LabCost { get; init; }

    public bool IsActive { get; init; } = true;

    public int Version { get; init; }
}

/// <summary>Result of posting a Name/Price/Code CSV or Excel file to the lab-tests import endpoint.</summary>
/// <param name="Imported">New tests created.</param>
/// <param name="Updated">Existing tests (matched by code or name) whose name, price and given code were overwritten.</param>
/// <param name="Skipped">Bad rows, names/codes repeated later in the same file, and rows whose code and name belong to different tests.</param>
/// <param name="Unchanged">Rows identical to a test already in the database (same code, name and price): nothing was written.</param>
public record ImportLabTestsResult(int Imported, int Updated, int Skipped, int Unchanged);
