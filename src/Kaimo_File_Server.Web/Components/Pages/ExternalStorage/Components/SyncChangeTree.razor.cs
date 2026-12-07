using System.Globalization;
using System.Text.Json;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Kaimo_File_Server.Web.Components.Pages.ExternalStorage.Components;

/// <summary>
/// State of the "Changes" tab: filter text, column widths (resized through the file browser's
/// <c>columnResize.ts</c>) and the header keyboard handling. Sorting lives in the view model.
/// </summary>
public partial class SyncChangeTree : IDisposable
{
    [Parameter, EditorRequired] public SyncHistoryViewModel VM { get; set; } = default!;
    [Parameter] public EventCallback<SyncChangeRow> OnSelect { get; set; }

    [Inject] private IJSRuntime JS { get; set; } = default!;

    private static readonly SyncRunAction[] Actions =
        [SyncRunAction.Created, SyncRunAction.Changed, SyncRunAction.Moved, SyncRunAction.Deleted];

    /// <summary>Column names as reported by columnResize.ts, in grid order.</summary>
    private static readonly string[] Columns = ["path", "change", "direction", "before", "after", "delta"];

    private static readonly object ResizeOptions = new
    {
        wrap = ".sync-tree",
        header = ".sync-tree-head > [role=columnheader]",
        columns = Columns
    };

    private const int MinColumnWidth = 56;

    /// <summary>Fixed widths of every column but the path, which takes the rest (never below 180 px).</summary>
    private readonly Dictionary<string, int> _widths = new()
    {
        ["change"] = 170, ["direction"] = 112, ["before"] = 84, ["after"] = 84, ["delta"] = 84
    };

    private string _path = "";
    private DotNetObjectReference<SyncChangeTree>? _dotNetRef;

    protected override void OnParametersSet() => _path = VM.PathFilter;

    private string GridColumns => "minmax(180px, 1fr) " + string.Join(" ",
        Columns.Skip(1).Select(column => _widths[column].ToString(CultureInfo.InvariantCulture) + "px"));

    // Enter only: Space would also scroll the page, and Blazor cannot prevent that per key.
    private void OnHeaderKey(KeyboardEventArgs e, SyncTreeColumn column)
    {
        if (e.Key == "Enter")
            VM.ToggleSort(column);
    }

    private async Task OnResizeStart(MouseEventArgs e, int leftIndex)
    {
        _dotNetRef ??= DotNetObjectReference.Create(this);
        await JS.InvokeVoidAsync("columnResize.start", _dotNetRef, leftIndex, e.ClientX, MinColumnWidth, ResizeOptions);
    }

    /// <summary>Called by columnResize.ts with the final header widths; the path stays flexible.</summary>
    [JSInvokable]
    public void OnResizeEnd(string jsonWidths)
    {
        var widths = JsonSerializer.Deserialize<Dictionary<string, double>>(jsonWidths);
        foreach (var (column, width) in widths ?? [])
            if (_widths.ContainsKey(column) && width >= MinColumnWidth)
                _widths[column] = (int)Math.Round(width);
        _ = InvokeAsync(StateHasChanged);
    }

    public void Dispose() => _dotNetRef?.Dispose();
}
