namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>What a log download contains. The list's 1,000 row limit applies to none of them.</summary>
public enum LogDownloadScope
{
    /// <summary>Every entry that matches the filters of the list.</summary>
    View,
    /// <summary>The whole date range without any other filter.</summary>
    Everything,
    /// <summary>All entries of the picked object, or of its picked run, from every service.</summary>
    Object
}
