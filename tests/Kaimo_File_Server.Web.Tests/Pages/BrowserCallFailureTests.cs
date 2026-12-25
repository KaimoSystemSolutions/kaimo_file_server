using System.Reflection;
using System.Text.Json;
using Bunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components;
using Kaimo_File_Server.Web.Components.Layout;
using Kaimo_File_Server.Web.Components.Pages.ExternalStorage.Components;
using Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.components;
using Kaimo_File_Server.Web.Components.Pages.PublicShare;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Helpers;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using Xunit;
using FileBrowserPage = Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.FileBrowser;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>
/// A browser call that fails no longer ends the circuit, so the user must be told that the action
/// (copy, download) did not happen; and a slow transfer of file content is not a failure.
/// </summary>
public sealed class BrowserCallFailureTests : IDisposable
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private readonly BunitContext _ctx = new();
    private readonly ToastService _toasts = new();
    private readonly Mock<IFileBrowserViewModel> _vm = new();
    private readonly FileMetadata _file = new() { Name = "notes.txt", Path = "notes.txt", Size = 3 };

    public BrowserCallFailureTests()
    {
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        _ctx.Services.AddSingleton(new AssetProvider(env.Object));
        _ctx.Services.AddSingleton(_toasts);
        _ctx.Services.AddSingleton(new DateFormatService(Mock.Of<IConfigRepository>()));
        _vm.Setup(v => v.GetDownloadUrlAsync(_file)).ReturnsAsync("/download/1");
        _vm.Setup(v => v.GetSelectionDownloadUrlAsync(It.IsAny<IReadOnlyList<FileMetadata>>())).ReturnsAsync("/download/2");
        _vm.SetupGet(v => v.Items).Returns([_file]);
    }

    public void Dispose() => _ctx.Dispose();

    [Theory]
    [InlineData(typeof(ConnectionAdministration), "CopyPublicKeyAsync", "_sshPublicKey")]
    [InlineData(typeof(HashDialog), "CopyAsync", "_hash")]
    [InlineData(typeof(ShareLinkDialog), "CopyTextAsync", null)]
    public async Task FailedCopy_IsReported(Type component, string method, string? textField)
    {
        var instance = Broken(component);
        if (textField is not null) component.GetField(textField, Members)!.SetValue(instance, "text");

        await Invoke(instance, method, textField is null ? ["text"] : []);

        AssertErrorToast(Resources.Web_Detail_CopyFailed);
    }

    [Theory]
    [InlineData("DownloadFileAsync")]
    [InlineData("DownloadAllAsync")]
    [InlineData("DownloadSelectionAsync")]
    public async Task FailedDownload_IsReported(string method)
    {
        var browser = (FileBrowserPage)Broken(typeof(FileBrowserPage));
        typeof(FileBrowserPage).GetProperty(nameof(FileBrowserPage.VM))!.SetValue(browser, _vm.Object);
        ((ICollection<FileMetadata>)typeof(FileBrowserPage).GetField("_selectedItems", Members)!.GetValue(browser)!).Add(_file);

        await Invoke(browser, method, method == "DownloadFileAsync" ? [_file] : []);

        AssertErrorToast(Resources.Web_Download_StartFailed);
    }

    [Fact]
    public void PublicPages_ShowToasts()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.Services.AddScoped<ThemeService>();
        var cut = _ctx.Render<EmptyLayout>();

        cut.InvokeAsync(() => _toasts.Show("Download failed", ToastType.Error));

        cut.WaitForAssertion(() => Assert.Contains("Download failed", cut.Find(".toast--error").TextContent));
    }

    [Fact]
    public async Task Preview_SlowTransfer_IsNotCutOffByTheDefaultTimeout()
    {
        _ctx.Services.AddSingleton<IJSRuntime>(new SlowBrowser());
        _vm.Setup(v => v.ReadFileForPreviewAsync(_file)).ReturnsAsync(([1, 2, 3], "text/plain", PreviewKind.Text));
        var cut = _ctx.Render<FilePreview>(p => p.Add(c => c.VM, _vm.Object));

        await cut.InvokeAsync(() => cut.Instance.OpenFilePreview(_file));

        Assert.Equal("blob:1", cut.Find("iframe").GetAttribute("src"));
    }

    /// <summary>A component whose every browser call fails with a script error; not rendered, only its handler runs.</summary>
    private object Broken(Type component)
    {
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<It.IsAnyType>(It.IsAny<string>(), It.IsAny<object?[]?>()))
            .Throws(new JSException("blocked"));
        var instance = Activator.CreateInstance(component)!;
        component.GetProperty("JS", Members)!.SetValue(instance, js.Object);
        (component.GetProperty("Toast", Members) ?? component.GetProperty("Toasts", Members))!.SetValue(instance, _toasts);
        typeof(AppComponentBase).GetProperty("RefreshLoggerFactory", Members)!.SetValue(instance, NullLoggerFactory.Instance);
        return instance;
    }

    private static Task Invoke(object instance, string method, object[] args)
        => (Task)instance.GetType().GetMethod(method, Members)!.Invoke(instance, args)!;

    private void AssertErrorToast(string text)
    {
        var toast = Assert.Single(_toasts.Toasts);
        Assert.Equal(ToastType.Error, toast.Type);
        Assert.Equal(text, toast.Text);
    }

    /// <summary>Answers only calls that lifted the default timeout, as if the transfer took longer than that.</summary>
    private sealed class SlowBrowser : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromException<TValue>(new TaskCanceledException());

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(JsonSerializer.Deserialize<TValue>("""{"DisplayUrl":"blob:1"}""")!);
    }
}
