namespace Kaimo_File_Server.Web.Helpers;

public static class FormatHelper
{
    public static string FormatFileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
    };

    private static readonly string[] BinaryUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    private static readonly string[] DecimalUnits = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];

    /// <summary>The size in units of 1024 under their exact names: "1.5 GiB".</summary>
    public static string FormatBinarySize(long bytes) => Scale(bytes, 1024, BinaryUnits);

    /// <summary>
    /// A limit in both unit systems, "4 GiB (4.29 GB)", because file managers count in units of 1024
    /// or 1000 and call both GB. Below 1 KB there is no difference.
    /// </summary>
    public static string FormatExactSize(long bytes)
        => bytes < 1000 ? $"{bytes} B" : $"{FormatBinarySize(bytes)} ({Scale(bytes, 1000, DecimalUnits)})";

    private static string Scale(double value, int step, string[] units)
    {
        var unit = 0;
        for (; value >= step && unit < units.Length - 1; unit++) value /= step;
        return $"{value:0.##} {units[unit]}";
    }
}