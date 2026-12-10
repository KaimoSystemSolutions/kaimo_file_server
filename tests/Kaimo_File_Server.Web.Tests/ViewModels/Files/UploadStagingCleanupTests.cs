using Kaimo_File_Server.Web.Components.ViewModels;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Files;

/// <summary>
/// Staged upload conflicts belong to a live circuit, so whatever a crashed process left in
/// the staging folder is removed at the next start.
/// </summary>
public sealed class UploadStagingCleanupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kaimo-staging-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void DeleteStagedLeftovers_RemovesEveryStagedFile()
    {
        File.WriteAllText(Path.Combine(_root, "a.upload"), "x");
        File.WriteAllText(Path.Combine(_root, "b.upload"), "y");

        FileBrowserViewModel.DeleteStagedLeftovers(_root);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void DeleteStagedLeftovers_MissingFolder_DoesNotThrow()
    {
        FileBrowserViewModel.DeleteStagedLeftovers(Path.Combine(_root, "missing"));
    }

    [Fact]
    public void StagingRootFor_LivesBelowApplicationData()
    {
        Assert.Equal(
            Path.Combine(_root, ".kaimo-upload-conflicts"),
            FileBrowserViewModel.StagingRootFor(_root));
    }
}
