using Kaimo_File_Server.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Web.Components.ViewModels;

// Download links for the scopes of the download dialog.
public sealed partial class LogViewerViewModel
{
    public bool CanDownload(LogDownloadScope scope) => scope switch
    {
        LogDownloadScope.View => SelectedSources.Count > 0,
        LogDownloadScope.Object => SelectedObject is not null,
        _ => Sources.Count > 0
    };

    // format: "log" for the human-readable text export, otherwise raw NDJSON.
    // byTime: one time order across all services, otherwise service by service.
    public string CreateDownloadUrl(
        string baseUri, string format, LogDownloadScope scope = LogDownloadScope.View, bool byTime = false)
    {
        if (!IsAuthorized || !CanDownload(scope))
            return "";
        var query = CreateDownloadQuery(scope) with { OrderByTime = byTime };
        var token = Uri.EscapeDataString(downloadTokens.Protect(query, _actorId));
        return $"{baseUri.TrimEnd('/')}/api/system-logs/download?token={token}&format={Uri.EscapeDataString(format)}";
    }

    private LogArchiveQuery CreateDownloadQuery(LogDownloadScope scope)
    {
        var query = scope == LogDownloadScope.View
            ? CreateQuery()
            : new LogArchiveQuery(
                Sources,
                LogLevel.Trace,
                UtcDate: FilterDateUtc,
                DateZoneId: DateZoneId,
                UtcDateTo: LastDay,
                Context: scope == LogDownloadScope.Object ? CreateContext() : null);

        // A run is downloaded completely, also where it leaves the date range. All days are searched for
        // its id, because the run list does not know the real start of a run that took several days.
        return scope == LogDownloadScope.Object && SelectedRun is not null
            ? query with { UtcDate = null, UtcDateTo = null }
            : query;
    }
}
