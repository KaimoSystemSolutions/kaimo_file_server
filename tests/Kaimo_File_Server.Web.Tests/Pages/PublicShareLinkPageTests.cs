using System.Globalization;
using Bunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Web.Components.Pages.PublicShare;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Security;
using Kaimo_File_Server.Web.Services.ShareLinks;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Services.Uploads;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using Kaimo_File_Server.Web.Tests.Services;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>
/// The public landing page shows "unavailable" for a used-up link right away (download and
/// upload links alike), and an upload page re-checks its link before every new selection.
/// </summary>
public sealed class PublicShareLinkPageTests : IDisposable
{
    private readonly PublicShareFixture _f = new();
    private readonly BunitContext _ctx = new();
    private readonly ToastService _toasts = new();
    private readonly PublicShareFileBrowserViewModel _folderBrowser;
    private readonly FakeLinkBrowser _browser = FakeLinkBrowser.Create();
    private readonly string _disk = Directory.CreateTempSubdirectory("kaimo-public-page-").FullName;
    private readonly CultureInfo _previousCulture = CultureInfo.CurrentUICulture;

    public PublicShareLinkPageTests()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;

        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        _ctx.Services.AddSingleton(new AssetProvider(env.Object));

        var shareLinks = _f.CreateShareLinkService();
        _ctx.Services.AddSingleton(shareLinks);
        _ctx.Services.AddSingleton(new ClientConnectionInfo { Host = "files.example.com", RemoteAddress = "10.0.0.5" });
        _ctx.Services.AddSingleton(new PublicUploadService(_f.Links.Object, _f.Shares.Object, _f.FileServices.Object,
            shareLinks, NullLogger<PublicUploadService>.Instance, new DemoModeOptions()));
        _ctx.Services.AddSingleton(_f.Shares.Object);
        _ctx.Services.AddSingleton(_folderBrowser = _f.CreateViewModel());
        _ctx.Services.AddSingleton(_toasts);
        _ctx.Services.AddSingleton(new HttpUploadTicketStore());
        _ctx.Services.AddTransient(_ => _browser.OpenTab());

        _f.FileService.Setup(s => s.ToAbsolutePath(It.IsAny<string>())).Returns<string>(p => Path.Combine(_disk, p));
        _f.FileService.Setup(s => s.CreateDirectoryAsync(It.IsAny<string>(), It.IsAny<UserContext>()))
            .Callback<string, UserContext>((p, _) => Directory.CreateDirectory(Path.Combine(_disk, p)))
            .Returns(Task.CompletedTask);
        _f.FileService.Setup(s => s.CanCreateAsync(It.IsAny<string>(), It.IsAny<UserContext>())).ReturnsAsync(true);
        Directory.CreateDirectory(Path.Combine(_disk, _f.Link.RootRelativePath));

        _f.Link.IsDirectory = false;
    }

    public void Dispose()
    {
        _ctx.Dispose();
        Directory.Delete(_disk, recursive: true);
        CultureInfo.CurrentUICulture = _previousCulture;
    }

    private IRenderedComponent<PublicShareLink> Render()
        => _ctx.Render<PublicShareLink>(p => p.Add(c => c.Token, PublicShareFixture.Token));

    private static bool ShowsUnavailable(IRenderedComponent<PublicShareLink> cut)
        => cut.Markup.Contains("Link unavailable");

    [Fact]
    public void ActiveDownloadLink_ShowsTheDownload()
    {
        var cut = Render();

        Assert.False(ShowsUnavailable(cut));
        Assert.Contains("Public folder", cut.Markup);
    }

    [Fact]
    public void DownloadTheBrowserCannotStart_IsReported()
    {
        _ctx.JSInterop.SetupVoid("filePreview.downloadFromUrl", _ => true)
            .SetException(new Microsoft.JSInterop.JSException("blocked"));
        var cut = Render();

        cut.Find("button.btn-primary").Click();

        cut.WaitForAssertion(() => Assert.Equal(ToastType.Error, Assert.Single(_toasts.Toasts).Type));
    }

    [Fact]
    public void UsedUpDownloadLink_ShowsUnavailable()
    {
        _f.Revoke("exhausted");

        Assert.True(ShowsUnavailable(Render()));
    }

    [Fact]
    public void UploadLink_WithAllFilesUsed_ShowsUnavailable()
    {
        MakeUploadLink();
        _f.Link.MaxAccessCount = 3;
        _f.Link.AccessCount = 3;

        Assert.True(ShowsUnavailable(Render()));
    }

    [Fact]
    public void UploadLink_WithQuotaUsedUp_ShowsUnavailable()
    {
        MakeUploadLink();
        _f.Link.MaxTotalBytes = 100;
        _f.Link.UploadedBytes = 100;

        Assert.True(ShowsUnavailable(Render()));
    }

    [Theory]
    [InlineData("exhausted")]
    [InlineData("disabled")]
    [InlineData("expired")]
    public void UploadLink_RevokedDuringTheVisit_NextSelectionShowsUnavailable(string how)
    {
        MakeUploadLink();
        var cut = Render();
        Assert.False(ShowsUnavailable(cut));

        _f.Revoke(how);
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("hello", "a.txt"));

        cut.WaitForAssertion(() => Assert.True(ShowsUnavailable(cut)));
        _f.Links.Verify(r => r.TryReserveUploadAsync(It.IsAny<string>(), It.IsAny<long>()), Times.Never);
    }

    /// <summary>The link check runs before the upload: a second selection meanwhile must not start another batch.</summary>
    [Fact]
    public async Task UploadLink_IsBusy_FromTheSelectionOn()
    {
        MakeUploadLink();
        var cut = Render();
        var check = new TaskCompletionSource<ShareLink?>();
        _f.Links.Setup(r => r.GetByTokenAsync(It.IsAny<string>())).Returns(check.Task);

        var upload = cut.InvokeAsync(() => cut.FindComponent<InputFile>().Instance.OnChange.InvokeAsync(
            new InputFileChangeEventArgs([])));

        cut.WaitForAssertion(() => Assert.True(cut.Find("input[type=file]").HasAttribute("disabled")));
        check.SetResult(_f.Link);
        await upload;
        Assert.False(cut.Find("input[type=file]").HasAttribute("disabled"));
    }

    // ---- One folder per name ----

    private static bool AsksForName(IRenderedComponent<PublicShareLink> cut) => cut.FindAll("#public-upload-name").Count > 0;

    private static void EnterName(IRenderedComponent<PublicShareLink> cut, string name)
    {
        cut.Find("#public-upload-name").Input(name);
        cut.Find("button.btn-primary").Click();
    }

    [Fact]
    public void PlainUploadLink_AsksForNoName()
    {
        MakeUploadLink();
        Assert.False(AsksForName(Render()));
    }

    [Fact]
    public void NamedUploadLink_AsksForTheNameFirst_AndUploadsIntoItsFolder()
    {
        MakeUploadLink(named: true);
        var cut = Render();
        Assert.True(AsksForName(cut));
        Assert.Empty(cut.FindAll("input[type=file]"));

        EnterName(cut, "Fritz");

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("#public-upload-input")));
        Assert.Contains("Fritz", cut.Markup);
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("hello", "a.txt"));
        cut.WaitForAssertion(() => _f.FileService.Verify(s => s.WriteFileAsync(
            "projects/secret/Fritz/a.txt", It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>())));
    }

    [Fact]
    public void NameEnteredByAnotherVisitorBefore_UploadsIntoTheSameFolder()
    {
        MakeUploadLink(named: true);
        Directory.CreateDirectory(Path.Combine(_disk, _f.Link.RootRelativePath, "Fritz"));
        var cut = Render();

        EnterName(cut, "Fritz");

        cut.WaitForAssertion(() => Assert.False(AsksForName(cut)));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("hello", "a.txt"));
        cut.WaitForAssertion(() => _f.FileService.Verify(s => s.WriteFileAsync(
            "projects/secret/Fritz/a.txt", It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>())));
    }

    [Fact]
    public void NameOfAFile_IsReported_AndTheVisitorCanChooseAnother()
    {
        MakeUploadLink(named: true);
        File.WriteAllText(Path.Combine(_disk, _f.Link.RootRelativePath, "fritz"), "x");
        var cut = Render();

        EnterName(cut, "Fritz");
        cut.WaitForAssertion(() => Assert.Contains("cannot be used here", cut.Find(".error-banner").TextContent));

        EnterName(cut, "Fritz B");
        cut.WaitForAssertion(() => Assert.False(AsksForName(cut)));
    }

    [Fact]
    public void SecondTab_KeepsTheName_AlsoWhenItWasStillAsking()
    {
        MakeUploadLink(named: true);
        var asking = Render();
        var first = Render();
        EnterName(first, "Fritz");
        first.WaitForAssertion(() => Assert.False(AsksForName(first)));

        Assert.False(AsksForName(Render()));            // a tab opened afterwards
        EnterName(asking, "Hans");                      // a tab that was open before
        asking.WaitForAssertion(() => Assert.False(AsksForName(asking)));
        Assert.Contains("Fritz", asking.Markup);
        Assert.False(Directory.Exists(Path.Combine(_disk, _f.Link.RootRelativePath, "Hans")));
    }

    [Fact]
    public void NameBecomesRequiredDuringTheVisit_NextSelectionAsksForIt()
    {
        MakeUploadLink();
        var cut = Render();
        _f.Link.RequireUploaderName = true;

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("hello", "a.txt"));

        cut.WaitForAssertion(() => Assert.True(AsksForName(cut)));
        _f.Links.Verify(r => r.TryReserveUploadAsync(It.IsAny<string>(), It.IsAny<long>()), Times.Never);
    }

    [Theory]
    [InlineData(ShareLinkKind.Download)]
    [InlineData(ShareLinkKind.Upload)]
    public async Task UnlockedLink_StaysUnlockedInOtherTabs_UntilThePasswordChanges(ShareLinkKind kind)
    {
        if (kind == ShareLinkKind.Upload) MakeUploadLink();
        _f.Link.PasswordHash = "hash-1";
        Assert.True(AsksForPassword(Render()));

        await _browser.OpenTab().SyncAsync(_f.Link.Id, v => v.Unlock(_f.Link, DateTimeOffset.UtcNow));
        Assert.False(AsksForPassword(Render()));

        _f.Link.PasswordHash = "hash-2";
        Assert.True(AsksForPassword(Render()));
    }

    // ---- Transfer ----

    /// <summary>The browser is asked to post the file; when that does not reach the server, the circuit delivers it.</summary>
    [Fact]
    public void FileTheBrowserCannotPost_IsReadOverTheCircuit()
    {
        MakeUploadLink(named: false);
        var stored = new Dictionary<string, string>();
        _f.FileService.Setup(s => s.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, Stream, UserContext, CancellationToken>(async (path, data, _, ct) =>
                stored[path] = await new StreamReader(data).ReadToEndAsync(ct));
        var cut = Render();

        Upload(cut, "a.txt", "b.txt");

        cut.WaitForAssertion(() => Assert.Equal(["b.txt", "a.txt"], ListedUploads(cut).OrderDescending()));
        Assert.Equal("hello", stored["projects/secret/a.txt"]);
        Assert.Equal("hello", stored["projects/secret/b.txt"]);
        Assert.Equal([(0, "a.txt", 5L), (1, "b.txt", 5L)], _ctx.JSInterop.Invocations["kaimoUpload.sendFile"]
            .Select(i => ((int)i.Arguments[1]!, (string)i.Arguments[2]!, (long)i.Arguments[3]!)));
    }

    private static (string Text, string Bar) Progress(IRenderedComponent<PublicShareLink> cut)
        => (cut.Find(".public-upload-item--running .public-upload-state").TextContent,
            cut.Find(".public-upload-bar > span").GetAttribute("style")!);

    /// <summary>A reverse proxy may pass the file on only once it holds all of it: until then only the browser knows the progress.</summary>
    [Fact]
    public async Task FileHeldBackByAProxy_ShowsWhatTheBrowserHasSent()
    {
        MakeUploadLink(named: false);
        var request = _ctx.JSInterop.SetupVoid("kaimoUpload.sendFile", _ => true);
        _f.FileService.Setup(s => s.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, Stream, UserContext, CancellationToken>((_, data, _, ct) => data.CopyToAsync(Stream.Null, ct));
        var cut = Render();
        var upload = Task.Run(() => Upload(cut, "a.txt"));   // returns only when the upload is done
        cut.WaitForAssertion(() => Assert.Single(_ctx.JSInterop.Invocations["kaimoUpload.sendFile"]));

        await cut.InvokeAsync(() => cut.Instance.OnFileSent(0, 40));
        cut.WaitForAssertion(() => Assert.Equal(("40 %", "width: 40%"), Progress(cut)));

        await cut.InvokeAsync(() => cut.Instance.OnFileSent(1, 90));   // not the file being sent
        await cut.InvokeAsync(() => cut.Instance.OnFileSent(0, 30));   // never backwards
        Assert.Equal(("40 %", "width: 40%"), Progress(cut));

        await cut.InvokeAsync(() => cut.Instance.OnFileSent(0, 100));   // the server has read nothing yet
        cut.WaitForAssertion(() => Assert.Equal(("Transferring... 0 %", "width: 0%"), Progress(cut)));

        request.SetVoidResult();
        await upload;
        Assert.Equal(["a.txt"], ListedUploads(cut));
    }

    /// <summary>Writing a large file to disk takes seconds after its last byte arrived; the bar used to stop short of the end.</summary>
    [Fact]
    public async Task ReceivedFile_ShowsThatItIsBeingSaved()
    {
        MakeUploadLink(named: false);
        var flushed = new TaskCompletionSource();
        _f.FileService.Setup(s => s.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, Stream, UserContext, CancellationToken>(async (_, data, _, ct) =>
            {
                await data.CopyToAsync(Stream.Null, ct);
                await flushed.Task;
            });
        var cut = Render();

        var upload = Task.Run(() => Upload(cut, "a.txt"));

        cut.WaitForAssertion(() => Assert.Equal(("Saving...", "width: 100%"), Progress(cut)));
        flushed.SetResult();
        await upload;
        Assert.Equal(["a.txt"], ListedUploads(cut));
    }

    /// <summary>A rate-limited link reads for minutes what a proxy took from the browser in seconds.</summary>
    [Fact]
    public async Task FileSentButNotYetRead_ShowsWhatTheServerHasRead()
    {
        MakeUploadLink(named: false);
        _ctx.JSInterop.SetupVoid("kaimoUpload.sendFile", _ => true);
        var (rest, flushed) = (new TaskCompletionSource(), new TaskCompletionSource());
        _f.FileService.Setup(s => s.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, Stream, UserContext, CancellationToken>(async (_, data, _, ct) =>
            {
                await data.ReadExactlyAsync(new byte[2], ct);
                await rest.Task;
                await data.CopyToAsync(Stream.Null, ct);
                await flushed.Task;
            });
        var cut = Render();
        var upload = Task.Run(() => Upload(cut, "a.txt"));
        cut.WaitForAssertion(() => Assert.Single(_ctx.JSInterop.Invocations["kaimoUpload.sendFile"]));

        await cut.InvokeAsync(() => cut.Instance.OnFileSent(0, 100));
        var ticket = (string)_ctx.JSInterop.Invocations["kaimoUpload.sendFile"].Single().Arguments[4]!;
        Assert.True(_ctx.Services.GetRequiredService<HttpUploadTicketStore>().TryConsume(ticket, out var stream));
        var request = stream!.ReceiveAsync(new MemoryStream("hello"u8.ToArray()));

        cut.WaitForAssertion(() => Assert.Equal(("Transferring... 40 %", "width: 40%"), Progress(cut)));
        rest.SetResult();
        cut.WaitForAssertion(() => Assert.Equal(("Saving...", "width: 100%"), Progress(cut)));

        flushed.SetResult();
        await upload;
        Assert.True(await request);
        Assert.Equal(["a.txt"], ListedUploads(cut));
    }

    /// <summary>The circuit starts the file over, so what the refused request had sent must be gone from the page at once.</summary>
    [Fact]
    public async Task RefusedRequest_StartsTheProgressOver()
    {
        MakeUploadLink(named: false);
        var request = _ctx.JSInterop.SetupVoid("kaimoUpload.sendFile", _ => true);
        var opened = new TaskCompletionSource();
        _f.FileService.Setup(s => s.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, Stream, UserContext, CancellationToken>(async (_, data, _, ct) =>
            {
                _ = await data.ReadAsync(Memory<byte>.Empty, ct);   // opens the source, reads nothing
                await opened.Task;
                await data.CopyToAsync(Stream.Null, ct);
            });
        var cut = Render();
        var upload = Task.Run(() => Upload(cut, "a.txt"));
        cut.WaitForAssertion(() => Assert.Single(_ctx.JSInterop.Invocations["kaimoUpload.sendFile"]));
        await cut.InvokeAsync(() => cut.Instance.OnFileSent(0, 60));
        cut.WaitForAssertion(() => Assert.Equal(("60 %", "width: 60%"), Progress(cut)));

        request.SetVoidResult();

        cut.WaitForAssertion(() => Assert.Equal(("0 %", "width: 0%"), Progress(cut)));
        opened.SetResult();
        await upload;
        Assert.Equal(["a.txt"], ListedUploads(cut));
    }

    // ---- Photos and videos (phones) ----

    /// <summary>Phones offer their photo library only for an input that accepts nothing but media.</summary>
    [Theory]
    [InlineData(null, "image/*,video/*")]
    [InlineData(".pdf,.jpg", "image/jpeg")]
    [InlineData(".pdf", null)]
    public void PhotoInput_AcceptsOnlyTheMediaTheLinkAllows(string? allowed, string? accept)
    {
        MakeUploadLink();
        _f.Link.AllowedExtensions = allowed;

        var cut = Render();

        Assert.Equal(accept, cut.FindAll("#public-upload-photos").SingleOrDefault()?.GetAttribute("accept"));
    }

    [Fact]
    public void PickedPhoto_IsPostedFromThePhotoInput()
    {
        MakeUploadLink(named: false);
        // The browser is asked for the file only once the storage reads it.
        _f.FileService.Setup(s => s.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()))
            .Returns<string, Stream, UserContext, CancellationToken>((_, data, _, ct) => data.CopyToAsync(Stream.Null, ct));
        var cut = Render();

        cut.FindComponents<InputFile>()[1].UploadFiles(InputFileContent.CreateFromText("hello", "a.jpg"));

        cut.WaitForAssertion(() => Assert.Equal(["a.jpg"], ListedUploads(cut)));
        Assert.Equal("public-upload-photos", Assert.Single(_ctx.JSInterop.Invocations["kaimoUpload.sendFile"]).Arguments[0]);
    }

    // ---- Earlier uploads ----

    private static string[] ListedUploads(IRenderedComponent<PublicShareLink> cut)
        => cut.FindAll(".public-upload-item--done .public-upload-name").Select(e => e.TextContent).ToArray();

    private static void Upload(IRenderedComponent<PublicShareLink> cut, params string[] names)
        => cut.FindComponent<InputFile>().UploadFiles(
            names.Select(n => InputFileContent.CreateFromText("hello", n)).ToArray());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReloadedPage_ListsTheUploadsOfThisVisitor(bool named)
    {
        MakeUploadLink(named);
        var cut = Render();
        if (named) EnterName(cut, "Fritz");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("#public-upload-input")));
        Upload(cut, "a.txt", "b.txt");
        cut.WaitForAssertion(() => Assert.False(cut.Find("input[type=file]").HasAttribute("disabled")));

        var reloaded = Render();
        Assert.Equal(["b.txt", "a.txt"], ListedUploads(reloaded));

        Upload(reloaded, "c.txt");                       // shown once, above the earlier ones
        reloaded.WaitForAssertion(() => Assert.Equal(["c.txt", "b.txt", "a.txt"], ListedUploads(reloaded)));
    }

    [Fact]
    public void FailedUpload_IsNotListedAfterAReload()
    {
        MakeUploadLink(named: false);
        _f.Link.AllowedExtensions = ".pdf";
        var cut = Render();
        Upload(cut, "a.txt", "b.pdf");
        cut.WaitForAssertion(() => Assert.False(cut.Find("input[type=file]").HasAttribute("disabled")));

        Assert.Equal(["b.pdf"], ListedUploads(Render()));
    }

    [Fact]
    public void EarlierUploads_AreHiddenUntilThePasswordIsEntered_AndFromOtherLinks()
    {
        MakeUploadLink(named: false);
        var cut = Render();
        Upload(cut, "a.txt");
        cut.WaitForAssertion(() => Assert.Equal(["a.txt"], ListedUploads(cut)));

        _f.Link.PasswordHash = "secret";
        var locked = Render();
        Assert.DoesNotContain("a.txt", locked.Markup);
        EnterPassword(locked, "secret");
        locked.WaitForAssertion(() => Assert.Equal(["a.txt"], ListedUploads(locked)));

        _f.Links.Setup(r => r.GetByTokenAsync("other")).ReturnsAsync(new ShareLink
        {
            Token = "other", ShareId = _f.Share.Id, RootRelativePath = "projects/other", DisplayName = "Other",
            CreatedByUserId = _f.Creator.Id, Kind = ShareLinkKind.Upload, IsDirectory = true,
        });
        locked.Render(p => p.Add(c => c.Token, "other"));
        locked.WaitForAssertion(() => Assert.Contains("Other", locked.Markup));
        Assert.Empty(ListedUploads(locked));
    }

    // ---- Name conflicts ----

    private const string ConflictDialog = ".public-upload-conflict-dialog";

    /// <summary>Lets the link folder hold these files, allows overwriting them and collects what is written.</summary>
    private List<string> FolderHolds(params string[] names)
    {
        _f.Link.AllowOverwrite = true;
        var files = names.ToList();
        var written = new List<string>();
        _f.FileService.Setup(s => s.ListAsync("projects/secret", It.IsAny<UserContext>()))
            .ReturnsAsync(() => files.Select(n => new FileMetadata { Name = n }).ToList());
        _f.FileService.Setup(s => s.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, UserContext, CancellationToken>((path, _, _, _) =>
            {
                var name = path["projects/secret/".Length..];
                written.Add(name);
                files.Add(name);
            })
            .Returns(Task.CompletedTask);
        return written;
    }

    private static async Task UploadAndChooseAsync(IRenderedComponent<PublicShareLink> cut, string choice, params string[] names)
    {
        var upload = Task.Run(() => Upload(cut, names));   // returns only when the upload is done
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(ConflictDialog)));
        await cut.InvokeAsync(() => cut.FindAll($"{ConflictDialog} button").Single(b => b.TextContent.Trim() == choice).Click());
        await upload;
        Assert.Empty(cut.FindAll(ConflictDialog));
    }

    [Fact]
    public void NewNames_AreUploadedWithoutAQuestion()
    {
        MakeUploadLink(named: false);
        var written = FolderHolds("other.txt");
        var cut = Render();

        Upload(cut, "a.txt", "a.txt");   // phones may name several photos alike

        cut.WaitForAssertion(() => Assert.Equal(["a.txt", "a (2).txt"], written));
        Assert.Empty(cut.FindAll(ConflictDialog));
    }

    [Theory]
    [InlineData("Overwrite", "old.txt", "new.txt")]
    [InlineData("Rename", "old (2).txt", "new.txt")]
    [InlineData("Do not upload", "new.txt")]
    public async Task TakenNames_AreHandledAsChosenForAllOfThem(string choice, params string[] expected)
    {
        MakeUploadLink(named: false);
        var written = FolderHolds("old.txt");
        var cut = Render();

        await UploadAndChooseAsync(cut, choice, "old.txt", "new.txt");

        Assert.Equal(expected, written);
    }

    [Fact]
    public async Task Overwrite_IsOfferedOnlyWhenTheLinkAllowsIt()
    {
        MakeUploadLink(named: false);
        var written = FolderHolds("old.txt");
        _f.Link.AllowOverwrite = false;
        var cut = Render();

        var upload = Task.Run(() => Upload(cut, "old.txt"));
        cut.WaitForAssertion(() => Assert.Equal(["Do not upload", "Rename"],
            cut.FindAll($"{ConflictDialog} button").Select(b => b.TextContent.Trim())));
        await cut.InvokeAsync(() => cut.FindAll($"{ConflictDialog} button").Last().Click());
        await upload;

        Assert.Equal(["old (2).txt"], written);
    }

    /// <summary>Two selected files of the same name must not replace each other.</summary>
    [Fact]
    public async Task Overwrite_ReplacesAnExistingFileOnlyOncePerSelection()
    {
        MakeUploadLink(named: false);
        var written = FolderHolds("image.jpg");
        var cut = Render();

        await UploadAndChooseAsync(cut, "Overwrite", "image.jpg", "image.jpg");

        Assert.Equal(["image.jpg", "image (2).jpg"], written);
    }

    /// <summary>Neither the question nor the list afterwards tells which files were there already.</summary>
    [Theory]
    [InlineData("Overwrite")]
    [InlineData("Rename")]
    [InlineData("Do not upload")]
    public async Task TakenNames_AreNeverTold(string choice)
    {
        MakeUploadLink(named: false);
        FolderHolds("old.txt");
        var cut = Render();
        var upload = Task.Run(() => Upload(cut, "old.txt", "new.txt"));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(ConflictDialog)));
        Assert.DoesNotContain(".txt", cut.Find(ConflictDialog).TextContent);
        Assert.DoesNotMatch(@"\d", cut.Find(ConflictDialog).TextContent);

        await cut.InvokeAsync(() => cut.FindAll($"{ConflictDialog} button").Single(b => b.TextContent.Trim() == choice).Click());
        await upload;

        Assert.Equal(["old.txt", "new.txt"], ListedUploads(cut));
        Assert.Single(cut.FindAll(".public-upload-state").Select(e => e.TextContent).Distinct());
        // After a reload either both are listed or none.
        Assert.Contains(ListedUploads(Render()).Length, new[] { 0, 2 });
    }

    [Fact]
    public async Task PageClosedDuringTheQuestion_UploadsNothing()
    {
        MakeUploadLink(named: false);
        var written = FolderHolds("old.txt");
        var cut = Render();
        var upload = Task.Run(() => Upload(cut, "old.txt", "new.txt"));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(ConflictDialog)));

        await cut.InvokeAsync(cut.Instance.Dispose);
        await upload;

        Assert.Empty(written);
    }

    // ---- Password ----

    private static bool AsksForPassword(IRenderedComponent<PublicShareLink> cut) => cut.FindAll("input[type=password]").Count > 0;

    private static void EnterPassword(IRenderedComponent<PublicShareLink> cut, string password)
    {
        cut.Find("input[type=password]").Input(password);
        cut.Find("button.btn-primary").Click();
    }

    private IRenderedComponent<PublicShareLink> RenderUnlocked(string password)
    {
        _f.Link.PasswordHash = password;
        var cut = Render();
        EnterPassword(cut, password);
        cut.WaitForAssertion(() => Assert.False(AsksForPassword(cut)));
        return cut;
    }

    /// <summary>Blazor reuses the page when only the token in the address changes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnlockingOneLink_NeverUnlocksAnother(bool withoutCookie)
    {
        _browser.Offline = withoutCookie;
        _f.Links.Setup(r => r.GetByTokenAsync("other")).ReturnsAsync(new ShareLink
        {
            Token = "other", ShareId = _f.Share.Id, RootRelativePath = "other.txt", DisplayName = "Other",
            CreatedByUserId = _f.Creator.Id, PasswordHash = "other-password",
        });
        var cut = RenderUnlocked("secret");

        cut.Render(p => p.Add(c => c.Token, "other"));
        Assert.True(AsksForPassword(cut));

        EnterPassword(cut, "secret");
        cut.WaitForAssertion(() => Assert.Contains("Wrong password", cut.Markup));
        EnterPassword(cut, "other-password");
        cut.WaitForAssertion(() => Assert.False(AsksForPassword(cut)));
    }

    [Fact]
    public async Task SecondSubmitDuringTheUnlock_IsIgnored()
    {
        _f.Link.PasswordHash = "secret";
        var cut = Render();
        var post = new TaskCompletionSource();
        _browser.Slow = post.Task;

        EnterPassword(cut, "secret");
        Assert.True(cut.Find("button.btn-primary").HasAttribute("disabled"));
        await cut.Find("input[type=password]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        Assert.DoesNotContain("Wrong password", cut.Markup);
        _f.Passwords.Verify(p => p.VerifyPassword(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        post.SetResult();
        cut.WaitForAssertion(() => Assert.False(AsksForPassword(cut)));
    }

    [Fact]
    public void PasswordChangedDuringTheVisit_DownloadAsksForTheNewOne()
    {
        var cut = RenderUnlocked("old");
        _f.Link.PasswordHash = "new";

        cut.Find("button.btn-primary").Click();

        cut.WaitForAssertion(() => Assert.True(AsksForPassword(cut)));
        Assert.DoesNotContain(_ctx.JSInterop.Invocations, i => i.Identifier == "filePreview.downloadFromUrl");
        EnterPassword(cut, "new");
        cut.WaitForAssertion(() => Assert.False(AsksForPassword(cut)));
    }

    [Fact]
    public void PasswordChangedDuringTheVisit_UploadAsksForTheNewOne()
    {
        MakeUploadLink(named: false);
        var cut = RenderUnlocked("old");
        _f.Link.PasswordHash = "new";

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("hello", "a.txt"));

        cut.WaitForAssertion(() => Assert.True(AsksForPassword(cut)));
        _f.Links.Verify(r => r.TryReserveUploadAsync(It.IsAny<string>(), It.IsAny<long>()), Times.Never);
    }

    [Fact]
    public void PasswordChangedWhileThePageAsks_OnlyTheNewOneUnlocks()
    {
        // The store returns a new object per read, so the page still holds the old hash.
        ShareLink Stored(string password) => new()
        {
            Id = _f.Link.Id, Token = PublicShareFixture.Token, ShareId = _f.Share.Id, RootRelativePath = "a.txt",
            DisplayName = "File", CreatedByUserId = _f.Creator.Id, PasswordHash = password,
        };
        var current = "old";
        _f.Links.Setup(r => r.GetByTokenAsync(PublicShareFixture.Token)).ReturnsAsync(() => Stored(current));
        var cut = Render();
        current = "new";

        EnterPassword(cut, "old");
        cut.WaitForAssertion(() => Assert.Contains("Wrong password", cut.Markup));
        EnterPassword(cut, "new");
        cut.WaitForAssertion(() => Assert.False(AsksForPassword(cut)));
    }

    [Fact]
    public async Task PasswordChangedDuringTheVisit_FolderBrowserLeadsBackToThePassword()
    {
        var cut = RenderUnlocked("old");
        _folderBrowser.Initialize(_f.Link);
        _f.Link.PasswordHash = "new";

        await _folderBrowser.LoadShareAsync(_f.Share.Name);

        cut.WaitForAssertion(() => Assert.True(AsksForPassword(cut)));
    }

    [Fact]
    public async Task LinkRevokedDuringTheVisit_FolderBrowserStillLeadsToUnavailable()
    {
        var cut = RenderUnlocked("old");
        _folderBrowser.Initialize(_f.Link);
        _f.Revoke("disabled");

        await _folderBrowser.LoadShareAsync(_f.Share.Name);

        cut.WaitForAssertion(() => Assert.True(ShowsUnavailable(cut)));
    }

    private void MakeUploadLink(bool named)
    {
        MakeUploadLink();
        _f.Link.RequireUploaderName = named;
        _f.Links.Setup(r => r.TryReserveUploadAsync(It.IsAny<string>(), It.IsAny<long>())).ReturnsAsync(_f.Link);
    }

    private void MakeUploadLink()
    {
        _f.Link.Kind = ShareLinkKind.Upload;
        _f.Link.IsDirectory = true;
    }
}
