namespace Kaimo_File_Server.Web.Services.Downloads;

/// <summary>File formats of the audit export.</summary>
public enum AuditExportFormat
{
    /// <summary>For spreadsheets: quoted, UTF-8 with BOM, cells that look like formulas defused.</summary>
    Csv,

    /// <summary>One JSON object per line, with the values exactly as stored.</summary>
    JsonLines,
}
