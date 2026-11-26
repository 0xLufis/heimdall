namespace Heimdall.Contracts.Errors;

/// <summary>
/// Domain and infrastructure error codes for standardized error handling.
/// </summary>
public enum ErrorCode
{
    None = 0,

    // Input & Validation (1000 - 1999)
    InvalidInput = 1000,
    MissingRequiredField = 1001,
    InvalidPath = 1002,
    PathTraversalDetected = 1003,
    UnsafeCommandDetected = 1004,
    InvalidPayload = 1005,
    InvalidFormat = 1006,

    // Entity & Domain (2000 - 2999)
    EntityNotFound = 2000,
    ClientPcNotFound = 2001,
    MachineNotFound = 2002,
    TicketNotFound = 2003,
    TicketAlreadyClosed = 2004,
    DuplicateEntity = 2005,
    /// <summary>The ticket cannot be closed while blocking linked tasks are not done.</summary>
    TicketClosureBlocked = 2006,
    /// <summary>The external task tracker could not be reached or refused the request.</summary>
    TaskTrackerUnavailable = 2007,
    /// <summary>The change would leave rows of one organisation referencing rows of another (e.g. a client PC move).</summary>
    CrossOrganizationReference = 2008,
    /// <summary>A board task cannot be moved to Done while tasks blocking it are not Done.</summary>
    TaskBlocked = 2009,
    /// <summary>The task dependency would form a cycle (the blocker already waits for the task).</summary>
    TaskDependencyCycle = 2010,
    /// <summary>
    /// The resource changed since the caller read it (HTTP 412 for a stale <c>If-Match</c>, or a conditional write
    /// that lost a race): reload and apply the change again.
    /// </summary>
    ConcurrencyConflict = 2011,
    /// <summary>The ticket has no active escalation (nothing to acknowledge).</summary>
    TicketNotEscalated = 2012,
    /// <summary>
    /// Resolving the ticket needs a closing note with at least the issue and the immediate action
    /// (<c>POST /api/v1/tickets/{id}/resolve</c>); a person's status change alone does not resolve it. Also: an amendment
    /// found no closing note to amend.
    /// </summary>
    ClosingNoteRequired = 2013,

    // Security, Authentication & Governance (3000 - 3999)
    AuthenticationRequired = 3000,
    InvalidCredentials = 3001,
    InvalidAgentKey = 3002,
    AccessDenied = 3003,
    OuNotApproved = 3004,
    RemoteExecutionDisabled = 3005,
    SignatureVerificationFailed = 3006,
    CertificateInvalid = 3007,
    CertificateExpired = 3008,
    PluginSignatureInvalid = 3010,
    PluginExecutionDenied = 3011,
    PluginNotFound = 3012,
    SandboxViolation = 3013,
    ExtensionPayloadTooLarge = 3014,
    ExtensionUnauthorized = 3015,
    /// <summary>The caller or reporter exceeded a rate limit (HTTP 429 with <c>Retry-After</c>).</summary>
    RateLimited = 3016,
    /// <summary>
    /// An unsafe request authenticated by the session cookie came from another origin, or named none (HTTP 403;
    /// <c>CrossSiteRequestGuard</c>).
    /// </summary>
    CrossSiteRequestRejected = 3017,

    // Hardware & Device Drivers (4000 - 4999)
    DriverNotFound = 4000,
    DriverQueryFailed = 4001,
    DriverNotBound = 4002,
    HardwareQueryFailed = 4003,

    // System & Infrastructure (5000 - 5999)
    InternalError = 5000,
    DatabaseError = 5001,
    SpoolError = 5002,
    CommunicationError = 5003,
    /// <summary>The endpoint belongs to a platform module that is disabled on this installation (HTTP 503).</summary>
    ModuleDisabled = 5004
}
