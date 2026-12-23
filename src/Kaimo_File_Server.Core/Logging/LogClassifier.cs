using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Core.Logging;

/// <summary>
/// Derives the area of a log line and whether it is background noise from what every line
/// already carries: category, event id and level. It runs only when the archive is read, so
/// logging itself pays nothing and lines written by older versions are classified as well.
/// </summary>
public static class LogClassifier
{
    // "Kaimo_File_Server." (one legacy namespace spells it "Kaimo_File_server."). Cut off before
    // matching because the product name itself contains "File".
    private const string ProductPrefix = "Kaimo_File_Server.";
    private const string SambaCategory = "Samba";

    // First match wins, so the order resolves overlaps: "ExternalStorage.Smb" is a remote server
    // (Sync) and not our SMB service, "FilenameSearchService" is Search and not Files.
    private static readonly (LogArea Area, string[] Terms)[] Rules =
    [
        (LogArea.Backup, ["Backup", "Restic"]),
        (LogArea.Sync, ["Sync", "ExternalStorage", "CloudAccess", "CloudToLocal", "ClientDevice", "StorageConnection"]),
        (LogArea.Smb, ["Smb", "Samba"]),
        (LogArea.Search, ["Search"]),
        (LogArea.Permissions, ["Acl", "Department", "ShareLink", "FileServiceAccess", "Permission"]),
        (LogArea.Accounts, ["User", "Login", "Auth", "Jwt", "Token", "SecondFactor", "Security", "Identity", "AccessSettings"]),
        (LogArea.Files, ["File", "Share", "Storage", "RecycleBin", "Version", "Home", "WebDav", "Browse", "Upload"]),
    ];

    /// <summary>The first and last line of every sync run, backup run and connection test.</summary>
    public static readonly IReadOnlyCollection<int> RunBoundaryEvents =
    [
        LogEvents.SyncRunStarted.Id, LogEvents.SyncRunFinished.Id,
        LogEvents.BackupRunStarted.Id, LogEvents.BackupRunFinished.Id,
        LogEvents.ConnectionTestFinished.Id, LogEvents.ConnectionTestFailed.Id,
    ];

    public static LogArea AreaOf(string category)
    {
        if (category == SambaCategory)
            return LogArea.Smb;
        if (!IsKaimo(category))
            return LogArea.System;
        var name = category.AsSpan(ProductPrefix.Length);
        foreach (var (area, terms) in Rules)
            foreach (var term in terms)
                if (name.Contains(term, StringComparison.Ordinal))
                    return area;
        return LogArea.System;
    }

    /// <summary>
    /// Whether a line is noise for everyone who is not debugging: Information of frameworks and of
    /// Samba, and Kaimo events marked as routine in the log catalog. Warnings and errors never are.
    /// </summary>
    public static bool IsBackground(LogLevel level, ReadOnlySpan<char> category, int eventId)
        => level < LogLevel.Warning
           && (!IsKaimo(category)
               // Framework base classes log under the derived Kaimo type with their own small ids;
               // the catalog starts at 1000 and uncatalogued Kaimo lines carry 0.
               || eventId is > 0 and < 1000
               || LogEvents.Routine.Contains(eventId));

    private static bool IsKaimo(ReadOnlySpan<char> category)
        => category.StartsWith(ProductPrefix, StringComparison.OrdinalIgnoreCase);
}
