using Microsoft.AspNetCore.Components;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.JSInterop;

namespace Kaimo_File_Server.Web.Components;

/// <summary>
/// Base component that exposes the application's <see cref="AssetProvider"/> as <c>Assets</c>.
/// .NET 10 added <see cref="ComponentBase.Assets"/> for fingerprinted static assets; this project
/// uses its own inline-SVG provider under the same name, so we hide the base member with <c>new</c>
/// to make the intent explicit and silence CS0108.
/// </summary>
public abstract class AppComponentBase : ComponentBase
{
    [Inject]
    public new AssetProvider Assets { get; set; } = default!;

    // Uniquely named so it never collides with a derived component's own injected logger.
    [Inject]
    private ILoggerFactory RefreshLoggerFactory { get; set; } = default!;

    /// <summary>
    /// Runs <paramref name="refresh"/> without blocking the caller and re-renders when it reports a
    /// change (stale-while-revalidate, e.g. a cached principal list). The refresh handles its own
    /// load errors. A disposed component or ended circuit is ignored; any other failure is a bug
    /// and is logged, since nobody observes this fire-and-forget task.
    /// </summary>
    protected void RefreshInBackground(Func<Task<bool>> refresh) => _ = RefreshAsync(refresh);

    private async Task RefreshAsync(Func<Task<bool>> refresh)
    {
        try
        {
            if (await refresh())
                await InvokeAsync(StateHasChanged);
        }
        catch (ObjectDisposedException)
        {
            // Disposed component or ended circuit: nothing left to update.
        }
        catch (Exception ex)
        {
            RefreshLoggerFactory.CreateLogger(GetType())
                .LogError(ex, "Background refresh of {Component} failed", GetType().Name);
        }
    }

    /// <summary>
    /// Calls a JS function without letting a failure end the circuit. Returns false when the call did
    /// not succeed: a script error or timeout is logged, a browser that is already gone is ignored.
    /// </summary>
    protected async Task<bool> TryInvokeJsAsync(IJSRuntime js, string identifier, params object?[] args)
    {
        try
        {
            await js.InvokeVoidAsync(identifier, args);
            return true;
        }
        catch (Exception ex) when (IsJsFailure(ex, identifier))
        {
            return false;
        }
    }

    /// <summary>
    /// Like <see cref="TryInvokeJsAsync(IJSRuntime, string, object?[])"/> for a function with a result;
    /// returns null when the call did not succeed.
    /// </summary>
    protected async Task<T?> TryInvokeJsAsync<T>(IJSRuntime js, string identifier, params object?[] args) where T : class
    {
        try
        {
            return await js.InvokeAsync<T>(identifier, args);
        }
        catch (Exception ex) when (IsJsFailure(ex, identifier))
        {
            return null;
        }
    }

    /// <summary>
    /// Focuses an element, tolerating that it is not there: not committed to the DOM yet, or already
    /// removed because the user closed the dialog meanwhile (<see cref="ElementReference"/> then throws
    /// "Unable to focus an invalid element"). Focus is only a keyboard convenience, so this is ignored.
    /// </summary>
    protected static async Task TryFocusAsync(ElementReference element, bool preventScroll = false)
    {
        try { await element.FocusAsync(preventScroll); }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException
                                       or OperationCanceledException or InvalidOperationException) { }
    }

    /// <summary>
    /// Like <see cref="TryInvokeJsAsync(IJSRuntime, string, object?[])"/>, but bound to
    /// <paramref name="cancellationToken"/> instead of the default timeout of one minute. Pass
    /// <see cref="CancellationToken.None"/> when the arguments carry file content, whose transfer
    /// takes as long as the connection needs.
    /// </summary>
    protected async Task<bool> TryInvokeJsAsync(
        IJSRuntime js, string identifier, CancellationToken cancellationToken, params object?[] args)
    {
        try
        {
            await js.InvokeVoidAsync(identifier, cancellationToken, args);
            return true;
        }
        catch (Exception ex) when (IsJsFailure(ex, identifier))
        {
            return false;
        }
    }

    /// <summary>Like the overload above, for a function with a result; null when the call did not succeed.</summary>
    protected async Task<T?> TryInvokeJsAsync<T>(
        IJSRuntime js, string identifier, CancellationToken cancellationToken, params object?[] args) where T : class
    {
        try
        {
            return await js.InvokeAsync<T>(identifier, cancellationToken, args);
        }
        catch (Exception ex) when (IsJsFailure(ex, identifier))
        {
            return null;
        }
    }

    private bool IsJsFailure(Exception ex, string identifier)
    {
        if (ex is JSDisconnectedException)
            return true;
        if (ex is not (JSException or OperationCanceledException))
            return false;
        RefreshLoggerFactory.CreateLogger(GetType()).LogWarning(ex, ex is JSException
            ? "Browser call {Identifier} of {Component} failed"
            : "Browser call {Identifier} of {Component} got no answer in time", identifier, GetType().Name);
        return true;
    }
}

/// <summary>
/// Layout counterpart of <see cref="AppComponentBase"/> for components deriving from
/// <see cref="LayoutComponentBase"/>. See that type for why <c>Assets</c> is hidden with <c>new</c>.
/// </summary>
public abstract class AppLayoutComponentBase : LayoutComponentBase
{
    [Inject]
    public new AssetProvider Assets { get; set; } = default!;
}
