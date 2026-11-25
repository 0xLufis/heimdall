namespace Heimdall.Backend.Api.Dtos;

using System;
using System.Collections.Generic;

/// <summary>
/// Body of <c>POST api/v1/inventory/machine-import</c>: machines with their component parts, keyed by
/// the external system's identifiers so the same import can be sent again (it then updates instead of
/// duplicating). With <see cref="DryRun"/> nothing is written and the response is the preview.
/// </summary>
public sealed class MachineImportRequestDto
{
    /// <summary>Preview only: report what would be created or updated without writing.</summary>
    public bool DryRun { get; set; }

    /// <summary>Where the data comes from (<c>erp</c>, <c>bom</c>, <c>chatgpt</c>, ...); stored with each item.</summary>
    public string? Source { get; set; }

    public List<MachineImportMachineDto> Machines { get; set; } = new();
}

/// <summary>One machine (station) to import.</summary>
public sealed class MachineImportMachineDto
{
    /// <summary>Identifier in the source system; unique per organisation (required, at most 200 characters).</summary>
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>
    /// An existing machine of the organisation to import into instead of matching by <see cref="ExternalId"/>
    /// (e.g. a machine created in Heimdall, which has no external id). The machine adopts <see cref="ExternalId"/>
    /// when it has none; 409 when it already has a different one or another machine has this external id,
    /// 404 when the machine is not in the organisation.
    /// </summary>
    public Guid? MachineId { get; set; }

    /// <summary>Required for a new machine; with <see cref="MachineId"/> optional (the machine keeps its name).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Plant-wide identifier (asset tag); the external id when omitted on create.</summary>
    public string? CustomIdentifier { get; set; }

    public string? MachineType { get; set; }
    public string? SerialNumber { get; set; }
    public string? PlantId { get; set; }

    /// <summary>Component parts; each top-level part also gets a component slot on the machine.</summary>
    public List<MachineImportPartDto> Parts { get; set; } = new();
}

/// <summary>One component part of a machine (one level of <see cref="Children"/>).</summary>
public sealed class MachineImportPartDto
{
    /// <summary>Identifier in the source system; unique within the machine (required).</summary>
    public string ExternalId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary><c>Hardware</c> (default) or <c>Software</c>.</summary>
    public string? Category { get; set; }

    /// <summary>Linked to an existing manufacturer of the same name; otherwise kept in the item's metadata.</summary>
    public string? Manufacturer { get; set; }

    public string? ModelNumber { get; set; }
    public string? SerialNumber { get; set; }

    /// <summary>Software version (Software parts).</summary>
    public string? Version { get; set; }

    /// <summary>Location within the machine (cabinet, slot).</summary>
    public string? Location { get; set; }

    /// <summary>Units; above 1 the part is a stock item with that quantity.</summary>
    public int Quantity { get; set; } = 1;

    /// <summary>Sub-components (e.g. the SSD and runtime licence of an IPC); they cannot have children themselves.</summary>
    public List<MachineImportPartDto> Children { get; set; } = new();
}

/// <summary>Response of the machine import (and of its dry run).</summary>
public sealed class MachineImportResultDto
{
    public bool DryRun { get; set; }
    public int MachinesCreated { get; set; }
    public int MachinesUpdated { get; set; }
    public int MachinesUnchanged { get; set; }
    public int PartsCreated { get; set; }
    public int PartsUpdated { get; set; }
    public int PartsUnchanged { get; set; }
    public List<MachineImportMachineResultDto> Machines { get; set; } = new();
}

/// <summary>What happened (or would happen) to one machine.</summary>
public sealed class MachineImportMachineResultDto
{
    public string ExternalId { get; set; } = string.Empty;

    /// <summary><c>Create</c>, <c>Update</c> or <c>Unchanged</c>.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>The machine's id; null for a machine a dry run would create.</summary>
    public Guid? MachineId { get; set; }

    /// <summary>
    /// How the existing machine was found: <c>MachineId</c> (the request named it) or <c>ExternalId</c>;
    /// null for a machine that is (or would be) created.
    /// </summary>
    public string? MatchedBy { get; set; }

    /// <summary>The machine had no external id and takes the import's (or would, in a dry run).</summary>
    public bool ExternalIdAdopted { get; set; }

    /// <summary>The machine's name after the import (the current name when the request leaves it out).</summary>
    public string Name { get; set; } = string.Empty;
    public List<MachineImportPartResultDto> Parts { get; set; } = new();
}

/// <summary>What happened (or would happen) to one part.</summary>
public sealed class MachineImportPartResultDto
{
    public string ExternalId { get; set; } = string.Empty;
    public string? ParentExternalId { get; set; }

    /// <summary><c>Create</c>, <c>Update</c> or <c>Unchanged</c>.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>The inventory item's id; null for a part a dry run would create.</summary>
    public Guid? PartId { get; set; }

    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
}
