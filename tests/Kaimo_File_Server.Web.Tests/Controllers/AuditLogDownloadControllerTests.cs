using System.Text;
using System.Text.Json;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Web.Controllers;
using Kaimo_File_Server.Web.Services.Downloads;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Controllers;

/// <summary>
/// The audit export link works once and only while its user is an enabled Global admin; the
/// file holds every matching entry and cannot smuggle formulas into a spreadsheet.
/// </summary>
public sealed class AuditLogDownloadControllerTests : DatabaseTestBase
{
    private readonly User _admin = new(Guid.NewGuid(), "Admin", "admin", "hash", "nt");
    private readonly Mock<IUserRepository> _users = new();
    private readonly Mock<IManagementAuthService> _auth = new();
    private readonly AuditDownloadTicketStore _tickets = new();

    public AuditLogDownloadControllerTests()
    {
        _users.Setup(u => u.GetByIdAsync(_admin.Id)).ReturnsAsync(_admin);
        GrantGlobalAdmin(true);
    }

    private void GrantGlobalAdmin(bool granted)
        => _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.FullAdmin)).ReturnsAsync(granted);

    private AuditLogDownloadController Controller(bool demo = false)
    {
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(c => c.CreateAsync(It.IsAny<User>())).ReturnsAsync((User u) => ContextFor(u));
        return new(_tickets, new AuditLogStore(DbFactory), _users.Object, contexts.Object, _auth.Object, new DemoModeOptions { ReadOnly = demo })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { Response = { Body = new MemoryStream() } } }
        };
    }

    private string Token(AuditExportFormat format = AuditExportFormat.Csv, AuditLogQuery? query = null)
        => _tickets.Issue(new AuditDownloadTicket(query ?? new AuditLogQuery(), _admin.Id, format));

    private async Task<string> ExportAsync(AuditExportFormat format, AuditLogQuery? query = null)
    {
        var controller = Controller();
        Assert.IsType<EmptyResult>(await controller.Download(Token(format, query), CancellationToken.None));
        return Encoding.UTF8.GetString(((MemoryStream)controller.Response.Body).ToArray());
    }

    private Task SeedAsync(params AuditEntry[] entries) => new AuditLogStore(DbFactory).SaveAsync(entries);

    private static AuditEntry Entry(string target, string? actor = "anna") => new()
    {
        AtUtc = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc), ActorName = actor, Channel = SecurityChannel.Web,
        Action = AuditAction.AuditRetentionChanged, TargetType = AuditTargetType.Setting, TargetName = target, Before = "1", After = "2",
    };

    [Fact]
    public async Task Csv_IsQuoted_AndDefusesFormulas()
    {
        await SeedAsync(Entry("a \"quoted\", name\nsecond line"), Entry("=HYPERLINK(1)"), Entry("+1"), Entry("-1"), Entry("@x"), Entry("\tx"));

        var csv = await ExportAsync(AuditExportFormat.Csv);

        Assert.StartsWith("\uFEFFTimeUtc,Actor,ActorId,Channel,Action,TargetType,TargetId,Target,Before,After,CorrelationId\r\n", csv);
        Assert.Contains("2026-12-23T12:00:00.0000000Z,", csv.Replace("\"", ""));
        Assert.Contains("\"a \"\"quoted\"\", name\nsecond line\"", csv);
        foreach (var formula in new[] { "=HYPERLINK(1)", "+1", "-1", "@x", "\tx" })
            Assert.Contains($"\"'{formula}\"", csv);
    }

    [Fact]
    public async Task JsonLines_HasOneObjectPerEntry()
    {
        await SeedAsync(Entry("b"), Entry("=a", actor: null));

        var lines = (await ExportAsync(AuditExportFormat.JsonLines)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        var first = JsonDocument.Parse(lines[0]).RootElement;
        Assert.Equal("=a", first.GetProperty("targetName").GetString());
        Assert.Equal("AuditRetentionChanged", first.GetProperty("action").GetString());
        Assert.Equal("Web", first.GetProperty("channel").GetString());
    }

    [Fact]
    public async Task Export_HoldsAllMatches_BeyondOnePage()
    {
        var count = AuditLogDownloadController.PageSize + 5;
        await SeedAsync([.. Enumerable.Range(0, count).Select(i => Entry($"t{i}")), Entry("other", actor: "bert")]);

        var export = await ExportAsync(AuditExportFormat.JsonLines, new AuditLogQuery(Actor: "anna"));

        Assert.Equal(count, export.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task Link_WorksOnce()
    {
        var token = Token();
        Assert.IsType<EmptyResult>(await Controller().Download(token, CancellationToken.None));

        Assert.IsType<UnauthorizedResult>(await Controller().Download(token, CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await Controller().Download("unknown", CancellationToken.None));
    }

    [Theory]
    [InlineData("revoked", 403)]
    [InlineData("disabled", 403)]
    [InlineData("demo", 403)]
    [InlineData("deleted", 401)]
    public async Task Link_IsRefused_WhenTheUserMayNoLongerSeeTheLog(string change, int status)
    {
        var token = Token();
        if (change == "revoked")
            GrantGlobalAdmin(false);
        else if (change != "demo")
            _users.Setup(u => u.GetByIdAsync(_admin.Id)).ReturnsAsync(
                change == "deleted" ? null : new User(_admin.Id, "Admin", "admin", "hash", "nt", isEnabled: false));

        var result = await Controller(demo: change == "demo").Download(token, CancellationToken.None);

        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
    }
}
