using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Web.Components.ViewModels;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Files;

/// <summary>What the file browser writes to a virtual share, in the audit log.</summary>
public sealed partial class RemoteCloudAccessCacheReloadTests
{
    [Fact]
    public async Task Writes_AreRecorded()
    {
        _remote.Setup(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => new MemoryStream([1]));
        _remote.Setup(x => x.ListAsync("Docs/Sub", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteStorageItem("in.txt", "Docs/Sub/in.txt", false, 1, null)]);
        IFileBrowserViewModel viewModel = NewViewModel();
        await viewModel.LoadShareAsync(_share.Id.ToString(), "Docs");
        var folder = new FileMetadata { Path = "Docs/Sub", Name = "Sub", IsDirectory = true, Acl = [] };

        await viewModel.CreateFolderAsync("New");
        await viewModel.CreateFolderAtAsync("Docs/New2", viewModel.CaptureOperationTarget());
        await viewModel.EnsureFolderAsync("Up/Deep");
        await viewModel.RenameAsync(RemoteItem("Docs/x.txt"), "y.txt");
        await viewModel.MoveAsync(RemoteItem("Docs/y.txt"), "Other");
        await viewModel.CopyAsync(folder, "Other/Sub", default);
        await viewModel.DeleteAsync(folder);

        Assert.Equal(
        [
            "Created Remote/Docs/New/", "Created Remote/Docs/New2/", "Created Remote/Docs/Up/", "Created Remote/Docs/Up/Deep/",
            "Renamed Remote/Docs/x.txt -> Remote/Docs/y.txt", "Moved Remote/Docs/y.txt -> Remote/Other/y.txt",
            "Created Remote/Other/Sub/", "Created Remote/Other/Sub/in.txt", "Deleted Remote/Docs/Sub/",
        ], _audit.Lines);
        Assert.All(_audit.Entries, e => Assert.Equal((_share.Id.ToString(), "alice"), (e.TargetId, e.ActorName)));
    }

    /// <summary>Whether a file is new comes from one listing per folder, however many files are uploaded.</summary>
    [Fact]
    public async Task Uploads_AreCreatedOrChanged_WithOneListingPerFolder()
    {
        foreach (var folder in new[] { "Docs", "Docs/Sub" })
            _remote.Setup(x => x.ListAsync(folder, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                _listCalls[folder] = _listCalls.GetValueOrDefault(folder) + 1;
                return [new RemoteStorageItem("old.txt", folder + "/old.txt", false, 1, null)];
            });
        IFileBrowserViewModel viewModel = NewViewModel();
        await viewModel.LoadShareAsync(_share.Id.ToString(), "Docs");

        foreach (var name in new[] { "new.txt", "old.txt", "new.txt" })
            await viewModel.UploadFileAsync(name, new MemoryStream([1]));
        await viewModel.UploadFileAsync("old.txt", new MemoryStream([1]), relativeDir: "Sub");
        await viewModel.UploadFileAsync("new.txt", new MemoryStream([1]), relativeDir: "Sub");

        Assert.Equal(
        [
            "Created Remote/Docs/new.txt", "Changed Remote/Docs/old.txt", "Changed Remote/Docs/new.txt",
            "Changed Remote/Docs/Sub/old.txt", "Created Remote/Docs/Sub/new.txt",
        ], _audit.Lines);
        Assert.Equal((1, 1), (_listCalls["Docs"], _listCalls["Docs/Sub"]));
    }

    [Fact]
    public async Task FailedWrite_IsNotRecorded_AndAFailedListingDoesNotStopAnUpload()
    {
        IFileBrowserViewModel viewModel = NewViewModel();
        await viewModel.LoadShareAsync(_share.Id.ToString(), "Docs");
        _remote.Setup(x => x.DeleteAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        await viewModel.DeleteAsync(RemoteItem("Docs/x.txt"));
        Assert.Empty(_audit.Entries);

        _remote.Setup(x => x.ListAsync("Docs/Sub", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        var result = await viewModel.UploadFileAsync("n.txt", new MemoryStream([1]), relativeDir: "Sub");

        Assert.True(result.Success);
        Assert.Equal(["Created Remote/Docs/Sub/n.txt"], _audit.Lines);
    }

    [Fact]
    public async Task PinnedDelete_IsRecordedInTheShareItStartedIn()
    {
        var other = OtherShare();
        IFileBrowserViewModel viewModel = NewViewModel(other);
        await viewModel.LoadShareAsync(_share.Id.ToString(), "Docs");
        var target = viewModel.CaptureOperationTarget();
        await viewModel.LoadShareAsync(other.Id.ToString(), "Docs");

        await viewModel.DeleteAsync(RemoteItem("Docs/x.txt"), target);

        Assert.Equal(["Deleted Remote/Docs/x.txt"], _audit.Lines);
    }

    [Fact]
    public async Task PartialDelete_IsRecordedAsSuch()
    {
        IFileBrowserViewModel viewModel = NewViewModel();
        await viewModel.LoadShareAsync(_share.Id.ToString(), "Docs");
        var failure = new IOException();
        PartialChange.Mark(failure);
        _remote.Setup(x => x.DeleteAsync(It.IsAny<string>(), true, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var result = await viewModel.DeleteAsync(new FileMetadata { Path = "Docs/Sub", Name = "Sub", IsDirectory = true, Acl = [] });

        Assert.False(result.Success);
        Assert.Equal(["DeletedPartly Remote/Docs/Sub/"], _audit.Lines);
    }

    [Fact]
    public async Task ExistingFolder_IsNotRecordedAsCreated()
    {
        _remote.Setup(x => x.ListAsync("Docs", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteStorageItem("Old", "Docs/Old", true, null, null)]);
        IFileBrowserViewModel viewModel = NewViewModel();
        await viewModel.LoadShareAsync(_share.Id.ToString(), "Docs");

        await viewModel.CreateFolderAsync("Old");
        await viewModel.CreateFolderAsync("New");

        Assert.Equal(["Created Remote/Docs/New/"], _audit.Lines);
    }
}
