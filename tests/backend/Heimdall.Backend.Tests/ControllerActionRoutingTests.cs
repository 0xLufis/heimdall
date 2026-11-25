using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Every public method of an API controller is an action. One without an HTTP method attribute makes Swagger's
/// document generation throw ("Ambiguous HTTP method for action"), which took down /swagger on the live dev stack
/// (TaskTrackerWebhookController.Authenticate). Helpers must be [NonAction] or non-public.
/// </summary>
public class ControllerActionRoutingTests
{
    [Fact]
    public void EveryPublicControllerMethod_HasAnHttpMethod_OrIsNonAction()
    {
        var assembly = typeof(Heimdall.Backend.Api.Controllers.V1.TaskTrackerWebhookController).Assembly;
        var offenders = assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName)
                .Where(m => m.GetCustomAttribute<NonActionAttribute>() == null)
                .Where(m => !m.GetCustomAttributes().OfType<IActionHttpMethodProvider>().Any())
                .Select(m => $"{t.Name}.{m.Name}"))
            .ToList();
        Assert.True(offenders.Count == 0, "Public controller methods without an HTTP method: " + string.Join(", ", offenders));
    }
}
