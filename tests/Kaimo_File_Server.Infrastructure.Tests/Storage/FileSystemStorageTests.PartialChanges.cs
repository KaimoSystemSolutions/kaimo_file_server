using System.IO.Compression;
using System.Text;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Tests.Common;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Storage;

/// <summary>A failure tells whether content was changed before it, so that the audit log can record it.</summary>
public partial class FileSystemStorageTests
{
    private string Folder(string name, params string[] files)
    {
        var folder = Path.Combine(_testRoot, name);
        foreach (var file in files)
        {
            var path = Path.Combine(folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
        return folder;
    }

    [Fact]
    public async Task DeleteAsync_ThatLeavesPartOfAFolder_MarksTheFailure()
    {
        var folder = Folder("dir", "a.txt", "sub/b.txt", "locked/c.txt");
        using var undeletable = Undeletable.File(Path.Combine(folder, "locked", "c.txt"));

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => _sut.DeleteAsync("dir"));

        Assert.True(PartialChange.IsMarked(failure));
        Assert.False(File.Exists(Path.Combine(folder, "a.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "locked", "c.txt")));
    }

    [Fact]
    public async Task DeleteAsync_ThatChangedNothing_DoesNotMarkTheFailure()
    {
        var folder = Folder("dir", "locked/c.txt");
        using var undeletable = Undeletable.File(Path.Combine(folder, "locked", "c.txt"));

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => _sut.DeleteAsync("dir"));

        Assert.False(PartialChange.IsMarked(failure));
    }

    [Fact]
    public async Task UnzipAsync_OfADamagedArchive_MarksTheFailure_WhenFilesWereExtracted()
    {
        var zip = Path.Combine(_testRoot, "in.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            foreach (var name in new[] { "good.txt", "bad.txt" })
                using (var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.NoCompression).Open()))
                    writer.Write("content of " + name);
        var bytes = File.ReadAllBytes(zip);
        bytes[bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes("content of bad.txt"))] ^= 0xFF;
        File.WriteAllBytes(zip, bytes);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => _sut.UnzipAsync("in.zip", "out"));

        Assert.True(PartialChange.IsMarked(failure));
        Assert.True(File.Exists(Path.Combine(_testRoot, "out", "good.txt")));
    }

    [Fact]
    public async Task UnzipAsync_OfSomethingElse_DoesNotMarkTheFailure()
    {
        File.WriteAllText(Path.Combine(_testRoot, "in.zip"), "no archive");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => _sut.UnzipAsync("in.zip", "out"));

        Assert.False(PartialChange.IsMarked(failure));
    }
}
