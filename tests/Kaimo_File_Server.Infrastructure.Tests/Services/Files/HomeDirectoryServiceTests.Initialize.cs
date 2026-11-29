using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Xunit;
using Kaimo_File_Server.Infrastructure.Services.Files;

namespace Kaimo_File_Server.Infrastructure.Tests.Services.Files;

/// <summary>Startup initialization: the home-folder share is created on the first pool without any admin action.</summary>
public sealed partial class HomeDirectoryServiceTests
{
    [Fact]
    public async Task InitializeAsync_NotConfigured_CreatesShareOnFirstPoolAndProvisionsHomes()
    {
        var alice = AddUser("alice");
        var pool1 = Path.Combine(_root, "pool01");
        var pool2 = Path.Combine(_root, "pool02");
        Directory.CreateDirectory(pool1);
        Directory.CreateDirectory(pool2);

        await _sut.InitializeAsync([pool2, pool1]);

        var share = await _sut.GetHomesShareAsync();
        Assert.NotNull(share);
        Assert.Equal(Path.Combine(pool1, HomeDirectoryService.ShareName), share.Path);
        Assert.True(share.IsEnabled);
        Assert.True(Directory.Exists(Path.Combine(share.Path, HomeDirectoryService.HomePathOf(alice.Id))));
    }

    [Fact]
    public async Task InitializeAsync_AlreadyConfigured_KeepsTheCurrentPool()
    {
        var alice = AddUser("alice");
        var poolA = Path.Combine(_root, "pool-a");
        var poolB = Path.Combine(_root, "pool-b");
        Directory.CreateDirectory(poolA);
        Directory.CreateDirectory(poolB);
        await _sut.ConfigureAsync(poolB, alice.Id);

        await _sut.InitializeAsync([poolA, poolB]);

        Assert.Single(_shares);
        Assert.Equal(Path.Combine(poolB, HomeDirectoryService.ShareName), _shares[0].Path);
        Assert.False(Directory.Exists(Path.Combine(poolA, HomeDirectoryService.ShareName)));
    }

    [Fact]
    public async Task InitializeAsync_AlreadyConfigured_ProvisionsHomesOfNewUsers()
    {
        var alice = AddUser("alice");
        await _sut.ConfigureAsync(_root, alice.Id);
        var bob = AddUser("bob");

        await _sut.InitializeAsync([_root]);

        var share = await _sut.GetHomesShareAsync();
        Assert.True(Directory.Exists(Path.Combine(share!.Path, HomeDirectoryService.HomePathOf(bob.Id))));
    }

    [Fact]
    public async Task Backfill_forgets_former_accounts_without_a_home_folder()
    {
        var admin = AddUser("admin");
        await _sut.ConfigureAsync(_root, admin.Id);
        var share = (await _sut.GetHomesShareAsync())!;
        var withHome = Guid.NewGuid();
        var withoutHome = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(share.Path, HomeDirectoryService.HomePathOf(withHome)));
        _deleted[withHome] = Former("kept");
        _deleted[withoutHome] = Former("gone");

        await _sut.BackfillAsync();

        Assert.Equal(withHome, Assert.Single(_deleted).Key);
    }

    [Fact]
    public async Task Backfill_keeps_former_accounts_while_the_share_folder_is_missing()
    {
        var admin = AddUser("admin");
        await _sut.ConfigureAsync(_root, admin.Id);
        var share = (await _sut.GetHomesShareAsync())!;
        Directory.Delete(share.Path, recursive: true);           // pool not mounted
        var former = Guid.NewGuid();
        _deleted[former] = Former("kept");

        await _sut.BackfillAsync();

        Assert.True(_deleted.ContainsKey(former));
    }

    [Fact]
    public async Task Backfill_keeps_former_accounts_while_the_pool_volume_is_missing()
    {
        // An unmounted pool leaves its folder on the root filesystem (homes recreated there),
        // so the share folder exists but holds none of the real homes.
        var admin = AddUser("admin");
        await _sut.ConfigureAsync(_root, admin.Id);
        var former = Guid.NewGuid();
        _deleted[former] = Former("kept");
        _sut.IsOnRootFileSystem = _ => true;

        await _sut.BackfillAsync();

        Assert.True(_deleted.ContainsKey(former));
    }

    private static DeletedUserRecord Former(string username)
        => new(username, username, [], DateTime.UtcNow, null);

    [Fact]
    public async Task InitializeAsync_NoExistingPool_CreatesNothing()
    {
        // A pool that is not mounted must never be recreated on the root file system.
        var missing = Path.Combine(_root, "not-mounted");

        await _sut.InitializeAsync([missing]);
        await _sut.InitializeAsync([]);

        Assert.Null(await _sut.GetHomesShareAsync());
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task InitializeAsync_NameTakenByARegularShare_LeavesItAlone()
    {
        var pool = Path.Combine(_root, "pool01");
        Directory.CreateDirectory(pool);
        _shares.Add(new ShareDefinition(
            HomeDirectoryService.ShareName, Path.Combine(_root, "other"), WellKnownGUIDs.DEPARTMENT_GLOBAL,
            isEnabled: true, isShareHidden: false, isRecycleEnabled: false));

        await _sut.InitializeAsync([pool]);

        Assert.Null(await _sut.GetHomesShareAsync());
        Assert.Single(_shares);
    }
}
