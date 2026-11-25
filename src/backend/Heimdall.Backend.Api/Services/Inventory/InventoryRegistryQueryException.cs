namespace Heimdall.Backend.Api.Services.Inventory;

using System;

/// <summary>A registry query the service cannot answer (unknown sort or filter value, foreign or damaged cursor): 400.</summary>
public sealed class InventoryRegistryQueryException : ArgumentException
{
    public InventoryRegistryQueryException()
    {
    }

    public InventoryRegistryQueryException(string message) : base(message)
    {
    }

    public InventoryRegistryQueryException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
