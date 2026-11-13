using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using App.Backend.Api.Controllers.V1;
using App.Backend.Api.Services;
using App.Backend.Api.Services.Mqtt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using App.Shared.Data;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// Missing secrets fail closed outside Development / Test: the embedded broker without
/// HEIMDALL_AGENT_KEY, the Copia webhook without COPIA_WEBHOOK_SECRET.
/// </summary>
public class FailClosedSecurityDefaultsTests
{
    [Theory]
    [InlineData(null, null, false, MqttConnectionDecision.RejectedNoKeyConfigured)]
    [InlineData(null, "anything", false, MqttConnectionDecision.RejectedNoKeyConfigured)]
    [InlineData(null, null, true, MqttConnectionDecision.AcceptedDevelopmentBypass)]
    [InlineData("k3y-k3y-k3y", "k3y-k3y-k3y", false, MqttConnectionDecision.Accepted)]
    [InlineData("k3y-k3y-k3y", "wrong", false, MqttConnectionDecision.RejectedBadCredentials)]
    [InlineData("k3y-k3y-k3y", null, false, MqttConnectionDecision.RejectedBadCredentials)]
    [InlineData("k3y-k3y-k3y", "heimdall-dev-agent-key", false, MqttConnectionDecision.RejectedBadCredentials)]
    [InlineData("k3y-k3y-k3y", "heimdall-dev-agent-key", true, MqttConnectionDecision.AcceptedDevelopmentBypass)]
    [InlineData("k3y-k3y-k3y", "wrong", true, MqttConnectionDecision.RejectedBadCredentials)]
    public void Broker_ConnectionPolicy(string? configured, string? presented, bool devOrTest, MqttConnectionDecision expected)
    {
        Assert.Equal(expected, MqttConnectionAuthorizer.Decide(configured, presented, devOrTest));
    }

    private static CopiaController Webhook(string environment, string body)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("copia-webhook-" + Guid.NewGuid().ToString("N")).Options;
        var service = new CopiaIntegrationService(NullLogger<CopiaIntegrationService>.Instance, new TestDbContextFactory(options), null);
        var controller = new CopiaController(service, new HostingEnvironment { EnvironmentName = environment }, NullLogger<CopiaController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return controller;
    }

    [Fact]
    public async Task CopiaWebhook_FailsClosed()
    {
        const string body = "{\"repository\":\"r\"}";
        string? previous = Environment.GetEnvironmentVariable(CopiaController.WebhookSecretEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(CopiaController.WebhookSecretEnvironmentVariable, null);

            // "ping" is an event the service acknowledges without touching the database.
            var refused = Assert.IsType<ObjectResult>(await Webhook("Production", body).HandleWebhook("ping", null, CancellationToken.None));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, refused.StatusCode);
            Assert.IsType<OkObjectResult>(await Webhook("Development", body).HandleWebhook("ping", null, CancellationToken.None));

            Environment.SetEnvironmentVariable(CopiaController.WebhookSecretEnvironmentVariable, "webhook-secret");
            Assert.IsType<UnauthorizedObjectResult>(await Webhook("Production", body).HandleWebhook("ping", null, CancellationToken.None));
            Assert.IsType<UnauthorizedObjectResult>(await Webhook("Development", body).HandleWebhook("ping", null, CancellationToken.None));
            Assert.IsType<UnauthorizedObjectResult>(await Webhook("Production", body).HandleWebhook("ping", "sha256=00", CancellationToken.None));

            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("webhook-secret"));
            string signature = "sha256=" + Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
            Assert.IsType<OkObjectResult>(await Webhook("Production", body).HandleWebhook("ping", signature, CancellationToken.None));
        }
        finally
        {
            Environment.SetEnvironmentVariable(CopiaController.WebhookSecretEnvironmentVariable, previous);
        }
    }
}
