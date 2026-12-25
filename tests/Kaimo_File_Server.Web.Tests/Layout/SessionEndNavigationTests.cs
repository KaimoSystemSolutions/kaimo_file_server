using System.Reflection;
using Bunit;
using Bunit.TestDoubles;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Web.Components;
using Kaimo_File_Server.Web.Components.Layout;
using Kaimo_File_Server.Web.Services.Auth;
using Kaimo_File_Server.Web.Services.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Layout;

/// <summary>
/// When a session ends, its circuit must end too: the scoped services still hold the user's state
/// (clipboard, undo, listings), and a reconnect of an anonymous circuit adopts whichever account the
/// shared cookie carries by then. Only a full page load discards the circuit.
/// </summary>
public sealed class SessionEndNavigationTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private BunitNavigationManager Navigation => _ctx.Services.GetRequiredService<BunitNavigationManager>();

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void InterruptedSession_LoadsTheLoginPageInANewCircuit()
    {
        _ctx.Render<RedirectToLogin>();

        AssertFullLoadOfLogin();
    }

    /// <summary>
    /// The settings page refuses to be left with unsaved changes. When the session ends that page is
    /// replaced, so its guard must not hold back the redirect and leave an empty page behind.
    /// </summary>
    [Fact]
    public void InterruptedSession_WithUnsavedChanges_StillLoadsTheLoginPage()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var navigation = new GuardedNavigation();
        _ctx.Services.AddSingleton<NavigationManager>(navigation);
        var page = _ctx.Render<UnsavedPage>();

        page.Render(p => p.Add(c => c.SessionEnded, true));

        Assert.Equal(["/login"], navigation.Loaded);
    }

    [Fact]
    public async Task Logout_LoadsTheLoginPageInANewCircuit()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = "unit-test-jwt-secret-at-least-32-characters-long!!",
            ["Jwt:Issuer"] = "KaimoFileServer",
        }).Build();
        using var authState = new JwtAuthenticationStateProvider(
            Mock.Of<IJSRuntime>(), new JwtTokenService(config, NullLogger<JwtTokenService>.Instance), new WebSessionTicketStore(),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<JwtAuthenticationStateProvider>.Instance);
        // Only the sign-out handler matters here, so the layout is not rendered with all its services.
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var layout = new MainLayout();
        typeof(MainLayout).GetProperty("AuthState", members)!.SetValue(layout, authState);
        typeof(MainLayout).GetProperty("Nav", members)!.SetValue(layout, Navigation);

        await (Task)typeof(MainLayout).GetMethod("Logout", members)!.Invoke(layout, null)!;

        AssertFullLoadOfLogin();
    }

    /// <summary>Asks the page's navigation guards first, like the navigation manager of a real circuit.</summary>
    private sealed class GuardedNavigation : NavigationManager
    {
        public List<string> Loaded { get; } = [];
        public GuardedNavigation() => Initialize("http://localhost/", "http://localhost/settings");
        protected override void SetNavigationLockState(bool value) { }
        protected override async void NavigateToCore(string uri, NavigationOptions options)
        {
            if (await NotifyLocationChangingAsync(uri, null, false)) Loaded.Add(uri);
        }
    }

    private sealed class UnsavedPage : ComponentBase
    {
        [Parameter] public bool SessionEnded { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (SessionEnded)
            {
                builder.OpenComponent<RedirectToLogin>(0);
                builder.CloseComponent();
                return;
            }
            builder.OpenComponent<NavigationLock>(1);
            builder.AddComponentParameter(2, nameof(NavigationLock.OnBeforeInternalNavigation),
                EventCallback.Factory.Create<LocationChangingContext>(this, c => c.PreventNavigation()));
            builder.CloseComponent();
        }
    }

    private void AssertFullLoadOfLogin()
    {
        var navigation = Assert.Single(Navigation.History);
        Assert.Equal("/login", navigation.Uri);
        Assert.True(navigation.Options.ForceLoad);
    }
}
