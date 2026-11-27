namespace Heimdall.Backend.Api.Security;

using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Answers <see cref="DbUpdateConcurrencyException"/> (a row with a concurrency token, such as a ticket's xmin,
/// changed between the request's read and its write) with 409 <see cref="ErrorCode.ConcurrencyConflict"/> instead
/// of a 500: nothing of the request was saved, and the caller reloads and applies its change again.
/// </summary>
public sealed class ConcurrencyConflictExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not DbUpdateConcurrencyException) return;
        context.Result = new ObjectResult(new ApiError(ErrorCode.ConcurrencyConflict)) { StatusCode = StatusCodes.Status409Conflict };
        context.ExceptionHandled = true;
    }
}
