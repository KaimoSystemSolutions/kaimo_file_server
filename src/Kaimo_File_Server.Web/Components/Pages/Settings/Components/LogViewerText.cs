using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Web.Components.Pages.Settings.Components;

/// <summary>Wording shared by the log list, its filter panel and the filter chips.</summary>
internal static class LogViewerText
{
    public static string Area(LogArea area)
        => Resources.ResourceManager.GetString($"Web_Settings_LogViewer_Area_{area}") ?? area.ToString();

    public static string Level(LogLevel level) => level switch
    {
        LogLevel.Information => Resources.Web_Settings_LogViewer_LevelInformation,
        LogLevel.Warning => Resources.Web_Settings_LogViewer_LevelWarning,
        LogLevel.Error => Resources.Web_Settings_LogViewer_LevelError,
        LogLevel.Critical => Resources.Web_Settings_LogViewer_LevelCritical,
        _ => level.ToString()
    };

    /// <summary>"2026-12-21 02:00:00, backup, Nightly": the time as in the list, then operation and target as logged.</summary>
    public static string Run(LogRunRef run, DateFormatService dates)
        => string.Join(", ", new[]
        {
            dates.ToLocal(run.StartedUtc.UtcDateTime).ToString("yyyy-MM-dd HH:mm:ss"), run.Operation, run.Target
        }.Where(part => !string.IsNullOrEmpty(part)));
}
