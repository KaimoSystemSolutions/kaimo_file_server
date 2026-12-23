using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Web.Services.Downloads;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Kaimo_File_Server.Web.Controllers;

/// <summary>Streams the audit log as CSV or JSON Lines, newest entry first (tickets: <see cref="AuditDownloadTicketStore"/>).</summary>
[ApiController]
[Route("api/audit-log")]
public sealed class AuditLogDownloadController(
    AuditDownloadTicketStore tickets,
    AuditLogStore store,
    IUserRepository users,
    IUserContextFactory userContexts,
    IManagementAuthService managementAuth,
    DemoModeOptions demo) : ControllerBase
{
    /// <summary>Entries read per query; only one page is held in memory.</summary>
    public const int PageSize = 1_000;

    private const string CsvHeader = "TimeUtc,Actor,ActorId,Channel,Action,TargetType,TargetId,Target,Before,After,CorrelationId\r\n";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [HttpGet("download")]
    public async Task<IActionResult> Download([FromQuery] string token, CancellationToken cancellationToken)
    {
        if (demo.ReadOnly)
            return StatusCode(StatusCodes.Status403Forbidden);
        if (string.IsNullOrWhiteSpace(token) || !tickets.TryConsume(token, out var ticket))
            return Unauthorized();

        // The ticket was issued by an authorized circuit; the user may have lost the right since.
        var user = await users.GetByIdAsync(ticket!.UserId);
        if (user is null)
            return Unauthorized();
        if (!user.IsEnabled
            || !await managementAuth.HasGlobalPermissionAsync(await userContexts.CreateAsync(user), ManagementPermission.FullAdmin))
            return StatusCode(StatusCodes.Status403Forbidden);

        var csv = ticket.Format == AuditExportFormat.Csv;
        Response.ContentType = csv ? "text/csv; charset=utf-8" : "application/x-ndjson; charset=utf-8";
        Response.Headers[HeaderNames.ContentDisposition] =
            $"attachment; filename=\"kaimo-audit-{DateTime.UtcNow:yyyyMMddTHHmmssZ}.{(csv ? "csv" : "jsonl")}\"";
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";

        // The BOM makes Excel read the file as UTF-8.
        await using var writer = new StreamWriter(Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: csv), leaveOpen: true);
        if (csv)
            await writer.WriteAsync(CsvHeader);

        AuditCursor? cursor = null;
        while (true)
        {
            var page = await store.QueryAsync(ticket.Query, cursor, PageSize, cancellationToken);
            foreach (var entry in page)
                await writer.WriteAsync(csv ? CsvLine(entry) : JsonSerializer.Serialize(entry, Json) + "\n");
            if (page.Count < PageSize)
                return new EmptyResult();
            cursor = AuditCursor.After(page[^1]);
        }
    }

    private static string CsvLine(AuditEntry entry) => string.Join(',', new[]
    {
        DateTime.SpecifyKind(entry.AtUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        entry.ActorName, entry.ActorUserId?.ToString(), entry.Channel?.ToString(), entry.Action.ToString(),
        entry.TargetType.ToString(), entry.TargetId, entry.TargetName, entry.Before, entry.After, entry.CorrelationId?.ToString(),
    }.Select(CsvField)) + "\r\n";

    // File and user names come from clients: a leading apostrophe keeps spreadsheets from
    // running a cell as a formula.
    private static string CsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var prefix = value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" : "";
        return $"\"{prefix}{value.Replace("\"", "\"\"")}\"";
    }
}
