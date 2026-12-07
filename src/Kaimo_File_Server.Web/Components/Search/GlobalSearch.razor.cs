using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Search;
using Kaimo_File_Server.Web.Components.Shared;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Files;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Kaimo_File_Server.Infrastructure.Services.Files;
using Kaimo_File_Server.Infrastructure.Services.Identity;

namespace Kaimo_File_Server.Web.Components.Search;

/// <summary>
/// The global search bar shown on every page (extracted from MainLayout). It searches
/// two things at once — navigation destinations (tabs/settings) and files — with the
/// scope chosen from a single dropdown next to the input.
///
/// <para>Inside the file browser the options are: this folder (default), the whole
/// share, all shares, or settings/tabs — in a virtual share the first two match names only,
/// without the index. Outside the browser: settings/tabs (default),
/// all shares, or "selected shares" — the last reveals the shared
/// <see cref="PrincipalPickerField"/> (the same multi-select share dialog used in the
/// department editor). A user without access to the Settings page gets no settings/tabs
/// option; outside the browser all shares is then the default.</para>
///
/// <para>Any file scope shows file hits with a small "settings &amp; tabs" section
/// beneath; the settings scope shows destinations only. All access control is delegated
/// to code that already enforces it: file hits go through <see cref="ISearchService"/>
/// (mandatory ACL filter), destinations/shares via <see cref="IManagementAuthService"/>
/// / <see cref="IAclService"/>.</para>
/// </summary>
public partial class GlobalSearch : IDisposable
{
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private ISearchService SearchService { get; set; } = default!;
    [Inject] private IUserContextFactory UserContextFactory { get; set; } = default!;
    [Inject] private IManagementAuthService ManagementAuth { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthStateProvider { get; set; } = default!;
    [Inject] private FileSelectionCoordinator FileSelectionCoordinator { get; set; } = default!;
    [Inject] private IShareRepository ShareRepo { get; set; } = default!;
    [Inject] private IAclService Acl { get; set; } = default!;
    [Inject] private HomeFolderSearch HomeSearch { get; set; } = default!;

    // Shows paths inside other users' homes with the owner's username (like the file browser).
    private HomeLabels _homeLabels = HomeLabels.None;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    //  "dest"   → settings/tabs only
    //  "global" → all shares (file search)
    //  "folder" → current folder + below (browser only)
    //  "share"  → the current share (browser only)
    //  "pick"   → selected shares chosen via the picker (outside the browser)
    private const string ScopeDest = "dest";
    private const string ScopeGlobal = "global";
    private const string ScopeFolder = "folder";
    private const string ScopeShare = "share";
    private const string ScopePick = "pick";

    private string _searchQuery = "";
    private string _scope = ScopeDest;
    private string _lastScope = ScopeDest;   // last non-"pick" scope, to revert to
    private ElementReference _searchInput;

    private List<FileDocument> _allFileHits = new();  // fetched hits incl. recycle bin, ranked
    private List<FileDocument> _fileResults = new();  // shown hits (recycle-bin filter applied)
    private List<SearchHitGroup> _groups = new();      // shown hits per share, in rank order
    private readonly HashSet<string> _collapsedShares = new(StringComparer.Ordinal);
    private List<SearchDestination> _destResults = new();
    private int _activeIndex = -1;        // keyboard-selected result (files first, then destinations); -1 = none
    private bool _revealActive;           // scroll the selected result into view after the next render
    private bool _dropdownVisible;
    private bool _isSearching;
    // Include recycle-bin contents (toggle inside the search bar). Off by default so deleted
    // files do not crowd the results; searching inside a recycle bin always includes them.
    private bool _includeRecycleBin;
    private CancellationTokenSource? _searchCts;

    // Same cap as the client API: in filename-fallback mode a search holds one of the
    // process-wide walk slots, so an unbounded UI search would starve all others.
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(10);

    private UserContext? _user;

    // The user may open the Settings page; otherwise no "Settings" scope is offered.
    private bool _hasSettings;

    // Context, refreshed on every navigation.
    private bool _inBrowser;
    private string? _contextShare;
    private string _contextSubPath = "";

    // Shares the user may read (outside the browser) and the committed selection.
    private List<(Guid Id, string Name)>? _visibleShares;
    private List<(Guid Id, string Name)> _pickedShares = new();

    // Open state of the shared share-picker dialog (driven by us, not its trigger).
    private bool _pickerOpen;

    // Projections for the shared PrincipalPickerField (same dialog as the dept editor).
    private IReadOnlyList<PrincipalPickerItem> ShareItems =>
        (_visibleShares ?? new())
        .Select(s => new PrincipalPickerItem(s.Id, s.Name, PrincipalKind.Share))
        .ToList();

    private IReadOnlyCollection<Guid> PickedShareIds => _pickedShares.Select(s => s.Id).ToList();

    protected override async Task OnInitializedAsync()
    {
        Nav.LocationChanged += OnLocationChanged;
        StartResultsLink();

        var state = await AuthStateProvider.GetAuthenticationStateAsync();
        var username = state.User.Identity?.Name;
        if (!string.IsNullOrEmpty(username))
            _user = await UserContextFactory.CreateByUsernameAsync(username);
        // Same gate as the Settings link in MainLayout.
        _hasSettings = _user is not null && SettingsViewModel.CanAccessWith(
            await ManagementAuth.GetEffectivePermissionsAtAsync(_user, ScopeType.Global, Guid.Empty));

        DetectContext();
        _searchQuery = _resultsRequest?.Query ?? "";
        if (!_inBrowser)
            await LoadVisibleSharesAsync();
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e)
        => _ = InvokeAsync(async () =>
        {
            var wasInBrowser = _inBrowser;
            DetectContext();
            ResetResults();
            _collapsedShares.Clear();
            // On the results page the bar keeps showing what was searched.
            _searchQuery = _resultsRequest?.Query ?? "";
            _pickedShares.Clear();
            if (!_inBrowser && (_visibleShares is null || wasInBrowser))
                await LoadVisibleSharesAsync();
            StateHasChanged();
        });

    /// <summary>
    /// Detects the file-browser context from the URL and resets the scope to the
    /// context's sensible default. A virtual share (/files/access/{id}/...) defaults to its
    /// folder (name walk, see GlobalSearch.VirtualShare.cs); /files itself to global.
    /// </summary>
    private void DetectContext()
    {
        var rel = Nav.ToBaseRelativePath(Nav.Uri);
        var path = rel.Split('?', '#')[0].Trim('/');
        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        _virtualShareId = null;
        _virtualRouteBase = null;
        _mountedFolder = null;

        if (TryDetectResultsPage(segs))
            return;

        if (segs.Length == 0 || !segs[0].Equals("files", StringComparison.OrdinalIgnoreCase))
        {
            _inBrowser = false;
            _contextShare = null;
            _contextSubPath = "";
            _scope = _lastScope = _hasSettings ? ScopeDest : ScopeGlobal;
            return;
        }

        _inBrowser = true;
        if (segs.Length < 2 || segs[1].Equals("access", StringComparison.OrdinalIgnoreCase))
        {
            _contextShare = null;
            _contextSubPath = "";
            _scope = _lastScope = TryDetectVirtualShare(segs) ? ScopeFolder : ScopeGlobal;
            return;
        }

        _contextShare = Uri.UnescapeDataString(segs[1]);
        _contextSubPath = segs.Length > 2
            ? string.Join('/', segs.Skip(2).Select(Uri.UnescapeDataString))
            : "";

        // /files/user is the caller's own folder inside the home-folder share.
        if (_contextShare.Equals(HomeRoute, StringComparison.OrdinalIgnoreCase) && _user is not null)
        {
            _contextShare = HomeDirectoryService.ShareName;
            _contextSubPath = $"{HomeDirectoryService.HomePathOf(_user.User.Id)}/{_contextSubPath}".TrimEnd('/');
        }
        else
        {
            TryDetectMountedFolder();
        }

        _scope = _lastScope = ScopeFolder;
    }

    // Route segment of the own home folder (/files/user).
    private const string HomeRoute = SearchHitNavigation.HomeRoute;

    /// <summary>Scope options for the current context, as (value, label) pairs.</summary>
    private IEnumerable<(string Value, string Label)> ScopeOptions()
        => AllScopeOptions().Where(o => _hasSettings || o.Value != ScopeDest);

    private IEnumerable<(string Value, string Label)> AllScopeOptions()
    {
        if (_inBrowser && (_contextShare != null || _virtualShareId != null))
        {
            yield return (ScopeFolder, Text("Web_Search_Scope_Folder", "This folder"));
            yield return (ScopeShare, Text("Web_Search_Scope_Share", "Entire share"));
            yield return (ScopeGlobal, Text("Web_Search_AllShares", "All shares"));
            yield return (ScopeDest, Text("Web_Search_Scope_Settings", "Settings"));
            yield break;
        }

        if (_inBrowser)
        {
            yield return (ScopeGlobal, Text("Web_Search_AllShares", "All shares"));
            yield return (ScopeDest, Text("Web_Search_Scope_Settings", "Settings"));
            yield break;
        }

        if (_onResultsPage)
        {
            foreach (var option in ResultsPageScopeOptions())
                yield return option;
            yield break;
        }

        yield return (ScopeDest, Text("Web_Search_Scope_Settings", "Settings"));
        yield return (ScopeGlobal, Text("Web_Search_AllShares", "All shares"));
        yield return (ScopePick, Text("Web_Search_Scope_PickedShare", "Selected shares"));
    }

    /// <summary>
    /// The shares the user may read. Mirrors ShareListViewModel: a share-manager sees
    /// managed shares regardless of state; everyone else needs an enabled, non-hidden
    /// share with ListReadData on its root.
    /// </summary>
    private async Task LoadVisibleSharesAsync()
    {
        if (_user is null)
        {
            _visibleShares = new List<(Guid, string)>();
            return;
        }

        var mgmtScope = await ManagementAuth.GetAuthorizedShareIdsAnyAsync(
            _user, ManagementPermission.ShareAdmin);
        var managedIds = mgmtScope.ScopeIds.ToHashSet();

        var found = new List<(Guid Id, string Name)>();
        foreach (var share in await ShareRepo.GetAllAsync())
        {
            // Homes are reached through "user" in the web UI, never as the "users" share.
            if (share.IsUserHomes)
                continue;
            if (mgmtScope.IsUnrestricted)
            {
                found.Add((share.Id, share.Name));
                continue;
            }
            // A scoped manager is offered a share only when they could read it themselves
            // (results are ACL-filtered anyway); hidden shares only when they manage them.
            if (!share.IsEnabled || (share.IsShareHidden && !managedIds.Contains(share.Id)))
                continue;
            if (await Acl.HasAccessAsync(_user, share.Id, "", true, FilePermission.ListReadData))
                found.Add((share.Id, share.Name));
        }

        _visibleShares = found.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

        var visibleIds = _visibleShares.Select(s => s.Id).ToHashSet();
        _pickedShares.RemoveAll(s => !visibleIds.Contains(s.Id));
    }

    /// <summary>Commit from the shared picker dialog (same contract as the dept editor).</summary>
    private async Task OnSharesPicked(IReadOnlyList<Guid> ids)
    {
        var byId = (_visibleShares ?? new()).ToDictionary(s => s.Id, s => s.Name);
        _pickedShares = ids
            .Where(byId.ContainsKey)
            .Select(id => (id, byId[id]))
            .ToList();
        await RunSearchNow();
    }

    private string PickedSharesTitle => string.Join(", ", _pickedShares.Select(s => s.Name));

    // ── Search ──

    private async Task OnSearchInputChanged()
    {
        _activeIndex = -1;   // the query changed: the old selection no longer applies
        if (_searchQuery.Length < 2)
        {
            ResetResults();
            _dropdownVisible = false;
            return;
        }

        var token = NewSearchToken();
        _isSearching = true;
        _dropdownVisible = true;
        try
        {
            await Task.Delay(250, token); // debounce
            await ExecuteSearchAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            EndTimedOutSearch(token);
        }
    }

    private async Task OnScopeChanged()
    {
        if (_scope == ScopePick)
        {
            // Selecting the option opens the picker automatically the first time;
            // afterwards the info button reopens it.
            _pickerOpen = true;
        }
        else
        {
            // A base scope: remember it (to revert to) and clear the share filter.
            _lastScope = _scope;
            _pickedShares.Clear();
        }

        await RunSearchNow();
    }

    /// <summary>
    /// Fired when the share dialog closes. With nothing selected the dropdown springs
    /// back to the last base scope; either way the results dropdown is kept open (we
    /// return focus to the input so the focus-out auto-hide doesn't collapse it).
    /// </summary>
    private async Task OnPickerOpenChanged(bool open)
    {
        _pickerOpen = open;
        if (open)
            return;

        if (_pickedShares.Count == 0)
            _scope = _lastScope;

        await RunSearchNow();
        await RefocusSearchAsync();
    }

    // Live: re-filters the hits already fetched; a running search applies the new state when done.
    private void ToggleRecycleBin()
    {
        _includeRecycleBin = !_includeRecycleBin;
        ApplyRecycleBinFilter();
        if (_onResultsPage && _searchQuery.Length >= 2)
            ForwardToResultsPage(ResolvePlan().Targets);
        if (_searchQuery.Length >= 2)
            _dropdownVisible = true;
    }

    private string RecycleToggleTitle => _includeRecycleBin
        ? Text("Web_Search_RecycleBinIncluded", "Recycle bin contents are included — click to exclude them")
        : Text("Web_Search_RecycleBinExcluded", "Include recycle bin contents");

    // Web hits are relative to the share (or to the own home), so the share-root rule applies.
    private static bool IsInRecycleBin(FileDocument hit) => ShareEntryPolicy.IsRecycleBinPath(hit.SharePath);

    // The bin root gets the trash icon like in the file browser. Only the root can be named
    // ".RECYCLE_BIN" here: dot-folders inside it are never indexed (ShareEntryPolicy.IsExcludedFromSearch).
    private static bool IsRecycleBinRoot(FileDocument hit)
        => hit.IsDirectory && string.Equals(hit.FileName, ShareEntryPolicy.RecycleBinName, StringComparison.OrdinalIgnoreCase);

    private async Task RefocusSearchAsync()
    {
        // Returning focus makes the component "focus-within" again, cancelling the
        // pending focus-out hide so the dropdown stays open after the dialog closes.
        try { await _searchInput.FocusAsync(); } catch { /* element may be gone */ }
    }

    private string SharesSelectedTitle =>
        string.Format(Text("Web_Search_SharesSelected", "{0} shares selected"), _pickedShares.Count);

    private async Task RunSearchNow()
    {
        if (_searchQuery.Length < 2)
        {
            ResetResults();
            _dropdownVisible = false;
            return;
        }

        var token = NewSearchToken();
        _isSearching = true;
        _dropdownVisible = true;
        try
        {
            await ExecuteSearchAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            EndTimedOutSearch(token);
        }
    }

    private CancellationToken NewSearchToken()
    {
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource(SearchTimeout);
        return _searchCts.Token;
    }

    /// <summary>
    /// A cancelled search that is still the current one hit <see cref="SearchTimeout"/>
    /// (a superseded one was replaced by a newer search): stop the spinner.
    /// </summary>
    private void EndTimedOutSearch(CancellationToken token)
    {
        if (_searchCts?.Token == token)
            ResetResults();
    }

    private async Task ExecuteSearchAsync(CancellationToken token)
    {
        if (_user is null)
        {
            ResetResults();
            _isSearching = false;
            return;
        }

        var plan = ResolvePlan();

        // On the results page the files are listed by the page below: the bar hands it the term
        // and scope and shows only settings & tabs itself.
        if (_onResultsPage)
        {
            ForwardToResultsPage(plan.Targets);
            plan = (true, 8, new List<(string?, string)>());
        }

        // Several picked shares are searched concurrently (the search service is a shared
        // singleton, safe for parallel calls). Always fetched with the recycle bin; the toggle
        // only filters the display, so it switches the results live without another round trip.
        var perTarget = await Task.WhenAll(plan.Targets.Select(t =>
            SearchService.SearchAsync(_searchQuery, _user, t.Share, t.Sub, token, includeRecycleBin: true)));
        // Home folders are found by their owner's username (their real name is a GUID); listed first.
        var homes = await HomeSearch.FindAsync(_searchQuery, _user, plan.Targets);
        _homeLabels = homes.Labels;
        var files = homes.Hits.Concat(perTarget.SelectMany(hits => hits).Select(h => SearchHitNavigation.ToWebHit(h, _user.User.Id))).ToList();
        var virtualShareId = IsVirtualShareScope ? _virtualShareId : null;
        if (virtualShareId is { } shareId)
            files = await SearchVirtualShareAsync(shareId, token);

        var dests = plan.Dest
            ? await SearchDestinations.MatchAsync(_searchQuery, ManagementAuth, _user, token)
            : new List<SearchDestination>();

        if (token.IsCancellationRequested)
        {
            EndTimedOutSearch(token);
            return;
        }

        _allFileHits = files
            .GroupBy(f => f.Id)
            .Select(g => g.First())
            .ToList();
        _hitsCapped = virtualShareId is null && perTarget.Any(hits => hits.Count >= SearchLimits.MinVisibleHits);
        _hitsVirtualShareId = virtualShareId;
        _hitsVirtualRouteBase = virtualShareId is null ? null : _virtualRouteBase;
        ApplyRecycleBinFilter();
        _destResults = dests.Take(plan.DestLimit).ToList();
        _isSearching = false;
    }

    /// <summary>
    /// Derives the shown file hits from the fetched ones: recycle-bin hits only while the toggle
    /// is on (or the folder scope lies in a recycle bin), grouped by share with at most
    /// <see cref="MaxHitsPerShare"/> each and none for a collapsed share. <c>_fileResults</c> is
    /// the flat display order, so the keyboard index matches the dropdown.
    /// </summary>
    private void ApplyRecycleBinFilter()
    {
        bool showBin = _includeRecycleBin || IsRecycleBinScope;
        _groups = SearchHitGroups.Build(
            _allFileHits.Where(f => showBin || !IsInRecycleBin(f)), MaxHitsPerShare, _collapsedShares);
        _fileResults = _groups.SelectMany(g => g.Shown).ToList();
        _activeIndex = -1;
    }

    // Searching inside a recycle bin always shows its contents (same rule as the router).
    private bool IsRecycleBinScope =>
        _scope == ScopeFolder
        && _contextSubPath.Split('/').Any(s => s.Equals(ShareEntryPolicy.RecycleBinName, StringComparison.OrdinalIgnoreCase));

    // Name-walk limit of a virtual share (no index to rank against).
    private const int MaxShownFileHits = 8;

    // Hits shown per share in the dropdown; the results page shows them all.
    private const int MaxHitsPerShare = 5;

    private (bool Dest, int DestLimit, List<(string? Share, string Sub)> Targets) ResolvePlan()
    {
        // No index targets: the virtual share is walked by name instead.
        if (IsVirtualShareScope)
            return (true, 3, new List<(string?, string)>());

        if (_scope == ScopeDest)
            return (true, 8, new List<(string?, string)>());

        if (_scope == ScopeResults && _resultsRequest is { } results && _user is not null)
            return (true, 3, results.ToSearchTargets(_user.User.Id));

        if (_scope == ScopeGlobal)
            return (true, 3, new List<(string?, string)> { (null, "") });

        if (_scope == ScopeFolder && _contextShare != null)
            return (true, 3, new List<(string?, string)> { (_contextShare, _contextSubPath) });

        if (_scope == ScopeShare && _contextShare != null)
            return (true, 3, new List<(string?, string)> { (_contextShare, "") });

        if (_scope == ScopePick && _pickedShares.Count > 0)
            return (true, 3, _pickedShares.Select(s => ((string?)s.Name, "")).ToList());

        // Pick scope with nothing chosen (or an unresolvable share): settings only.
        return (true, 8, new List<(string?, string)>());
    }

    // ── Navigation ──

    private void NavigateToFile(FileDocument result)
    {
        HideAndClear();

        // A virtual share's hits open in its GUID route, whose browser is keyed by the share id.
        var routeBase = _hitsVirtualShareId is { } virtualId
            ? _hitsVirtualRouteBase ?? $"/files/access/{virtualId}"
            : null;
        SearchHitNavigation.Open(Nav, FileSelectionCoordinator, result.ShareName, result.SharePath ?? "",
            result.FileName, result.IsDirectory, routeBase, _hitsVirtualShareId?.ToString());
    }

    private void NavigateToDestination(SearchDestination dest)
    {
        HideAndClear();
        Nav.NavigateTo(dest.Url);
    }

    private void HandleSearchKeyDown(KeyboardEventArgs e)
    {
        var count = _fileResults.Count + _destResults.Count;
        switch (e.Key)
        {
            case "Escape":
                _dropdownVisible = false;
                _activeIndex = -1;
                break;
            case "ArrowDown" or "ArrowUp" when _dropdownVisible && count > 0:
                // Wraps around; the first ArrowUp from "nothing selected" picks the last item.
                _activeIndex = e.Key == "ArrowDown"
                    ? (_activeIndex + 1) % count
                    : (_activeIndex <= 0 ? count : _activeIndex) - 1;
                _revealActive = true;
                break;
            case "Enter" when _activeIndex < 0 && CanShowAllResults:
                // Nothing picked with the arrow keys: Enter opens all results.
                ShowAllResults();
                break;
            case "Enter" when _dropdownVisible && _activeIndex >= 0 && _activeIndex < count:
                // Same as clicking the selected result.
                if (_activeIndex < _fileResults.Count)
                    NavigateToFile(_fileResults[_activeIndex]);
                else
                    NavigateToDestination(_destResults[_activeIndex - _fileResults.Count]);
                break;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_revealActive)
            return;
        _revealActive = false;
        try { await JS.InvokeVoidAsync("kaimoGlobalSearch.revealActive"); } catch (JSDisconnectedException) { }
    }

    // Focus-within tracking so moving focus between the input and the scope picker
    // keeps the dropdown open; leaving the component closes it.
    private bool _focusWithin;

    private void OnFocusIn()
    {
        // On first entry the page may resolve the share's mounts after the location change:
        // pick up a mounted folder now (the scope then defaults to this folder again).
        if (!_focusWithin && _inBrowser && _virtualShareId is null && TryDetectMountedFolder())
            _scope = _lastScope = ScopeFolder;
        _focusWithin = true;
        if (HasResults || _isSearching)
            _dropdownVisible = true;
    }

    private async Task OnFocusOut()
    {
        _focusWithin = false;
        await Task.Delay(200);
        if (!_focusWithin)
        {
            _dropdownVisible = false;
            StateHasChanged();
        }
    }

    private void ClearSearch() => HideAndClear();

    private static string Text(string key, string fallback)
        => Resources.ResourceManager.GetString(key) ?? fallback;

    /// <summary>A short "where am I searching" hint shown inside the bar while typing.</summary>
    private string ScopeHint()
    {
        if (_scope == ScopePick)
            return _pickedShares.Count > 0
                ? $"{Text("Web_Search_Hint_In", "Searching in:")} {PickedSharesTitle}"
                : Text("Web_Search_Scope_PickedShare", "Selected shares");

        if (_scope == ScopeDest)
            return Text("Web_Search_Hint_Settings", "Searching settings & tabs");
        if (_scope == ScopeResults)
            return $"{Text("Web_Search_Hint_In", "Searching in:")} {ResultsScopeLabel}";
        if (_scope == ScopeGlobal)
            return Text("Web_Search_Hint_AllShares", "Searching all shares");

        string share;
        var sub = "";
        if (_scope == ScopeFolder)
        {
            share = ContextShareLabel;
            sub = _contextSubPath;
        }
        else if (_scope == ScopeShare)
        {
            share = ContextShareLabel;
        }
        else
        {
            return "";
        }

        if (string.IsNullOrEmpty(share))
            return Text("Web_Search_Scope_Settings", "Settings");

        var location = string.IsNullOrEmpty(sub) ? share : $"{share}/{sub}";
        return $"{Text("Web_Search_Hint_In", "Searching in:")} {location}";
    }

    private void HideAndClear()
    {
        _dropdownVisible = false;
        _searchQuery = "";
        ResetResults();
    }

    private void ResetResults()
    {
        _allFileHits = new();
        _fileResults = new();
        _groups = new();
        _hitsCapped = false;
        _destResults = new();
        _activeIndex = -1;
        _isSearching = false;
    }

    // Groups, not shown hits: with every share collapsed the dropdown still lists them.
    private bool HasResults => _groups.Count > 0 || _destResults.Count > 0;

    public void Dispose()
    {
        Nav.LocationChanged -= OnLocationChanged;
        StopResultsLink();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
    }
}
