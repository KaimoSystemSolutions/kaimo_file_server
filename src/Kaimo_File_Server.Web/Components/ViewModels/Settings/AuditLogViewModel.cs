using System.Globalization;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Time;
using Kaimo_File_Server.Web.Services.Downloads;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.AspNetCore.Components.Authorization;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// Backs the "Audit log" settings tab: the filtered, paged list, its export and the retention.
/// Only for Global admins, re-checked on every load and save: a delegated settings manager must
/// neither read who did what nor shorten how long it is kept.
/// </summary>
public sealed class AuditLogViewModel(
    AuditLogStore store,
    AuditLog auditLog,
    AuditDownloadTicketStore tickets,
    AuthenticationStateProvider authState,
    IUserContextFactory userContextFactory,
    IManagementAuthService mgmtAuth,
    IConfigRepository config,
    ILogger<AuditLogViewModel> logger,
    ToastService? toasts = null)
{
    public const int PageSize = 50;
    private const int DefaultPeriodDays = 30;

    // Start of every page up to the current one; the first page starts at the top (null).
    private List<AuditCursor?> _pageStarts = [null];
    private AuditCursor? _nextPageStart;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private UserContext? _actor;
    // Only the latest of several overlapping queries may set the list.
    private int _queryVersion;

    public bool IsLoading { get; private set; }
    public bool IsAuthorized { get; private set; }
    public string? ErrorMessage { get; private set; }

    /// <summary>The rows of the page; similar file operations share one.</summary>
    public IReadOnlyList<AuditGroup> Groups { get; private set; } = [];
    public int CurrentPage => _pageStarts.Count;
    public bool HasPreviousPage => CurrentPage > 1;
    public bool HasNextPage => _nextPageStart is not null;

    // ── Filters (both days inclusive, in the viewer's time zone; null = open) ──

    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public string Actor { get; set; } = "";
    public string Target { get; set; } = "";
    public AuditAction? Action { get; set; }
    public AuditTargetType? TargetType { get; set; }

    // ── Retention ──

    /// <summary>Days an entry is kept; 0 keeps everything.</summary>
    public int RetentionDays { get; set; } = AuditRetentionService.DefaultDays;

    /// <summary>The stored value has been read; until then the field is locked.</summary>
    public bool RetentionLoaded { get; private set; }

    private FormBaseline<int>? _retentionBaseline;
    public FormBaseline<int> RetentionBaseline => _retentionBaseline ??= new(() => RetentionDays, days => RetentionDays = days);

    public string? RetentionError => RetentionDays is >= 0 and <= AuditRetentionService.MaxDays
        ? null
        : string.Format(R("Web_Audit_Retention_Range"), AuditRetentionService.MaxDays);

    /// <summary>Opens the tab with the entries of the last days.</summary>
    public async Task InitializeAsync(TimeZoneInfo zone)
    {
        _zone = zone;
        From = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone)).AddDays(1 - DefaultPeriodDays);
        (To, Actor, Target, Action, TargetType) = (null, "", "", null, null);
        (_actor, RetentionLoaded) = (null, false);
        await RefreshAsync();
    }

    /// <summary>
    /// Checks the right and loads what the tab needs once. Part of every load, so a refresh makes
    /// up for an opening that failed.
    /// </summary>
    private async Task<bool> OpenAsync()
    {
        if (_actor is null)
        {
            var name = (await authState.GetAuthenticationStateAsync()).User.Identity?.Name;
            _actor = string.IsNullOrEmpty(name) ? null : await userContextFactory.CreateByUsernameAsync(name);
        }
        if (!await HasPermissionAsync())
            return false;
        if (!RetentionLoaded)
        {
            var days = await config.GetFreshAsync(AuditRetentionService.ConfigKey, AuditRetentionService.DefaultDays);
            // An overlapping load may have been faster, and the user may be editing already.
            if (!RetentionLoaded)
            {
                RetentionDays = days;
                RetentionBaseline.MarkSaved();
                RetentionLoaded = true;
            }
        }
        return true;
    }

    /// <summary>Applies the filters and returns to the first page.</summary>
    public Task RefreshAsync() => LoadAsync([null]);

    public Task NextPageAsync()
        => HasNextPage ? LoadAsync([.. _pageStarts, _nextPageStart]) : Task.CompletedTask;

    public Task PreviousPageAsync()
        => HasPreviousPage ? LoadAsync(_pageStarts[..^1]) : Task.CompletedTask;

    private async Task LoadAsync(List<AuditCursor?> pageStarts)
    {
        var version = ++_queryVersion;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var authorized = await OpenAsync();
            var page = authorized ? await store.QueryGroupsAsync(CreateQuery(), pageStarts[^1], PageSize) : new AuditGroupPage([], null);
            if (version != _queryVersion)
                return;
            IsAuthorized = authorized;
            _pageStarts = pageStarts;
            (Groups, _nextPageStart) = (page.Groups, page.Next);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the audit log");
            if (version == _queryVersion)
                ErrorMessage = R("Web_Audit_LoadFailed");
        }
        finally
        {
            if (version == _queryVersion)
                IsLoading = false;
        }
    }

    /// <summary>One-time link to a file with every entry the filters match, or "" without permission.</summary>
    public string CreateExportUrl(string baseUri, AuditExportFormat format)
        => IsAuthorized && _actor is not null
            ? $"{baseUri.TrimEnd('/')}/api/audit-log/download?token={tickets.Issue(new AuditDownloadTicket(CreateQuery(), _actor.User.Id, format))}"
            : "";

    /// <summary>What to confirm before saving: a shorter retention deletes entries for good.</summary>
    public IReadOnlyList<string> RetentionWarnings()
    {
        var stored = RetentionBaseline.Saved;
        return RetentionDays > 0 && (stored <= 0 || RetentionDays < stored)
            ? [string.Format(R("Web_Audit_Retention_Warning"), RetentionDays)]
            : [];
    }

    public async Task SaveRetentionAsync()
    {
        if (!await HasPermissionAsync())
        {
            toasts?.Show(R("Web_Settings_NoPermissionChange"), ToastType.Error);
            return;
        }
        if (RetentionError is not null)
            return;

        try
        {
            var before = await config.GetFreshAsync(AuditRetentionService.ConfigKey, AuditRetentionService.DefaultDays);
            await config.SetAsync(AuditRetentionService.ConfigKey, RetentionDays);
            RetentionBaseline.MarkSaved();
            auditLog.Record(new AuditEntry
            {
                ActorUserId = _actor!.User.Id,
                ActorName = _actor.User.Username,
                Channel = SecurityChannel.Web,
                Action = AuditAction.AuditRetentionChanged,
                TargetType = AuditTargetType.Setting,
                TargetId = AuditRetentionService.ConfigKey,
                TargetName = AuditRetentionService.ConfigKey,
                Before = before.ToString(CultureInfo.InvariantCulture),
                After = RetentionDays.ToString(CultureInfo.InvariantCulture),
            });
        }
        catch (Exception ex)
        {
            if (ex is not ReadOnlyDemoException)
                logger.LogError(ex, "Failed to save the audit log retention");
            toasts?.Show(R(ex is ReadOnlyDemoException ? "Web_Demo_ReadOnlyNotice" : "Web_Error_SaveFailed"), ToastType.Error);
            return;
        }
        toasts?.Show(R("Web_ChangesSaved"), ToastType.Success);

        try
        {
            await auditLog.FlushAsync();
        }
        catch (Exception ex)
        {
            // The entry is back in the queue and its writer retries; only this list misses it for now.
            logger.LogWarning(ex, "The changed audit log retention is not in the audit log yet");
        }
        await RefreshAsync();
    }

    private AuditLogQuery CreateQuery()
    {
        var (from, to) = From > To ? (To, From) : (From, To);
        return new AuditLogQuery(
            from is { } first ? StartOfDay(first) : null,
            to is { } last && last < DateOnly.MaxValue ? StartOfDay(last.AddDays(1)) : null,
            Actor, Target, Action, TargetType);
    }

    private DateTime StartOfDay(DateOnly day) => WallClock.ToUtc(day.ToDateTime(TimeOnly.MinValue), _zone);

    private async Task<bool> HasPermissionAsync()
        => _actor is not null && await mgmtAuth.HasGlobalPermissionAsync(_actor, ManagementPermission.FullAdmin);

    private static string R(string key) => Resources.ResourceManager.GetString(key) ?? key;
}
