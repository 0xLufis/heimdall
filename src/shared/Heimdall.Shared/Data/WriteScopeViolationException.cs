namespace Heimdall.Shared.Data;

/// <summary>A save under <see cref="AppDbContext.EnforceWriteScope"/> touched a row of another organisation.</summary>
public sealed class WriteScopeViolationException(string message) : InvalidOperationException(message);
