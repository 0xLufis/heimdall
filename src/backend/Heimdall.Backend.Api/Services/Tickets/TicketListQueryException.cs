namespace Heimdall.Backend.Api.Services.Tickets;

using System;

/// <summary>A ticket page query the service cannot answer (unknown sort, foreign or damaged cursor): 400.</summary>
public sealed class TicketListQueryException : ArgumentException
{
    public TicketListQueryException()
    {
    }

    public TicketListQueryException(string message) : base(message)
    {
    }

    public TicketListQueryException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
