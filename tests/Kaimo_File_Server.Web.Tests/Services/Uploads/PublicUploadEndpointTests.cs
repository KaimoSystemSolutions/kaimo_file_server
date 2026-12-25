using System.Net;
using System.Text;
using Kaimo_File_Server.Web.Controllers;
using Kaimo_File_Server.Web.Services.Uploads;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services.Uploads;

/// <summary>
/// The upload endpoint behind real routing and model binding, which run before the action: the
/// endpoint is anonymous and has no size limit, so nothing may read a body without a valid ticket.
/// </summary>
public sealed class PublicUploadEndpointTests : IAsyncLifetime
{
    private readonly HttpUploadTicketStore _tickets = new();
    private readonly HttpClient _client = new();
    private WebApplication _app = null!;
    private bool _formWasParsed;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_tickets);
        builder.Services.AddControllers().AddApplicationPart(typeof(PublicUploadController).Assembly);
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            context.Request.Scheme = "https";   // as behind a trusted proxy
            await next(context);
            _formWasParsed = context.Features.Get<IFormFeature>()?.Form is not null;
        });
        _app.MapControllers();
        await _app.StartAsync();
        _client.BaseAddress = new Uri(_app.Urls.Single());
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private async Task<HttpStatusCode> PostAsync(HttpContent content, string ticket)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/public/upload") { Content = content };
        request.Headers.Add("Origin", $"https://{_client.BaseAddress!.Authority}");
        request.Headers.Add(PublicUploadController.TicketHeader, ticket);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded", "a=1")]
    [InlineData("multipart/form-data; boundary=x", "--x\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\n1\r\n--x--\r\n")]
    public async Task Form_IsRefusedUnread_AndLeavesTheTicketUnused(string contentType, string body)
    {
        await using var stream = new HttpUploadStream(_tickets, 1, _ => Task.CompletedTask, () => Stream.Null);
        var ticket = _tickets.Issue(stream);
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await PostAsync(content, ticket));

        Assert.False(_formWasParsed);
        Assert.True(_tickets.TryConsume(ticket, out _));
    }

    [Fact]
    public async Task FileBody_ReachesTheReader()
    {
        var status = HttpStatusCode.Unused;
        Task? post = null;
        var stream = new HttpUploadStream(_tickets, 5, ticket => post = SendAsync(ticket), () => Stream.Null);

        using (var reader = new StreamReader(stream))
            Assert.Equal("hello", await reader.ReadToEndAsync());
        await post!;

        Assert.Equal(HttpStatusCode.NoContent, status);

        async Task SendAsync(string ticket)
        {
            var content = new ByteArrayContent("hello"u8.ToArray());
            content.Headers.ContentType = new("application/octet-stream");
            status = await PostAsync(content, ticket);
        }
    }
}
