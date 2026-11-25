using System.Security.Claims;
using System.Text.Encodings.Web;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Heimdall.Backend.Api.Security;

/// <summary>
/// Authentication scheme <see cref="AutomationApiKeyDefaults.Scheme"/>: an outside IT system presents a
/// database-backed key (<see cref="IAutomationApiKeyService"/>) in <c>X-Api-Key</c> or as
/// <c>Authorization: Bearer hmd_auto_...</c>. The principal carries no role: only the
/// <c>Automation*</c> policies, which require a scope claim, accept it. Endpoints opt in with
/// <c>[Authorize(AuthenticationSchemes = AutomationApiKeyDefaults.Scheme, Policy = ...)]</c>.
/// </summary>
public sealed class AutomationApiKeyHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private const string BearerPrefix = "Bearer ";

    private readonly IAutomationApiKeyService _keys;

    public AutomationApiKeyHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IAutomationApiKeyService keys)
        : base(options, logger, encoder)
    {
        _keys = keys;
    }

    /// <summary>The presented automation key, or null when the request carries none.</summary>
    public static string? ResolvePresentedKey(HttpRequest request)
    {
        var header = request.Headers[AutomationApiKeyDefaults.HeaderName].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(header)) return header.Trim();

        var authorization = request.Headers.Authorization.FirstOrDefault();
        if (authorization != null && authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var bearer = authorization[BearerPrefix.Length..].Trim();
            if (bearer.StartsWith(AutomationApiKeyDefaults.KeyPrefix, StringComparison.Ordinal)) return bearer;
        }
        return null;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var rawKey = ResolvePresentedKey(Request);
        if (rawKey == null) return AuthenticateResult.NoResult();

        var key = await _keys.ValidateAsync(rawKey, Context.RequestAborted);
        if (key == null)
        {
            Logger.LogWarning("Rejected an automation API key that is unknown, revoked or expired.");
            return AuthenticateResult.Fail("Invalid, revoked or expired automation API key.");
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, $"automation-key:{key.Id}"),
            new(ClaimTypes.Name, key.Name),
            new(AutomationApiKeyDefaults.KeyIdClaimType, key.Id.ToString()),
            new(AutomationApiKeyDefaults.SystemTypeClaimType, key.SystemType)
        };
        if (key.OrganizationId != null)
        {
            claims.Add(new Claim(TenantScopeMiddleware.OrgClaimType, key.OrganizationId));
        }
        claims.AddRange(AutomationApiKeyService.ParseScopes(key.Scopes)
            .Select(scope => new Claim(AutomationApiKeyDefaults.ScopeClaimType, scope)));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }
}
