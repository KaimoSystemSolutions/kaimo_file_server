using Bunit;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.Pages.Users.Components;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Users;

public partial class UserListViewModelDatabaseTests
{
    // ═══════════════════ Photo crop dialog ═══════════════════

    /// <summary>
    /// An image the browser cannot decode leaves the crop canvas empty; saving it would store a black
    /// photo. The dialog must close with the reason instead.
    /// </summary>
    [Fact]
    public async Task PhotoCrop_ImageCannotBeDecoded_ClosesWithTheReason()
    {
        using var ctx = PanelContext();
        ctx.JSInterop.SetupVoid("kaimoAvatarCrop.init", _ => true).SetException(new JSException("load-failed"));
        var sut = await EditingSut();
        var cut = ctx.Render<UserDetailsPanel>(p => p.Add(c => c.VM, sut));

        ChoosePhoto(cut);

        cut.WaitForAssertion(() => Assert.Equal(Resources.Web_Admin_Photo_InvalidType, sut.ErrorMessage));
        Assert.Empty(cut.FindAll(".avatar-crop-dialog"));
        Assert.False(sut.HasEditPhoto);
    }

    [Fact]
    public async Task PhotoCrop_ImageLoads_StaysOpenForCropping()
    {
        using var ctx = PanelContext();
        ctx.JSInterop.SetupVoid("kaimoAvatarCrop.init", _ => true).SetVoidResult();
        var sut = await EditingSut();
        var cut = ctx.Render<UserDetailsPanel>(p => p.Add(c => c.VM, sut));

        ChoosePhoto(cut);

        cut.WaitForAssertion(() => ctx.JSInterop.VerifyInvoke("kaimoAvatarCrop.init"));
        Assert.NotEmpty(cut.FindAll(".avatar-crop-dialog"));
        Assert.Null(sut.ErrorMessage);
    }

    private static void ChoosePhoto(IRenderedComponent<UserDetailsPanel> cut)
        => cut.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary([1, 2, 3], "photo.heic", contentType: "image/heic"));

    private async Task<UserListViewModel> EditingSut()
    {
        var sut = BuildGlobalAdminSut(SeedUser("admin"));
        await sut.LoadAsync();
        await sut.SelectUserAsync(sut.Users.Single(u => u.Username == "admin"));
        await sut.StartEditUserAsync();
        return sut;
    }

    private static BunitContext PanelContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(new DateFormatService(Mock.Of<IConfigRepository>()));
        return ctx;
    }
}
