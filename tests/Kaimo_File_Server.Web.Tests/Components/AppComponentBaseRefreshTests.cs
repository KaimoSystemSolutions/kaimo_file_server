using Bunit;
using Kaimo_File_Server.Web.Components;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Components;

/// <summary>
/// Pins <see cref="AppComponentBase"/>'s background refresh: a reported change re-renders, a gone
/// component or circuit is ignored quietly, and any other failure is logged instead of vanishing.
/// The guarded JS calls follow the same rule: they never throw, and script errors are logged.
/// </summary>
public sealed class AppComponentBaseRefreshTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly CapturingProvider _logs = new();

    public AppComponentBaseRefreshTests()
    {
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        _ctx.Services.AddSingleton(new AssetProvider(env.Object));
        _ctx.Services.AddSingleton<ILoggerFactory>(new LoggerFactory([_logs]));
    }

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void Refresh_ReportsChange_Rerenders()
    {
        var cut = _ctx.Render<RefreshProbe>();
        var before = cut.Instance.Renders;

        cut.InvokeAsync(() => cut.Instance.Run(() => Task.FromResult(true)));

        cut.WaitForAssertion(() => Assert.True(cut.Instance.Renders > before));
    }

    [Fact]
    public void Refresh_UnexpectedFailure_IsLoggedAsError()
    {
        var cut = _ctx.Render<RefreshProbe>();

        cut.InvokeAsync(() => cut.Instance.Run(() => throw new InvalidOperationException("boom")));

        cut.WaitForAssertion(() => Assert.Contains(_logs.Entries,
            e => e.Level == LogLevel.Error && e.Exception is InvalidOperationException));
    }

    [Fact]
    public void Refresh_ComponentGone_IsIgnoredQuietly()
    {
        var cut = _ctx.Render<RefreshProbe>();

        cut.InvokeAsync(() => cut.Instance.Run(() => throw new ObjectDisposedException("renderer")));

        Assert.DoesNotContain(_logs.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task GuardedJsCall_Succeeds_ReturnsTheResult()
    {
        _ctx.JSInterop.SetupVoid("probe.run", 1).SetVoidResult();
        _ctx.JSInterop.Setup<string>("probe.read").SetResult("value");
        var probe = _ctx.Render<RefreshProbe>().Instance;

        Assert.True(await probe.RunJs(_ctx.JSInterop.JSRuntime, "probe.run", 1));
        Assert.Equal("value", await probe.ReadJs(_ctx.JSInterop.JSRuntime, "probe.read"));
        Assert.DoesNotContain(_logs.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task GuardedJsCall_ScriptError_IsLoggedAndReported()
    {
        _ctx.JSInterop.SetupVoid("probe.run").SetException(new JSException("boom"));
        _ctx.JSInterop.Setup<string>("probe.read").SetException(new JSException("boom"));
        var probe = _ctx.Render<RefreshProbe>().Instance;

        Assert.False(await probe.RunJs(_ctx.JSInterop.JSRuntime, "probe.run"));
        Assert.Null(await probe.ReadJs(_ctx.JSInterop.JSRuntime, "probe.read"));
        Assert.Equal(2, _logs.Entries.Count(e => e.Level == LogLevel.Warning && e.Exception is JSException));
    }

    [Fact]
    public async Task GuardedJsCall_Timeout_IsLoggedAndReported()
    {
        _ctx.JSInterop.SetupVoid("probe.run").SetException(new TaskCanceledException());
        var probe = _ctx.Render<RefreshProbe>().Instance;

        Assert.False(await probe.RunJs(_ctx.JSInterop.JSRuntime, "probe.run"));
        Assert.Single(_logs.Entries, e => e.Level == LogLevel.Warning && e.Exception is TaskCanceledException);
    }

    [Fact]
    public async Task GuardedJsCall_BrowserGone_IsIgnoredQuietly()
    {
        _ctx.JSInterop.SetupVoid("probe.run").SetException(new JSDisconnectedException("gone"));
        var probe = _ctx.Render<RefreshProbe>().Instance;

        Assert.False(await probe.RunJs(_ctx.JSInterop.JSRuntime, "probe.run"));
        Assert.DoesNotContain(_logs.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData(typeof(JSException))]
    [InlineData(typeof(JSDisconnectedException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task GuardedFocus_ElementOrBrowserGone_IsIgnoredQuietly(Type exceptionType)
    {
        _ctx.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true)
            .SetException((Exception)Activator.CreateInstance(exceptionType, "gone")!);
        var probe = _ctx.Render<RefreshProbe>().Instance;

        await probe.Focus(probe.Element);

        Assert.DoesNotContain(_logs.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task GuardedFocus_ElementNeverRendered_IsIgnoredQuietly()
        => await _ctx.Render<RefreshProbe>().Instance.Focus(default);

    private sealed class RefreshProbe : AppComponentBase
    {
        public int Renders;
        public ElementReference Element;
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            Renders++;
            builder.OpenElement(0, "div");
            builder.AddElementReferenceCapture(1, e => Element = e);
            builder.CloseElement();
        }
        public Task Focus(ElementReference element) => TryFocusAsync(element);
        public void Run(Func<Task<bool>> refresh) => RefreshInBackground(refresh);
        public Task<bool> RunJs(IJSRuntime js, string id, params object?[] args) => TryInvokeJsAsync(js, id, args);
        public Task<string?> ReadJs(IJSRuntime js, string id) => TryInvokeJsAsync<string>(js, id);
    }

    private sealed class CapturingProvider : ILoggerProvider, ILogger
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, exception));
        }
        public void Dispose() { }
    }
}
