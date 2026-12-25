namespace Kaimo_File_Server.Web.Services.Uploads;

/// <summary>
/// The content of a file picked in the browser, read on the circuit but transferred by a plain HTTP
/// request. Blazor itself sends a file in 50 KB messages with a round trip every few messages, which
/// limits it to about 20 MB/s even on a fast network. All checks stay with the reader on the circuit;
/// only the source of the bytes differs.
/// </summary>
/// <remarks>
/// The first read issues a ticket and has the browser post the file. The endpoint hands over the
/// request body (<see cref="ReceiveAsync"/>) and keeps the request open until this stream is disposed.
/// When the browser call ends without a request having arrived (for example because a proxy limits the
/// body size), the file is read over the circuit instead.
/// </remarks>
/// <param name="size">Size of the file; fewer or more bytes are an error.</param>
/// <param name="send">Has the browser post the file with the given ticket; ends with the request.</param>
/// <param name="openFallback">Opens the file over the circuit.</param>
public sealed class HttpUploadStream(
    HttpUploadTicketStore tickets, long size, Func<string, Task> send, Func<Stream> openFallback) : Stream
{
    private readonly TaskCompletionSource<Stream> _body = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Stream? _source;
    private Stream? _fallback;
    private string? _ticket;
    private long _position;

    /// <summary>
    /// Called by the endpoint: provides the request body and waits until it is no longer read.
    /// Returns whether the whole file was taken from it.
    /// </summary>
    public async Task<bool> ReceiveAsync(Stream body)
    {
        if (!_body.TrySetResult(body)) return false;
        await _finished.Task;
        return _position == size;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _source ??= await OpenAsync(cancellationToken);

        var read = await _source.ReadAsync(buffer, cancellationToken);
        _position += read;
        if (_position > size)
            throw new IOException($"The upload exceeds its announced size of {size} bytes.");
        if (read == 0 && buffer.Length > 0 && _position < size)
            throw new EndOfStreamException($"The upload ended after {_position} of {size} bytes.");
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private async Task<Stream> OpenAsync(CancellationToken cancellationToken)
    {
        _ticket = tickets.Issue(this);
        await Task.WhenAny(_body.Task, send(_ticket)).WaitAsync(cancellationToken);

        if (!_body.TrySetCanceled(CancellationToken.None))
            return await _body.Task;

        // The browser call ended without a request; a late one is refused.
        tickets.TryConsume(_ticket, out _);
        return _fallback = openFallback();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_ticket is not null) tickets.TryConsume(_ticket, out _);
            _body.TrySetCanceled();
            _finished.TrySetResult();
            _fallback?.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => size;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
