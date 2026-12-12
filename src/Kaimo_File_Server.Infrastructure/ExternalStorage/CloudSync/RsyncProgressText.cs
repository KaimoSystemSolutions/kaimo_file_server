using System.Globalization;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.Notifications;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

/// <summary>
/// Renders a native transfer snapshot as the one-line job detail, localized with the culture of
/// the thread that runs the sync (as the item-level sync engine does).
/// </summary>
internal static class RsyncProgressText
{
    // The path comes from the remote side; rsync escapes control characters, the length is ours to bound.
    private const int MaximumPathLength = 60;

    public static string Format(OptimizedSyncProgress progress, OptimizedSyncDirection direction)
    {
        if (progress.CurrentPath is null)
            return progress.ItemsTotal is null
                ? Text("Web_Jobs_CloudSync_Comparing", "Comparing files…")
                : string.Format(Text("Web_Jobs_Rsync_Comparing", "Comparing files… Checked: {0}"), Checked(progress));

        // Line 1 names the file, line 2 the figures (the job menu wraps the detail at line breaks).
        string action = string.Format(
            direction == OptimizedSyncDirection.Pull
                ? Text("Web_Jobs_CloudSync_Downloading", "Downloading {0}")
                : Text("Web_Jobs_CloudSync_Uploading", "Uploading {0}"),
            Shorten(progress.CurrentPath));
        string size = NotificationEvents.FormatSize(progress.BytesTransferred);
        string rate = NotificationEvents.FormatSize(progress.BytesPerSecond);
        // Until rsync finishes its first file it reports neither counters nor a total.
        string figures = progress.ItemsTotal is null
            ? string.Format(Text("Web_Jobs_Rsync_SizeRate", "{0} at {1}/s"), size, rate)
            : string.Format(
                Text("Web_Jobs_Rsync_Transfer", "{0} checked, {1} transferred ({2} at {3}/s)"),
                Checked(progress), Number(progress.FilesTransferred), size, rate);
        if (progress.Remaining is { } remaining)
            figures += ", " + string.Format(Text("Web_Jobs_Rsync_Remaining", "about {0} left"), Duration(remaining));
        return action + "\n" + figures;
    }

    private static string Checked(OptimizedSyncProgress progress)
        => progress.ItemsTotal is { } total
            ? string.Format(
                Text("Web_Jobs_Rsync_CheckedOf", "{0} of {1}"),
                Number(progress.ItemsChecked),
                // A provisional total still grows while rsync discovers entries.
                (progress.TotalIsFinal ? "" : "~") + Number(total))
            : Number(progress.ItemsChecked);

    private static string Shorten(string path)
        => path.Length <= MaximumPathLength ? path : "…" + path[^(MaximumPathLength - 1)..];

    private static string Number(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static string Duration(TimeSpan value)
        => string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}");

    private static string Text(string key, string fallback)
        => Resources.ResourceManager.GetString(key) ?? fallback;
}
