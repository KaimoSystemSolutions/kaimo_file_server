using System.Text;
using Kaimo_File_Server.Web.Controllers;
using Kaimo_File_Server.Web.Services.Uploads;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services.Uploads;

/// <summary>
/// A browser file read by the circuit whose bytes arrive in a plain HTTP request
/// (<see cref="PublicUploadController"/>), with the circuit as fallback when the request never arrives.
/// </summary>
public sealed class HttpUploadStreamTests
{
    private readonly HttpUploadTicketStore _tickets = new();
    private readonly Mock<IHttpRequestLifetimeFeature> _connection = new();
    private int _fallbacks;

    private HttpUploadStream Open(long size, Func<string, Task> send, string fallback = "fallback")
        => new(_tickets, size, send, () =>
        {
            _fallbacks++;
            return new MemoryStream(Encoding.UTF8.GetBytes(fallback));
        });

    private Task<IActionResult> Post(string ticket, string body, string origin = "https://files.example")
    {
        var context = new DefaultHttpContext();
        context.Features.Set(_connection.Object);
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("files.example");
        context.Request.Headers.Origin = origin;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var controller = new PublicUploadController(_tickets, new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
        return controller.Upload(ticket);
    }

    private static async Task<string> ReadAllAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return Encoding.UTF8.GetString(copy.ToArray());
    }

    [Fact]
    public async Task Bytes_ComeFromTheRequest_WhichEndsOnlyWhenTheReaderIsDone()
    {
        Task<IActionResult>? request = null;
        var stream = Open(5, ticket => request = Post(ticket, "hello"));

        Assert.Equal("hello", await ReadAllAsync(stream));
        Assert.False(request!.IsCompleted);

        await stream.DisposeAsync();
        Assert.IsType<NoContentResult>(await request);
        Assert.Equal(0, _fallbacks);
        _connection.Verify(c => c.Abort(), Times.Never);
    }

    /// <summary>E.g. a proxy refused the body size: the browser call ends without the ticket being used.</summary>
    [Fact]
    public async Task RequestThatNeverArrives_FallsBackToTheCircuit_AndItsTicketIsVoid()
    {
        var ticket = "";
        await using var stream = Open(8, t => { ticket = t; return Task.CompletedTask; });

        Assert.Equal("fallback", await ReadAllAsync(stream));
        Assert.Equal(1, _fallbacks);
        Assert.IsType<BadRequestResult>(await Post(ticket, "too late"));
    }

    /// <summary>Storing a shortened file as complete would silently lose data.</summary>
    [Fact]
    public async Task ShortBody_Fails()
    {
        await using var stream = Open(10, ticket => Post(ticket, "hello"));
        await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAllAsync(stream));
    }

    [Fact]
    public async Task BodyLargerThanTheReservedSize_Fails()
    {
        await using var stream = Open(3, ticket => Post(ticket, "hello"));
        var ex = await Assert.ThrowsAsync<IOException>(() => ReadAllAsync(stream));
        Assert.Contains("exceeds", ex.Message);   // PublicUploadService reports it as "too large"
    }

    [Fact]
    public async Task EmptyFile_IsRead()
    {
        await using var stream = Open(0, ticket => Post(ticket, ""));
        Assert.Equal("", await ReadAllAsync(stream));
    }

    [Fact]
    public async Task ReaderThatStopsEarly_EndsTheConnection_SoTheBrowserStopsSending()
    {
        Task<IActionResult>? request = null;
        var stream = Open(5, ticket => request = Post(ticket, "hello"));
        Assert.Equal(2, await stream.ReadAsync(new byte[2]));

        await stream.DisposeAsync();

        await request!;
        _connection.Verify(c => c.Abort(), Times.Once);
    }

    [Fact]
    public async Task CancelledBeforeTheRequestArrives_Ends_AndItsTicketIsVoid()
    {
        var ticket = "";
        using var cancel = new CancellationTokenSource();
        var stream = Open(5, t => { ticket = t; return new TaskCompletionSource().Task; });
        var read = stream.ReadAsync(new byte[5], cancel.Token).AsTask();

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await stream.DisposeAsync();

        Assert.Equal(0, _fallbacks);
        Assert.IsType<BadRequestResult>(await Post(ticket, "hello"));
    }

    [Fact]
    public async Task RequestFromAnotherOrigin_IsRefused_AndLeavesTheTicketUnused()
    {
        IActionResult? result = null;
        await using var stream = Open(8, async t => result = await Post(t, "hello", "https://evil.example"));

        Assert.Equal("fallback", await ReadAllAsync(stream));
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    [Fact]
    public async Task UnknownTicket_IsRefused()
        => Assert.IsType<BadRequestResult>(await Post("made-up", "hello"));
}
