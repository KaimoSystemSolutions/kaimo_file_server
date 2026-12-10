using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Storage;

/// <summary>
/// Every Web, REST, WebDAV, sync and upload-link write goes through
/// <see cref="FileSystemStorage"/>, so the free-space reserve is enforced there once.
/// </summary>
public partial class FileSystemStorageTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private FileSystemStorage StorageWithFreeSpace(Func<long> free)
    {
        var services = new ServiceCollection()
            .AddSingleton(new DiskSpaceGuard(_ => (free(), 1000 * GiB), new FrozenClock()))
            .BuildServiceProvider();
        return new FileSystemStorage(_testRoot, Guid.NewGuid(), services);
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task WriteAsync_ReserveReached_RefusesAndKeepsTheExistingFile()
    {
        var target = Path.Combine(_testRoot, "keep.txt");
        await File.WriteAllBytesAsync(target, [9]);
        var storage = StorageWithFreeSpace(() => 10 * GiB);

        await Assert.ThrowsAsync<InsufficientStorageException>(
            () => storage.WriteAsync("keep.txt", new MemoryStream([1, 2, 3])));

        Assert.Equal([9], await File.ReadAllBytesAsync(target));
        Assert.Single(Directory.EnumerateFileSystemEntries(_testRoot)); // no temp file left
    }

    [Fact]
    public async Task WriteAsync_KnownLengthBeyondReserve_IsRefusedBeforeWriting()
    {
        // 60 GiB free, 50 GiB reserve: a seekable 11 GiB body would cross it.
        var storage = StorageWithFreeSpace(() => 60 * GiB);
        var body = new FakeLengthStream(11 * GiB);

        await Assert.ThrowsAsync<InsufficientStorageException>(
            () => storage.WriteAsync("big.bin", body));

        Assert.False(body.WasRead);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_testRoot));
    }

    [Fact]
    public async Task WriteAsync_EnoughSpace_Writes()
    {
        var storage = StorageWithFreeSpace(() => 500 * GiB);

        await storage.WriteAsync("ok.txt", new MemoryStream([1, 2, 3]));

        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(Path.Combine(_testRoot, "ok.txt")));
    }

    [Fact]
    public async Task WriteAsync_DiskFillsDuringAStream_AbortsAndRemovesTheTempFile()
    {
        // An unknown-length body (REST/WebDAV request) is checked again while it streams.
        var free = 500 * GiB;
        var storage = StorageWithFreeSpace(() => free);
        var body = new CallbackStream(totalBytes: 200L * 1024 * 1024, onRead: read =>
        {
            if (read > 100L * 1024 * 1024) free = 10 * GiB;
        });

        await Assert.ThrowsAsync<InsufficientStorageException>(
            () => storage.WriteAsync("stream.bin", body));

        Assert.Empty(Directory.EnumerateFileSystemEntries(_testRoot));
    }

    [Fact]
    public async Task WriteAsync_ContentCallback_DiskFillsDuringTheWrite_AbortsAndRemovesTheTempFile()
    {
        // Cloud-sync pulls hand over a callback instead of a stream; they are re-checked too.
        var free = 500 * GiB;
        var storage = StorageWithFreeSpace(() => free);
        var chunk = new byte[1024 * 1024];

        await Assert.ThrowsAsync<InsufficientStorageException>(() => storage.WriteAsync("pull.bin", async (file, ct) =>
        {
            for (var written = 0; written < 200; written++)
            {
                if (written == 100) free = 10 * GiB;
                await file.WriteAsync(chunk, ct);
            }
        }));

        Assert.Empty(Directory.EnumerateFileSystemEntries(_testRoot));
    }

    [Fact]
    public async Task ArchiveAsync_ReserveReached_RefusesAndLeavesNoArchive()
    {
        await File.WriteAllTextAsync(Path.Combine(_testRoot, "a.txt"), "x");
        var storage = StorageWithFreeSpace(() => 10 * GiB);

        await Assert.ThrowsAsync<InsufficientStorageException>(
            () => storage.ArchiveAsync(["a.txt"], "a.zip", ".zip"));

        Assert.False(File.Exists(Path.Combine(_testRoot, "a.zip")));
    }

    [Fact]
    public async Task UnzipAsync_ReserveReached_RefusesBeforeExtracting()
    {
        await CreateZipAsync("in.zip", entryBytes: 1);
        var storage = StorageWithFreeSpace(() => 10 * GiB);

        await Assert.ThrowsAsync<InsufficientStorageException>(() => storage.UnzipAsync("in.zip", "out"));

        Assert.False(Directory.Exists(Path.Combine(_testRoot, "out")));
    }

    [Fact]
    public async Task UnzipAsync_UncompressedSizeBeyondReserve_IsRefused()
    {
        // 1 KiB above the 50 GiB reserve: a 4 KiB entry (a few bytes compressed) would cross it.
        await CreateZipAsync("in.zip", entryBytes: 4096);
        var storage = StorageWithFreeSpace(() => 50 * GiB + 1024);

        await Assert.ThrowsAsync<InsufficientStorageException>(() => storage.UnzipAsync("in.zip", "out"));

        Assert.False(Directory.Exists(Path.Combine(_testRoot, "out")));
    }

    [Fact]
    public async Task UnzipAsync_EnoughSpace_Extracts()
    {
        await CreateZipAsync("in.zip", entryBytes: 4096);
        var storage = StorageWithFreeSpace(() => 500 * GiB);

        await storage.UnzipAsync("in.zip", "out");

        Assert.Equal(4096, new FileInfo(Path.Combine(_testRoot, "out", "zeros.bin")).Length);
    }

    private async Task CreateZipAsync(string name, int entryBytes)
    {
        await using var file = File.Create(Path.Combine(_testRoot, name));
        using var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create);
        await using var entry = zip.CreateEntry("zeros.bin").Open();
        await entry.WriteAsync(new byte[entryBytes]);
    }

    /// <summary>Claims a length without holding the bytes.</summary>
    private sealed class FakeLengthStream(long length) : Stream
    {
        public bool WasRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count) { WasRead = true; return 0; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A non-seekable body of zeros that reports how much has been read.</summary>
    private sealed class CallbackStream(long totalBytes, Action<long> onRead) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, totalBytes - _read);
            Array.Clear(buffer, offset, n);
            _read += n;
            onRead(_read);
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
