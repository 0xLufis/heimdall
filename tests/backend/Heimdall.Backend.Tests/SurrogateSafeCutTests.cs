using System.Security.Claims;
using Heimdall.Backend.Api.Services;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services.ErrorCatalog;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Text the backend cuts to a column's length is cut with <c>StringSanitizer.Truncate</c>, never through a surrogate pair:
/// half a pair cannot be stored (Npgsql refuses a lone surrogate) and would fail the whole save (Y1 surrogate-cuts,
/// X1 follow-up). Representative cuts: the command actor, error template names, Lua run output, crash reports and
/// diagnostic snapshot actors.
/// </summary>
public class SurrogateSafeCutTests
{
    private const string Emoji = "\U0001F525"; // a surrogate pair in UTF-16

    private static bool HasLoneSurrogate(string? text)
    {
        if (text == null) return false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return true;
                i++;
            }
            else if (char.IsLowSurrogate(text[i])) return true;
        }
        return false;
    }

    /// <summary><paramref name="max"/> - 1 letters and an emoji: a plain cut at <paramref name="max"/> keeps the high half.</summary>
    private static string Straddling(int max) => new string('a', max - 1) + Emoji + "tail";

    [Fact]
    public void CommandActor_IsCutWithoutHalfAPair()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, Straddling(255))], "Test"));
        var actor = AgentCommandSummaries.Actor(user)!;
        Assert.Equal(254, actor.Length);
        Assert.False(HasLoneSurrogate(actor));
    }

    [Fact]
    public void ErrorTemplateNames_AndLuaRunTexts_AreCutWithoutHalfAPair()
    {
        var name = ErrorReference.NormalizeName(Straddling(ErrorReference.MaxNameLength))!;
        Assert.False(HasLoneSurrogate(name));
        Assert.True(name.Length <= ErrorReference.MaxNameLength);

        // Lua run output keeps an ellipsis at the end: max - 1 characters of text, then "…".
        var output = LuaScriptRun.Truncate(Straddling(LuaScriptRun.MaxOutputLength - 1), LuaScriptRun.MaxOutputLength)!;
        Assert.False(HasLoneSurrogate(output));
        Assert.True(output.Length <= LuaScriptRun.MaxOutputLength);
        Assert.EndsWith("…", output);
    }

    [Fact]
    public async Task CrashReports_AreStoredWithTextsCutWithoutHalfAPair()
    {
        var factory = TestSupport.NewFactory("surrogate-cuts");
        await using var db = factory.CreateDbContext();
        var pc = new ClientPc { Id = Guid.NewGuid(), Name = "ipc", Hostname = "ipc", MacAddress = "02:00:00:00:00:51", MachineIdentifier = "m-cut", OrganizationId = "org-a" };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();

        var stored = await new ControllerRepository(db).AddCrashReportAsync(new AgentCrashReport
        {
            MachineIdentifier = "m-cut",
            Hostname = Straddling(255),
            Reason = Straddling(1000),
            ExceptionType = Straddling(512)
        });

        Assert.NotNull(stored);
        Assert.False(HasLoneSurrogate(stored.Reason));
        Assert.False(HasLoneSurrogate(stored.Hostname));
        Assert.False(HasLoneSurrogate(stored.ExceptionType));
        Assert.All(await db.AgentEvents.Select(e => e.Message).ToListAsync(), m => Assert.False(HasLoneSurrogate(m)));
    }
}
