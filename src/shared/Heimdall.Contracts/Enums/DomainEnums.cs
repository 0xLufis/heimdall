namespace Heimdall.Contracts.Enums;

/// <summary>
/// Lifecycle status of factory equipment and inventory assets.
/// </summary>
public enum EquipmentStatus
{
    InStorage = 1,
    InMachine = 2,
    UnderRepair = 3,
    Decommissioned = 4,
    Scrapped = 5
}

/// <summary>
/// Operational status of an industrial edge node or device.
/// </summary>
public enum DeviceOperationalStatus
{
    Online = 1,
    Offline = 2,
    Degraded = 3,
    Maintenance = 4,
    Faulted = 5,
    Unknown = 6
}

/// <summary>
/// Operational status of a maintenance ticket. Strictly 5 canonical states.
/// </summary>
public enum TicketStatus
{
    Open = 1,
    InProgress = 2,
    Pending = 3,
    Resolved = 4,
    Closed = 5
}

/// <summary>
/// Sub-status reason describing why a maintenance ticket is in Pending status.
/// </summary>
public enum PendingReason
{
    None = 0,
    Parts = 1,
    ExternalOk = 2,
    Action = 3,
    SignOff = 4,
    Custom = 5
}

/// <summary>
/// Sub-state for ticket escalation handover (Notification only, Hand-off of work, Parallel work).
/// </summary>
public enum EscalationHandoverState
{
    None = 0,
    Notification = 1,
    HandOff = 2,
    ParallelWork = 3,
    HandedOffToField = 4
}

/// <summary>
/// Priority level of a maintenance ticket.
/// </summary>
public enum TicketPriority
{
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

/// <summary>
/// Architectural type and hierarchy level of machine group.
/// Hierarchy: Business unit > Project > Line > Sub-Line > Machine.
/// </summary>
public enum MachineGroupType
{
    BusinessUnit = 1,
    Project = 2,
    Line = 3,
    SubLine = 4,
    Machine = 5,
    Technological = 6,
    Customer = 7,
    Manual = 8
}

/// <summary>
/// Operational availability and schedule profile of plant personnel.
/// </summary>
[System.Flags]
public enum WorkerScheduleType
{
    Shift = 1,
    OfficeTime = 2,
    OnCall = 4
}

/// <summary>
/// Category of personnel skill, certificate, or authorization.
/// </summary>
public enum SkillCategory
{
    Certification = 1,
    TechnologyKnowHow = 2,
    MachineAuthorization = 3,
    SafetyClearance = 4
}

/// <summary>
/// Engineering discipline or responsibility area for delegation recipes.
/// </summary>
public enum DelegationDiscipline
{
    Mechanical = 1,
    Controls = 2,
    Electrical = 3,
    Safety = 4,
    Quality = 5,
    Process = 6,
    Tooling = 7,
    General = 99
}

/// <summary>
/// Broad category of machine components.
/// </summary>
public enum ComponentCategory
{
    Hardware = 1,
    SoftwareBinary = 2,
    SoftwareRuntime = 3,
    SoftwareConfig = 4,
    SoftwareProgram = 5,
    SoftwareRecipe = 6,
    License = 7,
    Document = 8
}

/// <summary>
/// Justification reason for swapping or replacing a physical part or component.
/// </summary>
public enum PartSwapReason
{
    FailureBreakdown = 1,
    WearDepreciation = 2,
    ScheduledPM = 3,
    RetrofitUpgrade = 4,
    CalibrationSwap = 5,
    ScheduledReplacement = 6,
    InitialCommissioning = 7
}

/// <summary>
/// Physical disposition of a removed component part.
/// </summary>
public enum PartDisposition
{
    Scrapped = 1,
    SentToRepair = 2,
    DonorStock = 3,
    RetainedForInvestigation = 4,
    SentForRepair = 5,
    ReturnedToStock = 6,
    RetainedForAnalysis = 7
}

/// <summary>
/// Discriminator for software asset types.
/// </summary>
public enum SoftwareAssetType
{
    Binary = 1,
    Runtime = 2,
    Config = 3,
    Program = 4,
    Recipe = 5
}

