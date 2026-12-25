using System.Globalization;
using System.Text.Json;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Kaimo_File_Server.Web.Components.Pages.ExternalStorage.Components;

/// <summary>
/// State of the delta tree: column widths (resized through the file browser's
/// <c>columnResize.ts</c>), the header keyboard handling and the menu of the direction filter.
/// Sorting and filtering live in the view model.
/// </summary>
public partial class SyncChangeTree : IDisposable
{
    [Parameter, EditorRequired] public SyncHistoryViewModel VM { get; set; } = default!;
    [Parameter] public EventCallback<SyncChangeRow> OnSelect { get; set; }

    /// <summary>Details of the selected row, shown below it in narrow windows only.</summary>
    [Parameter] public RenderFragment? Details { get; set; }

    [Inject] private IJSRuntime JS { get; set; } = default!;

    /// <summary>Column names as reported by columnResize.ts, in grid order.</summary>
    private static readonly string[] Columns = ["path", "change", "direction", "size"];

    private static readonly object ResizeOptions = new
    {
        wrap = ".change-tree",
        header = ".change-tree-head > [role=columnheader]",
        columns = Columns
    };

    private const int MinColumnWidth = 56;

    /// <summary>Fixed widths of every column but the path, which takes the rest (never below 180 px).</summary>
    private readonly Dictionary<string, int> _widths = new()
    {
        ["change"] = 166, ["direction"] = 144, ["size"] = 196
    };

    private DotNetObjectReference<SyncChangeTree>? _dotNetRef;

    private bool _filterOpen;
    private bool _filterPlaced;
    private ElementReference _filterButton;
    private ElementReference _filterMenu;

    /// <summary>The widths are upper limits: widened columns shrink again when the window gets narrower.</summary>
    private string GridColumns => "minmax(180px, 1fr) " + string.Join(" ",
        Columns.Skip(1).Select(column => string.Create(CultureInfo.InvariantCulture, $"minmax({MinColumnWidth}px, {_widths[column]}px)")));

    // Enter only: Space would also scroll the page, and Blazor cannot prevent that per key.
    private void OnHeaderKey(KeyboardEventArgs e, SyncTreeColumn column)
    {
        if (e.Key == "Enter")
            VM.ToggleSort(column);
    }

    private async Task OnRowKeyAsync(KeyboardEventArgs e, SyncChangeRow row)
    {
        if (e.Key == "Enter")
            await OnSelect.InvokeAsync(row);
        else if (e.Key == (row.IsCollapsed ? "ArrowRight" : "ArrowLeft"))
            VM.ToggleFolder(row);
    }

    private void OpenFilter() => (_filterOpen, _filterPlaced) = (true, false);

    private void CloseFilter() => _filterOpen = false;

    private async Task PickDirectionAsync(SyncRunDirection? direction)
    {
        VM.SetDirection(direction);
        CloseFilter();
        await TryFocusAsync(_filterButton);
    }

    private async Task OnFilterKeyAsync(KeyboardEventArgs e)
    {
        if (e.Key != "Escape")
            return;
        CloseFilter();
        await TryFocusAsync(_filterButton);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_filterOpen || _filterPlaced)
            return;
        _filterPlaced = true;
        if (await TryInvokeJsAsync(JS, "infoPopover.place", _filterMenu, _filterButton))
            await TryFocusAsync(_filterMenu);
    }

    private async Task OnResizeStart(MouseEventArgs e, int leftIndex)
    {
        _dotNetRef ??= DotNetObjectReference.Create(this);
        await TryInvokeJsAsync(JS, "columnResize.start", _dotNetRef, leftIndex, e.ClientX, MinColumnWidth, ResizeOptions);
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
