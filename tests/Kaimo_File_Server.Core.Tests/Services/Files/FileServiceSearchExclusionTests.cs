using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Files;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Storage;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.Files;

/// <summary>Search exclusions follow renames and moves (also into the recycle bin) and go with a permanent delete.</summary>
public sealed class FileServiceSearchExclusionTests
{
    private readonly Mock<IStorageEngine> _storage = new();
    private readonly Mock<IAclService> _acl = new();
    private readonly Mock<ISearchExclusionRepository> _exclusions = new();
    private readonly Guid _shareId = Guid.NewGuid();
    private readonly UserContext _user = new(new User(Guid.NewGuid(), "T", "t", "h", "nt"), [], [], []);
    private readonly FileService _sut;

    public FileServiceSearchExclusionTests()
    {
        _acl.Setup(a => a.HasAccessAsync(It.IsAny<UserContext>(), _shareId,
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<FilePermission>()))
            .ReturnsAsync(true);
        _storage.Setup(s => s.ToAbsolutePath(It.IsAny<string>())).Returns<string>(p => "/data/" + p);
        _sut = new FileService(_storage.Object, _acl.Object, null, _shareId, searchExclusions: _exclusions.Object);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rename_rebases_exclusions(bool isDirectory)
    {
        _storage.Setup(s => s.IsDirectoryAsync("old")).ReturnsAsync(isDirectory);

        await _sut.RenameAsync("old", "new", _user);

        _exclusions.Verify(e => e.RenamePathAsync(_shareId, "old", "new"), Times.Once);
    }

    [Fact]
    public async Task Recycle_delete_moves_exclusions_into_the_bin()
    {
        _storage.Setup(s => s.IsDirectoryAsync("Team")).ReturnsAsync(true);
        _storage.Setup(s => s.MoveAsync("Team", ".RECYCLE_BIN/Team")).ReturnsAsync(".RECYCLE_BIN/Team");

        await _sut.DeleteFileAsync("Team", _user, isRecycleEnabled: true);

        _exclusions.Verify(e => e.RenamePathAsync(_shareId, "Team", ".RECYCLE_BIN/Team"), Times.Once);
        _exclusions.Verify(e => e.DeletePathAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Permanent_delete_drops_exclusions()
    {
        _storage.Setup(s => s.IsDirectoryAsync("a.txt")).ReturnsAsync(false);

        await _sut.DeleteFileAsync("a.txt", _user, isRecycleEnabled: false);

        _exclusions.Verify(e => e.DeletePathAsync(_shareId, "a.txt"), Times.Once);
    }

    [Fact]
    public async Task A_failing_exclusion_update_does_not_block_the_rename()
    {
        _storage.Setup(s => s.IsDirectoryAsync("old")).ReturnsAsync(false);
        _exclusions.Setup(e => e.RenamePathAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("db down"));

        // The move already happened on disk; a failed side effect surfaces like every other one.
        await Record.ExceptionAsync(() => _sut.RenameAsync("old", "new", _user));

        _storage.Verify(s => s.RenameFileAsync("old", "new"), Times.Once);
    }
}
