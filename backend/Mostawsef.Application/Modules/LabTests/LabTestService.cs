using System.Security.Cryptography;
using Mostawsef.Application.Common;
using Mostawsef.Application.Interfaces;
using Mostawsef.Contracts.Common;
using Mostawsef.Contracts.LabTests;
using Mostawsef.Domain.Entities;

namespace Mostawsef.Application.Modules.LabTests;

/// <summary>The clinic's test catalog (Admin portal). Failures throw <see cref="AppException"/>.</summary>
public interface ILabTestService
{
    Task<PagedResult<LabTestDto>> GetPageAsync(PageQuery query, bool? active, CancellationToken cancellationToken);

    /// <summary>
    /// Up to <see cref="PageQuery.MaxExportRows"/> tests for print/export.
    /// When <paramref name="active"/> is set, only that IsActive value is returned.
    /// </summary>
    Task<IReadOnlyList<LabTestDto>> ListAllAsync(bool? active, CancellationToken cancellationToken);

    Task<LabTestDto> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<LabTestDto> CreateAsync(CreateLabTestRequest request, CancellationToken cancellationToken);

    Task<LabTestDto> UpdateAsync(Guid id, UpdateLabTestRequest request, CancellationToken cancellationToken);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Imports Name/Price/optional Code rows from a CSV or Excel stream. A row matching an existing test by code or
    /// name updates it (an empty code keeps the test's code; active stays); a test already equal to the row is not touched;
    /// new tests without a code get a generated one.
    /// Bad rows, later duplicates in the same file, and rows whose code and name belong to two different tests are skipped.
    /// </summary>
    Task<ImportLabTestsResult> ImportAsync(Stream stream, string? fileName, CancellationToken cancellationToken);
}

public class LabTestService(ILabTestRepository tests, IActivityLogger activity) : ILabTestService
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int GeneratedCodeLength = 8;

    public async Task<PagedResult<LabTestDto>> GetPageAsync(PageQuery query, bool? active, CancellationToken cancellationToken)
    {
        var (items, total) = await tests.GetPageAsync(query, active, cancellationToken);
        return new PagedResult<LabTestDto>(items, query.SafePage, query.SafePageSize, total);
    }

    public Task<IReadOnlyList<LabTestDto>> ListAllAsync(bool? active, CancellationToken cancellationToken) =>
        tests.ListAllAsync(active, cancellationToken);

    public async Task<LabTestDto> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await tests.GetRowByIdAsync(id, cancellationToken) ?? throw AppException.NotFound();

    public async Task<LabTestDto> CreateAsync(CreateLabTestRequest request, CancellationToken cancellationToken)
    {
        await EnsureUniqueAsync(request.Code, request.Name, null, cancellationToken);

        var test = new LabTest(request.Code, request.Name, SearchText.Normalize(request.Name), request.LabCost!.Value);
        tests.Add(test);
        await SaveUniqueAsync(request.Code, request.Name, null, cancellationToken);

        await LogAsync(ActivityActions.LabTestCreated, "Created a lab test", test, cancellationToken);
        return ToDto(test);
    }

    public async Task<LabTestDto> UpdateAsync(Guid id, UpdateLabTestRequest request, CancellationToken cancellationToken)
    {
        var test = await FindAsync(id, cancellationToken);
        if (test.Version != request.Version)
        {
            throw AppException.Conflict(ErrorCodes.ConcurrencyConflict);
        }

        await EnsureUniqueAsync(request.Code, request.Name, test.Id, cancellationToken);

        test.Update(
            request.Code, request.Name, SearchText.Normalize(request.Name), request.LabCost!.Value, request.IsActive);
        await SaveUniqueAsync(request.Code, request.Name, test.Id, cancellationToken);

        await LogAsync(ActivityActions.LabTestUpdated, "Updated a lab test", test, cancellationToken);
        return ToDto(test);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var (test, isUsed) = await tests.GetWithUsageAsync(id, cancellationToken);
        if (test is null)
        {
            throw AppException.NotFound();
        }

        if (isUsed)
        {
            throw AppException.Conflict(ErrorCodes.InUse);
        }

        tests.Remove(test);
        await tests.SaveChangesAsync(cancellationToken);

        await LogAsync(ActivityActions.LabTestDeleted, "Deleted a lab test", test, cancellationToken);
    }

    public async Task<ImportLabTestsResult> ImportAsync(Stream stream, string? fileName, CancellationToken cancellationToken)
    {
        var rawRows = LabTestImportFile.ReadRows(stream, fileName);
        var (rows, badRows) = ValidateImportRows(rawRows);

        // Everything is saved in one SaveChanges; if a concurrent write wins a unique index, start over from the database.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var (imported, updated, unchanged, conflicts) = await ApplyImportAsync(rows, cancellationToken);
                var skipped = badRows + conflicts;
                if (imported == 0 && updated == 0)
                {
                    return new ImportLabTestsResult(0, 0, skipped, unchanged);
                }

                await activity.LogAsync(
                    new ActivityEntry(ActivityActions.LabTestsImported, ActivityModules.LabTests, "Imported lab tests")
                    {
                        Details = new { Imported = imported, Updated = updated, Unchanged = unchanged, Skipped = skipped },
                    },
                    cancellationToken);

                return new ImportLabTestsResult(imported, updated, skipped, unchanged);
            }
            catch (AppException ex) when (ex.Kind == AppErrorKind.Conflict && ex.Code == ErrorCodes.Taken)
            {
                tests.DiscardChanges();
            }
        }

        throw AppException.Conflict(ErrorCodes.Taken);
    }

    /// <summary>
    /// Drops rows with a missing/too-long name, a bad price, a too-long code, or a name/code already used by an
    /// earlier row of the same file. Code is optional (null when the cell is empty).
    /// </summary>
    private static (List<ImportRow> Rows, int Skipped) ValidateImportRows(List<LabTestImportRawRow> rawRows)
    {
        var skipped = 0;
        var rows = new List<ImportRow>(rawRows.Count);
        var namesInFile = new HashSet<string>(StringComparer.Ordinal);
        var codesInFile = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in rawRows)
        {
            var name = row.Name?.Trim() ?? string.Empty;
            var priceText = row.PriceText?.Trim() ?? string.Empty;
            var code = string.IsNullOrWhiteSpace(row.Code) ? null : LabTest.NormalizeCode(row.Code);
            if (name.Length == 0 || priceText.Length == 0
                || name.Length > LabTestRules.NameMaxLength
                || code is { Length: > LabTestRules.CodeMaxLength }
                || !LabTestImportFile.TryParsePrice(priceText, out var labCost))
            {
                skipped++;
                continue;
            }

            var searchName = SearchText.Normalize(name);
            if (namesInFile.Contains(searchName) || (code is not null && codesInFile.Contains(code)))
            {
                skipped++;
                continue;
            }

            namesInFile.Add(searchName);
            if (code is not null)
            {
                codesInFile.Add(code);
            }

            rows.Add(new ImportRow(name, searchName, code, labCost));
        }

        return (rows, skipped);
    }

    /// <summary>
    /// Matches each row to an existing test by code (when given) or name. A match is updated: name and lab cost from
    /// the file, code from the file or kept when the cell is empty, active unchanged. Other rows are created, with a
    /// generated code when the cell is empty. A match whose code, name and price already equal the row is left alone
    /// (counted as unchanged), so re-importing the same file writes nothing. A row whose code and name point at two
    /// different tests, or at a test an earlier row already matched, is skipped.
    /// </summary>
    private async Task<(int Imported, int Updated, int Unchanged, int Skipped)> ApplyImportAsync(
        List<ImportRow> rows, CancellationToken cancellationToken)
    {
        var fileCodes = rows.Where(r => r.Code is not null).Select(r => r.Code!).ToList();
        var existing = await tests.GetTrackedForImportAsync(
            rows.Select(r => r.SearchName).ToList(), fileCodes, cancellationToken);
        var byName = existing.ToDictionary(t => t.SearchName, StringComparer.Ordinal);
        var byCode = existing.ToDictionary(t => t.Code, StringComparer.Ordinal);

        var matched = new HashSet<Guid>();
        var toCreate = new List<ImportRow>(rows.Count);
        var updated = 0;
        var unchanged = 0;
        var skipped = 0;
        foreach (var row in rows)
        {
            var codeMatch = row.Code is not null ? byCode.GetValueOrDefault(row.Code) : null;
            var nameMatch = byName.GetValueOrDefault(row.SearchName);
            if (codeMatch is not null && nameMatch is not null && codeMatch.Id != nameMatch.Id)
            {
                skipped++;
                continue;
            }

            if ((codeMatch ?? nameMatch) is not { } test)
            {
                toCreate.Add(row);
                continue;
            }

            if (!matched.Add(test.Id))
            {
                skipped++;
                continue;
            }

            var code = row.Code ?? test.Code;
            if (code == test.Code && row.Name == test.Name && row.LabCost == test.LabCost)
            {
                unchanged++;
                continue;
            }

            test.Update(code, row.Name, row.SearchName, row.LabCost, test.IsActive);
            updated++;
        }

        var needCodes = toCreate.Count(r => r.Code is null);
        var generated = needCodes > 0
            ? await AllocateCodesAsync(needCodes, fileCodes, cancellationToken)
            : [];
        var next = 0;
        var entities = new List<LabTest>(toCreate.Count);
        foreach (var row in toCreate)
        {
            entities.Add(new LabTest(row.Code ?? generated[next++], row.Name, row.SearchName, row.LabCost));
        }

        tests.AddRange(entities);
        if (entities.Count > 0 || updated > 0)
        {
            await tests.SaveChangesAsync(cancellationToken);
        }

        return (entities.Count, updated, unchanged, skipped);
    }

    /// <summary>Random codes that are not in the database and not in <paramref name="reservedCodes"/> (codes from the file).</summary>
    private async Task<IReadOnlyList<string>> AllocateCodesAsync(
        int count, IReadOnlyCollection<string> reservedCodes, CancellationToken cancellationToken)
    {
        var codes = new List<string>(count);
        var reserved = new HashSet<string>(reservedCodes, StringComparer.Ordinal);
        while (codes.Count < count)
        {
            var batch = new List<string>(count - codes.Count);
            while (batch.Count < count - codes.Count)
            {
                var code = NewCode();
                if (reserved.Add(code))
                {
                    batch.Add(code);
                }
            }

            var taken = await tests.FindExistingCodesAsync(batch, cancellationToken);
            foreach (var code in batch)
            {
                if (!taken.Contains(code))
                {
                    codes.Add(code);
                }
            }
        }

        return codes;
    }

    private static string NewCode()
    {
        Span<char> chars = stackalloc char[GeneratedCodeLength];
        Span<byte> bytes = stackalloc byte[GeneratedCodeLength];
        RandomNumberGenerator.Fill(bytes);
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = CodeAlphabet[bytes[i] % CodeAlphabet.Length];
        }

        return new string(chars);
    }

    private async Task<LabTest> FindAsync(Guid id, CancellationToken cancellationToken) =>
        await tests.GetByIdAsync(id, cancellationToken) ?? throw AppException.NotFound();

    /// <summary>
    /// Saves, and if another request won the unique-index race after <see cref="EnsureUniqueAsync"/>, remaps the
    /// generic <see cref="ErrorCodes.Taken"/> from SaveChanges onto Code or Name.
    /// </summary>
    private async Task SaveUniqueAsync(string code, string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        try
        {
            await tests.SaveChangesAsync(cancellationToken);
        }
        catch (AppException ex) when (ex.Kind == AppErrorKind.Conflict && ex.Code == ErrorCodes.Taken)
        {
            await EnsureUniqueAsync(code, name, exceptId, cancellationToken);
            throw;
        }
    }

    private async Task EnsureUniqueAsync(string code, string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var (codeTaken, nameTaken) = await tests.FindDuplicatesAsync(
            LabTest.NormalizeCode(code), SearchText.Normalize(name), exceptId, cancellationToken);
        if (codeTaken)
        {
            throw AppException.Conflict(ErrorCodes.Taken, nameof(CreateLabTestRequest.Code));
        }

        if (nameTaken)
        {
            throw AppException.Conflict(ErrorCodes.Taken, nameof(CreateLabTestRequest.Name));
        }
    }

    private Task LogAsync(string action, string description, LabTest test, CancellationToken cancellationToken) =>
        activity.LogAsync(
            new ActivityEntry(action, ActivityModules.LabTests, description)
            {
                EntityType = nameof(LabTest),
                EntityId = test.Id.ToString(),
                Details = new { test.Code, test.Name, test.LabCost, test.IsActive },
            },
            cancellationToken);

    private static LabTestDto ToDto(LabTest t) => new(
        t.Id, t.Code, t.Name, t.LabCost, t.IsActive, t.CreatedAt, t.UpdatedAt, t.UpdatedBy, t.Version);

    private sealed record ImportRow(string Name, string SearchName, string? Code, long LabCost);
}
