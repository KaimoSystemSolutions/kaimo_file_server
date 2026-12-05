using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Users;

/// <summary>
/// User details → "Language &amp; region" of the own account: the choices are validated and
/// always written to the signed-in user (never to the user shown), "" meaning "default".
/// </summary>
public partial class UserRegionPreferencesViewModelTests
{
    private readonly User _anna = new(Guid.NewGuid(), "Anna", "anna", "pw", "nt");
    private readonly Mock<IUserRepository> _users = new();

    [GeneratedRegex("\"(Web_User_Region_\\w+)\"")]
    private static partial Regex RegionKey();

    private UserRegionPreferencesViewModel Vm(Guid? signedIn)
    {
        var claims = signedIn is { } id ? new[] { new Claim(ClaimTypes.NameIdentifier, id.ToString()) } : [];
        var authState = new Mock<AuthenticationStateProvider>();
        authState.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity(claims, signedIn is null ? null : "test"))));
        var config = new Mock<IConfigRepository>();
        config.Setup(c => c.GetStringAsync("app.language", "de")).ReturnsAsync("de");
        return new UserRegionPreferencesViewModel(authState.Object, _users.Object, config.Object,
            NullLogger<UserRegionPreferencesViewModel>.Instance);
    }

    [Fact]
    public async Task Load_shows_the_stored_choices_and_blank_for_defaults()
    {
        _anna.PreferredLanguage = "en";
        _anna.PreferredTimeZone = "Europe/Berlin";
        var vm = Vm(_anna.Id);

        await vm.LoadAsync(_anna);

        Assert.Equal("en", vm.Language);
        Assert.Equal("", vm.DateFormat);
        Assert.Equal("", vm.TimeFormat);
        Assert.Equal("Europe/Berlin", vm.TimeZone);
        Assert.Equal("de", vm.GlobalLanguage);
    }

    [Fact]
    public async Task Save_writes_the_choices_of_the_signed_in_user_and_blank_as_null()
    {
        var vm = Vm(_anna.Id);
        await vm.LoadAsync(_anna);
        vm.Language = "en";
        vm.DateFormat = "european";
        vm.TimeFormat = "";
        vm.TimeZone = "America/New_York";

        Assert.True(await vm.SaveAsync());

        _users.Verify(u => u.UpdateRegionPreferencesAsync(_anna.Id, "en", "european", null, "America/New_York"), Times.Once);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task Save_always_targets_the_signed_in_user()
    {
        var other = Guid.NewGuid();
        var vm = Vm(other);
        await vm.LoadAsync(_anna);
        vm.Language = "en";

        Assert.True(await vm.SaveAsync());

        _users.Verify(u => u.UpdateRegionPreferencesAsync(other, "en", null, null, null), Times.Once);
        _users.Verify(u => u.UpdateRegionPreferencesAsync(_anna.Id, It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task Save_without_a_signed_in_user_writes_nothing()
    {
        var vm = Vm(null);
        await vm.LoadAsync(_anna);

        Assert.False(await vm.SaveAsync());

        AssertNothingWritten();
        Assert.NotNull(vm.ErrorMessage);
    }

    [Theory]
    [InlineData("fr", "", "", "")]
    [InlineData("", "weird", "", "")]
    [InlineData("", "", "36h", "")]
    [InlineData("", "", "", "Not/AZone")]
    public async Task Save_rejects_unknown_values(string language, string date, string time, string zone)
    {
        var vm = Vm(_anna.Id);
        await vm.LoadAsync(_anna);
        vm.Language = language;
        vm.DateFormat = date;
        vm.TimeFormat = time;
        vm.TimeZone = zone;

        Assert.False(await vm.SaveAsync());

        AssertNothingWritten();
        Assert.NotNull(vm.ErrorMessage);
    }

    [Fact]
    public async Task Save_failure_is_reported()
    {
        _users.Setup(u => u.UpdateRegionPreferencesAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>())).ThrowsAsync(new InvalidOperationException("read-only"));
        var vm = Vm(_anna.Id);
        await vm.LoadAsync(_anna);

        Assert.False(await vm.SaveAsync());
        Assert.NotNull(vm.ErrorMessage);
    }

    [Theory]
    [InlineData("Resources.resx")]
    [InlineData("Resources.de.resx")]
    public void Every_key_exists_in_the_language_file(string resxFile)
    {
        var root = FindRepoRoot();
        var source = File.ReadAllText(Path.Combine(root,
            "src/Kaimo_File_Server.Web/Components/Pages/Users/Components/UserRegionPreferences.razor"));
        var used = RegionKey().Matches(source).Select(m => m.Groups[1].Value).ToHashSet();
        var defined = XDocument.Load(Path.Combine(root, "src/Kaimo_File_Server.Core/Language", resxFile))
            .Root!.Elements("data")
            .Where(e => !string.IsNullOrWhiteSpace(e.Element("value")?.Value))
            .Select(e => (string)e.Attribute("name")!)
            .ToHashSet();

        Assert.True(used.Count >= 6, $"Expected the region keys to be found, got {used.Count}.");
        Assert.Empty(used.Except(defined).Order());
    }

    private void AssertNothingWritten()
        => _users.Verify(u => u.UpdateRegionPreferencesAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Kaimo_File_Server.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
