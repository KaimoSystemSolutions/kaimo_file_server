using Kaimo_File_Server.Web.Services.Ui;

namespace Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser;

// What a paste within one share reports when it has ended.
public partial class FileBrowser
{
    /// <summary>What ended a paste before all its items were handled.</summary>
    internal enum PasteStop { None, Cancelled, StorageFull, Error }

    /// <summary>
    /// The one closing message of a paste. <see cref="ToastType.Success"/> only when every item
    /// arrived and, for a cut, every original is gone; the caller then clears the clipboard.
    /// </summary>
    internal static (string Text, ToastType Type, string? Tooltip) PasteMessage(
        bool isCut, PasteStop stop, int pasted, IReadOnlyList<string> failed, IReadOnlyList<string> originalsKept)
    {
        if (stop != PasteStop.None)
            return stop switch
            {
                PasteStop.Cancelled => (T("Web_Transfer_Error_Cancelled"), ToastType.Info, null),
                PasteStop.StorageFull => (T("Web_Error_StorageFull"), ToastType.Error, null),
                _ => (T("Web_Transfer_Error_Failed"), ToastType.Error, null)
            };
        // Every copy exists but the cut is incomplete: the clipboard stays so it can be retried.
        if (originalsKept.Count > 0)
            return (string.Format(T("Web_Transfer_CutOriginalsKept"), originalsKept.Count),
                ToastType.Error, string.Join(Environment.NewLine, originalsKept));
        if (failed.Count == 0)
            return (T(isCut ? "Web_Transfer_CutSuccess" : "Web_Transfer_CopySuccess"), ToastType.Success, null);
        if (pasted > 0)
            return (string.Format(T("Web_Transfer_PartialFailure"), pasted, pasted + failed.Count),
                ToastType.Error, string.Join(Environment.NewLine, failed));
        return (T("Web_Transfer_Error_Failed"), ToastType.Error, null);
    }
}
