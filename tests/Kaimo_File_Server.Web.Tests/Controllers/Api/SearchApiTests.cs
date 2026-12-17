using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Search;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Controllers.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Controllers.Api;

/// <summary>
/// Security-relevant building blocks of the client search API: input validation,
/// response shaping (no server paths / full text / raw markup) and the filename
/// fallback's containment of untrusted folder prefixes.
/// </summary>
public sealed class SearchApiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kaimo-search-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ─────────────────── query validation ───────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("   a   ")]
    [InlineData("ab\ncd")]
    [InlineData("ab\0cd")]
    public void Invalid_queries_are_rejected(string? raw)
    {
        Assert.False(SearchApiController.TryValidateQuery(raw, out _));
    }

    [Fact]
    public void Overlong_query_is_rejected()
    {
        Assert.False(SearchApiController.TryValidateQuery(new string('x', SearchApiController.MaxQueryLength + 1), out _));
    }

    [Fact]
    public void Valid_query_is_trimmed()
    {
        Assert.True(SearchApiController.TryValidateQuery("  report 2026  ", out var q));
        Assert.Equal("report 2026", q);
    }

    // ─────────────────── response shaping ───────────────────

    [Fact]
    public void Hit_dto_never_exposes_server_path_id_or_content()
    {
        var doc = new FileDocument
        {
            Id = "/srv/pool/secret-share/docs/a.txt",
            FileName = "a.txt",
            ShareName = "docs",
            AbsolutePath = "/srv/pool/secret-share/docs/a.txt",
            SharePath = "docs/a.txt",
            Content = "FULL INDEXED TEXT",
            FileType = "txt",
            HighlightSnippet = "x<mark>y</mark>z"
        };

        var json = JsonSerializer.Serialize(SearchHitDto.From(doc, Guid.NewGuid(), "docs"));

        Assert.DoesNotContain("/srv/pool", json);
        Assert.DoesNotContain("FULL INDEXED TEXT", json);
        Assert.DoesNotContain("<mark>", json);
    }

    [Fact]
    public void Snippet_is_returned_as_structured_segments()
    {
        var doc = new FileDocument
        {
            Id = "1", FileName = "a", ShareName = "s", AbsolutePath = "/a", SharePath = "a",
            FileType = "", HighlightSnippet = "a<mark>b</mark>c"
        };

        var segments = SearchHitDto.From(doc, Guid.NewGuid(), "s").Snippet;

        Assert.Equal(
            new[] { new SnippetSegmentDto("a", false), new SnippetSegmentDto("b", true), new SnippetSegmentDto("c", false) },
            segments);
    }

    // ─────────────────── filename fallback containment ───────────────────

    [Theory]
    [InlineData("../outside")]
    [InlineData("..")]
    [InlineData("sub/../../outside")]
    public async Task Filename_search_ignores_traversal_prefixes(string prefix)
    {
        var service = CreateFilenameSearch();

        var hits = await service.SearchAsync("secret", NewUser(), "share", prefix);

        Assert.Empty(hits);
    }

    [Fact]
    public async Task Filename_search_finds_matches_under_a_valid_prefix()
    {
        var service = CreateFilenameSearch();

        var hits = await service.SearchAsync("secret", NewUser(), "share", "sub");

        Assert.Equal("secret-inside.txt", Assert.Single(hits).FileName);
    }

    [Fact]
    public async Task Filename_search_lists_folders_before_files()
    {
        var service = CreateFilenameSearch();
        Directory.CreateDirectory(Path.Combine(_root, "share", "sub", "secret-folder"));

        var hits = await service.SearchAsync("secret", NewUser(), "share");

        Assert.Equal(["secret-folder", "secret-inside.txt"], hits.Select(h => h.FileName));
    }

    [Fact]
    public async Task Filename_search_skips_excluded_paths()
    {
        var service = CreateFilenameSearch();
        var hidden = Directory.CreateDirectory(Path.Combine(_root, "share", "Hidden")).FullName;
        File.WriteAllText(Path.Combine(hidden, "secret-hidden.txt"), "x");
        File.WriteAllText(Path.Combine(_root, "share", "secret-file.txt"), "x");
        var excluded = new[]
        {
            new SearchExclusionEntry(Guid.NewGuid(), Guid.NewGuid(), "share", "hidden", true, false),
            new SearchExclusionEntry(Guid.NewGuid(), Guid.NewGuid(), "share", "secret-file.txt", false, true),
        };

        var hits = await service.SearchAsync("secret", NewUser(), "share", excluded: excluded);

        Assert.Equal("secret-inside.txt", Assert.Single(hits).FileName);
    }

    [Fact]
    public async Task Filename_search_unreadable_matches_do_not_crowd_out_readable_ones()
    {
        // 300 denied matches exceed one ACL batch; the single readable one must survive.
        var service = CreateFilenameSearch(path => !path.StartsWith("denied/"));
        var denied = Directory.CreateDirectory(Path.Combine(_root, "share", "denied")).FullName;
        for (int i = 0; i < 300; i++)
            File.WriteAllText(Path.Combine(denied, $"secret-{i}.txt"), "x");

        var hits = await service.SearchAsync("secret", NewUser(), "share");

        Assert.Equal("secret-inside.txt", Assert.Single(hits).FileName);
    }

    // ─────────────────── controller ───────────────────

    [Fact]
    public async Task Unknown_share_returns_no_hits_without_searching()
    {
        // Same answer as an unreadable share, so share ids cannot be probed for existence.
        var (controller, search) = CreateController(Hit("docs", "a.txt"));

        var result = await controller.Search(new SearchRequestDto("report", ShareId: Guid.NewGuid()));

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<SearchHitDto>>(ok.Value));
        search.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Path_without_share_is_rejected()
    {
        var (controller, _) = CreateController();

        var result = await controller.Search(new SearchRequestDto("report", Path: "docs"));

        Assert.Equal("invalid_path", AssertError(result, 400));
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("/etc")]
    [InlineData(".kaimo-versions")]
    public async Task Invalid_path_is_rejected_before_searching(string path)
    {
        var (controller, search) = CreateController();

        var result = await controller.Search(new SearchRequestDto("report", DocsShare.Id, path));

        Assert.Equal("invalid_path", AssertError(result, 400));
        search.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(true, null, true)]
    [InlineData(null, true, true)]   // the former flag: fetched with hidden items, then narrowed to the bin
    public async Task Include_hidden_is_passed_to_the_search(bool? includeHidden, bool? includeRecycleBin, bool expected)
    {
        var (controller, search) = CreateController();

        await controller.Search(new SearchRequestDto("report", IncludeRecycleBin: includeRecycleBin, IncludeHidden: includeHidden));

        search.Verify(s => s.SearchAsync("report", Caller, null, null, It.IsAny<CancellationToken>(), expected, null), Times.Once);
    }

    [Fact]
    public async Task Hits_say_why_they_are_hidden()
    {
        var own = Hit("docs", "archive/a.txt");
        own.HiddenReason = SearchHiddenReason.Own;
        var everyone = Hit("docs", "secret/b.txt");
        everyone.HiddenReason = SearchHiddenReason.Everyone;
        var bin = Hit("docs", ".RECYCLE_BIN/c.txt");
        bin.HiddenReason = SearchHiddenReason.RecycleBin;
        var (controller, _) = CreateController(Hit("docs", "d.txt"), own, everyone, bin);

        var result = await controller.Search(new SearchRequestDto("report", IncludeHidden: true));

        var dtos = Assert.IsType<List<SearchHitDto>>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(new string?[] { null, "own", "everyone", "recycleBin" }, dtos.Select(d => d.Hidden));
    }

    [Fact]
    public async Task Former_recycle_bin_flag_reveals_only_the_recycle_bin()
    {
        // Older apps send includeRecycleBin for their bin switch and ignore "hidden": they must not
        // get back what the user or an administrator hid from search.
        var own = Hit("docs", "archive/a.txt");
        own.HiddenReason = SearchHiddenReason.Own;
        var everyone = Hit("docs", "secret/b.txt");
        everyone.HiddenReason = SearchHiddenReason.Everyone;
        var bin = Hit("docs", ".RECYCLE_BIN/c.txt");
        bin.HiddenReason = SearchHiddenReason.RecycleBin;
        var (controller, _) = CreateController(Hit("docs", "d.txt"), own, everyone, bin);

        var result = await controller.Search(new SearchRequestDto("report", IncludeRecycleBin: true));

        var dtos = Assert.IsType<List<SearchHitDto>>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(new[] { "d.txt", "c.txt" }, dtos.Select(d => d.Name));
    }

    [Fact]
    public async Task Include_hidden_wins_over_the_former_flag()
    {
        var own = Hit("docs", "archive/a.txt");
        own.HiddenReason = SearchHiddenReason.Own;
        var (controller, _) = CreateController(Hit("docs", "d.txt"), own);

        var result = await controller.Search(new SearchRequestDto("report", IncludeRecycleBin: true, IncludeHidden: true));

        var dtos = Assert.IsType<List<SearchHitDto>>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(2, dtos.Count);
    }

    [Fact]
    public async Task Hits_are_mapped_fail_closed_and_limited()
    {
        var (controller, _) = CreateController(
            Hit("docs", "a.txt"),
            Hit("gone", "b.txt"),          // share no longer enabled → dropped
            Hit("users", $"{Caller.User.Id}/c.txt"),   // own home → shown as "user"
            Hit("users", "u1/e.txt"),      // another home (AccessHomeContents) → keeps "users"
            Hit("docs", "d.txt"));

        var result = await controller.Search(new SearchRequestDto("report", Limit: 3));

        var dtos = Assert.IsType<List<SearchHitDto>>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Collection(dtos,
            d => Assert.Equal((DocsShare.Id, "docs", "a.txt"), (d.ShareId, d.ShareName, d.Path)),
            d => Assert.Equal((HomesShare.Id, HomeFileBrowserViewModel.DisplayName, $"{Caller.User.Id}/c.txt"),
                (d.ShareId, d.ShareName, d.Path)),
            d => Assert.Equal((HomesShare.Id, "users", "u1/e.txt"), (d.ShareId, d.ShareName, d.Path)));
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    private static readonly ShareDefinition DocsShare = new("docs", "/srv/docs");
    private static readonly ShareDefinition HomesShare = new("users", "/srv/users") { IsUserHomes = true };

    private static FileDocument Hit(string share, string path) => new()
    {
        Id = path, FileName = Path.GetFileName(path), ShareName = share,
        AbsolutePath = "/srv/" + share + "/" + path, SharePath = path, FileType = "txt"
    };

    private static string AssertError(IActionResult result, int status)
    {
        var obj = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, obj.StatusCode);
        return Assert.IsType<ApiError>(obj.Value).Code;
    }

    private static readonly UserContext Caller = NewUser();

    private static (SearchApiController, Mock<ISearchService>) CreateController(params FileDocument[] hits)
    {
        var user = Caller;
        var users = new Mock<IUserContextFactory>();
        users.Setup(f => f.CreateByUserIdAsync(user.User.Id)).ReturnsAsync(user);

        var shares = new Mock<IShareRepository>();
        shares.Setup(r => r.GetAllEnabledAsync())
            .ReturnsAsync(new List<ShareDefinition> { DocsShare, HomesShare });

        var search = new Mock<ISearchService>();
        search.Setup(s => s.SearchAsync(It.IsAny<string>(), user, It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<int?>()))
            .ReturnsAsync(hits.ToList());

        var controller = new SearchApiController(users.Object, shares.Object, search.Object, Kaimo_File_Server.Web.Tests.Services.TestMountRouters.None(Mock.Of<Kaimo_File_Server.Core.Services.File.IFileServiceFactory>()))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.NameIdentifier, user.User.Id.ToString()) }, "test"))
                }
            }
        };
        return (controller, search);
    }

    /// <summary>
    /// share/sub/secret-inside.txt is inside the share; outside/secret-outside.txt is a
    /// sibling of the share root that must never be reached. By default the ACL allows
    /// everything, so only the path containment decides what is returned.
    /// </summary>
    private FilenameSearchService CreateFilenameSearch(Func<string, bool>? isReadable = null)
    {
        isReadable ??= _ => true;
        var sharePath = Path.Combine(_root, "share");
        Directory.CreateDirectory(Path.Combine(sharePath, "sub"));
        Directory.CreateDirectory(Path.Combine(_root, "outside"));
        File.WriteAllText(Path.Combine(sharePath, "sub", "secret-inside.txt"), "x");
        File.WriteAllText(Path.Combine(_root, "outside", "secret-outside.txt"), "x");

        var share = new ShareDefinition("share", sharePath, isEnabled: true);
        var shares = new Mock<IShareRepository>();
        shares.Setup(r => r.GetAllEnabledAsync()).ReturnsAsync(new List<ShareDefinition> { share });
        shares.Setup(r => r.GetByNameAsync("share")).ReturnsAsync(share);

        var acl = new Mock<IAclService>();
        acl.Setup(a => a.HasAccessBatchAsync(
                It.IsAny<UserContext>(), It.IsAny<Guid>(),
                It.IsAny<IReadOnlyList<(string, bool)>>(), It.IsAny<FilePermission>()))
            .ReturnsAsync((UserContext _, Guid _, IReadOnlyList<(string relativePath, bool)> items, FilePermission _) =>
                items.ToDictionary(i => i.relativePath, i => isReadable(i.relativePath)));

        var services = new ServiceCollection()
            .AddSingleton(shares.Object)
            .AddSingleton(acl.Object)
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();

        return new FilenameSearchService(
            scopes,
            new SearchAclFilter(scopes, NullLogger<SearchAclFilter>.Instance),
            NullLogger<FilenameSearchService>.Instance);
    }

    private static UserContext NewUser()
        => new(new User(Guid.NewGuid(), "Alice", "alice", "hash", "nt"), [], [], []);
}
