namespace Heimdall.Backend.Api.Services.Inventory;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Dtos;

/// <summary>Imports machines and their component parts into the inventory of one organisation.</summary>
public interface IMachineImportService
{
    /// <summary>
    /// Problems that make the request unusable (missing or duplicate external ids, unknown categories,
    /// limits); empty when it can be imported. Nothing is written for a request with problems.
    /// </summary>
    IReadOnlyList<string> Validate(MachineImportRequestDto request);

    /// <summary>
    /// Creates or updates the machines and parts of a valid request in <paramref name="organizationId"/>,
    /// idempotent by external id, in one transaction; with <c>DryRun</c> only reports what it would do.
    /// </summary>
    Task<MachineImportResultDto> ImportAsync(MachineImportRequestDto request, string organizationId, CancellationToken cancellationToken);
}
