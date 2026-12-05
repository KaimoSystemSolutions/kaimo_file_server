using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Repositories.Identity;

/// <summary>
/// A user's own language / date format / time format / time zone are stored on the account,
/// so every browser and device the user signs in from shows the same; null means "default".
/// </summary>
public sealed class UserRegionPreferencesRepositoryTests : DatabaseTestBase
{
    [Fact]
    public async Task Preferences_are_stored_and_read_back()
    {
        var user = SeedUser("anna");

        await UserRepo().UpdateRegionPreferencesAsync(user.Id, "en", "european", "12h", "Europe/Berlin");

        var stored = await UserRepo().GetByIdAsync(user.Id);
        Assert.Equal("en", stored!.PreferredLanguage);
        Assert.Equal("european", stored.PreferredDateFormat);
        Assert.Equal("12h", stored.PreferredTimeFormat);
        Assert.Equal("Europe/Berlin", stored.PreferredTimeZone);
        Assert.Equal("en", await UserRepo().GetPreferredLanguageAsync(user.Id));
    }

    [Fact]
    public async Task Null_resets_to_the_defaults()
    {
        var user = SeedUser("anna");
        await UserRepo().UpdateRegionPreferencesAsync(user.Id, "en", "european", "12h", "Europe/Berlin");

        await UserRepo().UpdateRegionPreferencesAsync(user.Id, null, null, null, null);

        var stored = await UserRepo().GetByIdAsync(user.Id);
        Assert.Null(stored!.PreferredLanguage);
        Assert.Null(stored.PreferredDateFormat);
        Assert.Null(stored.PreferredTimeFormat);
        Assert.Null(stored.PreferredTimeZone);
        Assert.Null(await UserRepo().GetPreferredLanguageAsync(user.Id));
    }

    [Fact]
    public async Task Unknown_user_has_no_language()
        => Assert.Null(await UserRepo().GetPreferredLanguageAsync(Guid.NewGuid()));

    [Fact]
    public async Task Other_users_are_untouched()
    {
        var anna = SeedUser("anna");
        var ben = SeedUser("ben");

        await UserRepo().UpdateRegionPreferencesAsync(anna.Id, "en", null, null, null);

        Assert.Null(await UserRepo().GetPreferredLanguageAsync(ben.Id));
    }
}
