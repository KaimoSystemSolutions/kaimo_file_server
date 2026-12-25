using Bunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.components;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Helpers;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>
/// Closing the preview or version dialog while it still loads removes the element that is focused
/// afterwards. The browser then reports a script error, which must not reach the circuit.
/// </summary>
public sealed class PreviewDialogFocusTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly Mock<IFileBrowserViewModel> _vm = new();
    private readonly FileMetadata _file = new() { Name = "notes.txt", Path = "notes.txt", Size = 3 };

    public PreviewDialogFocusTests()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true)
            .SetException(new JSException("Unable to focus an invalid element."));
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        _ctx.Services.AddSingleton(new AssetProvider(env.Object));
        _ctx.Services.AddSingleton(new ToastService());
        _ctx.Services.AddSingleton(new DateFormatService(Mock.Of<IConfigRepository>()));
    }

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public async Task Preview_ClosedWhileLoading_EndsQuietly()
    {
        var data = new TaskCompletionSource<(byte[], string, PreviewKind)?>();
        _vm.Setup(v => v.ReadFileForPreviewAsync(_file)).Returns(data.Task);
        var cut = _ctx.Render<FilePreview>(p => p.Add(c => c.VM, _vm.Object));

        var open = cut.InvokeAsync(() => cut.Instance.OpenFilePreview(_file));
        cut.Find(".modal-backdrop").KeyDown("Escape");
        data.SetResult(([1, 2, 3], "text/plain", PreviewKind.Text));
        await open;

        Assert.Empty(cut.FindAll(".modal-backdrop"));
    }

    [Fact]
    public async Task Versions_ClosedWhileLoading_EndsQuietly()
    {
        var versions = new TaskCompletionSource<List<FileVersion>>();
        _vm.Setup(v => v.GetFileVersionsAsync(_file)).Returns(versions.Task);
        var cut = _ctx.Render<VersionDialog>(p => p.Add(c => c.VM, _vm.Object));

        var open = cut.InvokeAsync(() => cut.Instance.Open(_file));
        cut.Find(".modal-backdrop").KeyDown("Escape");
        versions.SetResult([]);
        await open;

        Assert.Empty(cut.FindAll(".modal-backdrop"));
    }
}
