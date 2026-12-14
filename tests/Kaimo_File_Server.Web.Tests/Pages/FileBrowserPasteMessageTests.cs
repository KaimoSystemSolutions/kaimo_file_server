using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Web.Services.Ui;
using Xunit;
using FileBrowserPage = Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.FileBrowser;
using PasteStop = Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.FileBrowser.PasteStop;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>
/// The single closing message of a paste within one share. Only a success clears the clipboard,
/// so a paste that stopped early must never be reported as one.
/// </summary>
public sealed class FileBrowserPasteMessageTests
{
    private static string T(string key) => Resources.ResourceManager.GetString(key)!;

    [Theory]
    [InlineData(true, "Web_Transfer_CutSuccess")]
    [InlineData(false, "Web_Transfer_CopySuccess")]
    public void Complete_IsASuccess(bool isCut, string key)
        => Assert.Equal((T(key), ToastType.Success, null), FileBrowserPage.PasteMessage(isCut, PasteStop.None, 2, [], []));

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void UnexpectedError_IsAFailure_AlsoWhenNoItemFailed(int pasted)
        => Assert.Equal((T("Web_Transfer_Error_Failed"), ToastType.Error, null),
            FileBrowserPage.PasteMessage(true, PasteStop.Error, pasted, [], []));

    [Fact]
    public void Cancelled_AndFullStorage_AreNamed()
    {
        Assert.Equal((T("Web_Transfer_Error_Cancelled"), ToastType.Info, null),
            FileBrowserPage.PasteMessage(true, PasteStop.Cancelled, 1, [], []));
        Assert.Equal((T("Web_Error_StorageFull"), ToastType.Error, null),
            FileBrowserPage.PasteMessage(true, PasteStop.StorageFull, 1, [], []));
    }

    [Fact]
    public void KeptOriginals_AreListed()
        => Assert.Equal((string.Format(T("Web_Transfer_CutOriginalsKept"), 1), ToastType.Error, "a.txt"),
            FileBrowserPage.PasteMessage(true, PasteStop.None, 2, [], ["a.txt"]));

    [Fact]
    public void FailedItems_AreCountedAgainstAllItems()
        => Assert.Equal((string.Format(T("Web_Transfer_PartialFailure"), 2, 3), ToastType.Error, "a.txt"),
            FileBrowserPage.PasteMessage(true, PasteStop.None, 2, ["a.txt"], []));

    [Fact]
    public void NothingPasted_IsAFailure()
        => Assert.Equal((T("Web_Transfer_Error_Failed"), ToastType.Error, null),
            FileBrowserPage.PasteMessage(false, PasteStop.None, 0, ["a.txt"], []));
}
