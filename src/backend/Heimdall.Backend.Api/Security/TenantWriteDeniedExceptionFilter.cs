namespace Heimdall.Backend.Api.Security;

using Heimdall.Contracts.Errors;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

/// <summary>
/// Answers <see cref="TenantWriteDeniedException"/> (a tenant changing a global or another organisation's
/// catalogue row, or creating one without an organisation) with 403 instead of a 500.
/// </summary>
public sealed class TenantWriteDeniedExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not TenantWriteDeniedException denied) return;
        context.Result = new ObjectResult(new ApiError(ErrorCode.AccessDenied, denied.Message)) { StatusCode = StatusCodes.Status403Forbidden };
        context.ExceptionHandled = true;
    }
}
