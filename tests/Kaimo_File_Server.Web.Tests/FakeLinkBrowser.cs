using System.Text.Json;
using Kaimo_File_Server.Web.Controllers;
using Kaimo_File_Server.Web.Services.ShareLinks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace Kaimo_File_Server.Web.Tests;

/// <summary>
/// One browser visiting public links: its tabs (<see cref="OpenTab"/>) share one cookie store and
/// post their tickets to the real <see cref="PublicVisitorController"/>, like <c>kaimoSession.post</c>.
/// </summary>
internal sealed class FakeLinkBrowser(PublicVisitorTicketStore tickets, PublicVisitorCookie cookie) : IJSRuntime
{
    // Key: cookie path + name, because the browser keeps one cookie per link path.
    private readonly Dictionary<(string Path, string Name), string> _jar = [];

    public bool Offline { get; set; }
    /// <summary>While set, posts wait for it: a slow connection.</summary>
    public Task? Slow { get; set; }
    public string LastSetCookie { get; private set; } = "";
    public int Cookies => _jar.Count;

    public static FakeLinkBrowser Create()
        => new(new PublicVisitorTicketStore(), NewCookie());

    public static PublicVisitorCookie NewCookie()
        => new(new EphemeralDataProtectionProvider(), NullLogger<PublicVisitorCookie>.Instance);

    public PublicVisitorSession OpenTab() => new(tickets, this);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken ct, object?[]? args)
    {
        if (Slow is { } slow) await slow;
        if (identifier != "kaimoSession.post" || Offline)
            throw new JSException("offline");

        var url = (string)args![0]!;
        var ticket = JsonSerializer.SerializeToElement(args[1]).GetProperty("ticket").GetString()!;
        var ok = Post(url, ticket) is NoContentResult;
        return (TValue)(object)ok;
    }

    public IActionResult Post(string url, string ticket, string origin = "https://files.example")
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("files.example");
        context.Request.Path = url;
        context.Request.Headers.Origin = origin;
        context.Request.Headers.Cookie = string.Join("; ",
            _jar.Where(c => c.Key.Path == url).Select(c => $"{c.Key.Name}={c.Value}"));

        var controller = new PublicVisitorController(tickets, cookie, new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
        var result = controller.Sync(Guid.Parse(url[(url.LastIndexOf('/') + 1)..]),
            new PublicVisitorController.VisitorTicketRequest(ticket));

        LastSetCookie = context.Response.Headers.SetCookie.ToString();
        if (LastSetCookie.Length > 0)
        {
            var parts = LastSetCookie.Split("; ");
            var pair = parts[0].Split('=', 2);
            var path = parts.Single(p => p.StartsWith("path=", StringComparison.OrdinalIgnoreCase))[5..];
            _jar[(path, pair[0])] = pair[1];
        }
        return result;
    }
}
