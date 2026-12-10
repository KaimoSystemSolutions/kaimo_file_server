namespace Kaimo_File_Server.Core.Storage;

/// <summary>
/// Write-side wrapper that asks <see cref="DiskSpaceGuard"/> again (uncached) every
/// <see cref="RecheckBytes"/> written, so one long write of unknown size cannot run the volume
/// past the free-space reserve. Throws <see cref="InsufficientStorageException"/>; the caller
/// removes the partial file. Everything else is passed through to the inner stream.
/// </summary>
public sealed class ReserveCheckingStream(Stream inner, DiskSpaceGuard guard, string volumePath) : Stream
{
    public const long RecheckBytes = 64L * 1024 * 1024;

    private long _sinceCheck;

    private void Count(int bytes)
    {
        _sinceCheck += bytes;
        if (_sinceCheck < RecheckBytes) return;
        _sinceCheck = 0;
        guard.EnsureRoomFor(volumePath, 0, fresh: true);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        Count(count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        Count(buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken);
        Count(buffer.Length);
    }

    public override void WriteByte(byte value)
    {
        inner.WriteByte(value);
        Count(1);
    }

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => inner.Read(buffer);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => inner.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await base.DisposeAsync();
    }
}
