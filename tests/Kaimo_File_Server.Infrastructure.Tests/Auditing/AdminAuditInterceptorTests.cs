using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Notifications;
using Kaimo_File_Server.Infrastructure.Repositories.ClientSync;
using Kaimo_File_Server.Infrastructure.Repositories.Files;
using Kaimo_File_Server.Infrastructure.Repositories.Identity;
using Kaimo_File_Server.Infrastructure.Repositories.Shares;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Auditing;

/// <summary>
/// Administrative changes made through the production repositories end up in the audit log, in the
/// same transaction, with names instead of ids, only what really changed, and never a secret.
/// </summary>
public sealed class AdminAuditInterceptorTests : DatabaseTestBase
{
    private static readonly AuditActor Admin = new(Guid.NewGuid(), "admin", SecurityChannel.Web);

    private TestDbContextFactory Audited() => FactoryWith(new AdminAuditInterceptor());

    private ConfigRepository Config() => new(Audited(), new MemoryCache(new MemoryCacheOptions()));

    private List<AuditEntry> Entries()
    {
        using var db = NewContext();
        return db.AuditEntries.OrderBy(e => e.Id).ToList();
    }

    private Group SeedGroup(string name)
    {
        var group = new Group(Guid.NewGuid(), name);
        using var db = NewContext();
        db.Groups.Add(group);
        db.SaveChanges();
        return group;
    }

    // Several rules share a name such as "Default"; only the event tells them apart.
    [Fact]
    public async Task MailRule_IsNamedByItsEvent()
    {
        await using (var db = Audited().CreateDbContext())
        {
            db.MailRules.Add(new Core.Domain.Notifications.MailRule { EventType = "device.registered", Name = "Default" });
            await db.SaveChangesAsync();
        }

        Assert.Equal("device.registered (Default)", Assert.Single(Entries()).TargetName);
    }

    // ── Who ──

    [Fact]
    public async Task Entry_NamesTheActor_AndTheRun()
    {
        var user = SeedUser("anna");
        var run = Guid.NewGuid();

        using (AuditActor.Use(Admin with { CorrelationId = run }))
            await new UserRepository(Audited()).UpdateProfileAsync(user.Id, "", "anna@example.test", false, true);

        var entry = Assert.Single(Entries());
        Assert.Equal((Admin.UserId, "admin", SecurityChannel.Web, run),
            (entry.ActorUserId, entry.ActorName, entry.Channel, entry.CorrelationId));
        Assert.Equal((AuditAction.Changed, AuditTargetType.User, "anna", user.Id.ToString()),
            (entry.Action, entry.TargetType, entry.TargetName, entry.TargetId));
        Assert.Contains("IsEnabled: true", entry.Before);
        Assert.Contains("IsEnabled: false", entry.After);
        Assert.Contains("Email: anna@example.test", entry.After);
        Assert.DoesNotContain("CanChangePassword", entry.After);
    }

    [Fact]
    public async Task WithoutAUser_TheServerItselfIsTheActor()
    {
        await new DepartmentRepository(Audited()).CreateAsync(new Core.Domain.Department.Department("Sales"));

        var entry = Assert.Single(Entries());
        Assert.Null(entry.ActorName);
        Assert.Null(entry.Channel);
    }

    [Fact]
    public async Task Actor_FlowsIntoBackgroundWork_AndEndsWithItsScope()
    {
        using (AuditActor.Use(Admin))
            Assert.Equal(Admin, await Task.Run(() => AuditActor.Current));

        Assert.Null(AuditActor.Current);
    }

    // ── What ──

    [Fact]
    public async Task DetachedUpdate_IsComparedWithTheStoredRow()
    {
        var department = SeedDepartment("Sales");
        department.Name = "Marketing";

        await new DepartmentRepository(Audited()).UpdateAsync(department);

        var entry = Assert.Single(Entries());
        Assert.Equal(("Name: Sales", "Name: Marketing"), (entry.Before, entry.After));
    }

    [Fact]
    public async Task SavingWithoutAChange_RecordsNothing()
    {
        var department = SeedDepartment("Sales");

        await new DepartmentRepository(Audited()).UpdateAsync(department);

        Assert.Empty(Entries());
    }

    [Fact]
    public async Task CreateAndDelete_KeepTheValues()
    {
        var parent = SeedDepartment("Company");
        var department = new Core.Domain.Department.Department("Sales", parentDepartmentId: parent.Id);
        var repository = new DepartmentRepository(Audited());

        await repository.CreateAsync(department);
        await repository.DeleteAsync(department.Id);

        var entries = Entries();
        Assert.Equal([AuditAction.Created, AuditAction.Deleted], entries.Select(e => e.Action));
        Assert.Contains("ParentDepartmentId: Company", entries[0].After);
        Assert.Null(entries[0].Before);
        Assert.Equal(entries[0].After, entries[1].Before);
        Assert.Null(entries[1].After);
    }

    [Fact]
    public async Task FailedSave_LeavesNoEntry()
    {
        SeedUser("anna");

        await Assert.ThrowsAsync<DbUpdateException>(() => new UserRepository(Audited())
            .CreateAsync(new User(Guid.NewGuid(), "Other", "anna", "hash", "nt")));

        Assert.Empty(Entries());
    }

    [Fact]
    public async Task RetryOnTheSameContext_RecordsOnce()
    {
        SeedUser("anna");
        await using var db = Audited().CreateDbContext();
        var duplicate = new User(Guid.NewGuid(), "Other", "anna", "hash", "nt");
        db.Users.Add(duplicate);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        db.Entry(duplicate).Property(u => u.Username).CurrentValue = "bert";
        await db.SaveChangesAsync();

        Assert.Equal("bert", Assert.Single(Entries()).TargetName);
    }

    [Fact]
    public void SynchronousSave_IsRecordedToo()
    {
        using var db = Audited().CreateDbContext();
        db.Groups.Add(new Group(Guid.NewGuid(), "Staff"));
        db.SaveChanges();

        Assert.Equal((AuditAction.Created, AuditTargetType.Group), (Entries()[0].Action, Entries()[0].TargetType));
    }

    // ── Permissions ──

    [Fact]
    public async Task Acl_GrantChangeRevoke_NameFileAndPrincipal()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("projects");
        var file = SeedFileWithAcl(share.Id, "plans/2027", true, anna.Id);
        var repository = new AclRepository(Audited());
        var ace = new AccessEntry(anna.Id, AclEntryType.Allow, FilePermission.ReadAll, AclInheritance.Everything) { FileMetadataId = file.Id };

        await repository.AddAsync(ace);
        ace.Permissions = FilePermission.FullControl;
        await repository.UpdateAsync(ace);
        await repository.DeleteAsync(ace.Id);

        var entries = Entries();
        Assert.Equal([AuditAction.PermissionGranted, AuditAction.PermissionChanged, AuditAction.PermissionRevoked], entries.Select(e => e.Action));
        Assert.All(entries, e => Assert.Equal((AuditTargetType.FileOrFolder, "projects/plans/2027"), (e.TargetType, e.TargetName)));
        Assert.Equal((null, "anna: Allow ReadAll (Everything)"), (entries[0].Before, entries[0].After));
        Assert.Equal(("anna: Allow ReadAll (Everything)", "anna: Allow FullControl (Everything)"), (entries[1].Before, entries[1].After));
        Assert.Equal(("anna: Allow FullControl (Everything)", null), (entries[2].Before, entries[2].After));
    }

    [Fact]
    public async Task ReplacedAcl_RecordsOnlyTheDifference()
    {
        var (anna, bert) = (SeedUser("anna"), SeedUser("bert"));
        var share = SeedShare("projects");
        AccessEntry Ace(User user, FilePermission permissions) => new(user.Id, AclEntryType.Allow, permissions, AclInheritance.Everything);
        var file = SeedFileWithAcl(share.Id, "", true, anna.Id, Ace(anna, FilePermission.ReadAll), Ace(bert, FilePermission.ReadAll));

        await using (var db = Audited().CreateDbContext())
        {
            db.AccessEntries.RemoveRange(await db.AccessEntries.Where(e => e.FileMetadataId == file.Id).ToListAsync());
            foreach (var ace in new[] { Ace(anna, FilePermission.ReadAll), Ace(bert, FilePermission.FullControl) })
            {
                ace.FileMetadataId = file.Id;
                db.AccessEntries.Add(ace);
            }
            await db.SaveChangesAsync();
        }

        var entry = Assert.Single(Entries());
        Assert.Equal((AuditAction.PermissionChanged, "projects"), (entry.Action, entry.TargetName));
        Assert.StartsWith("bert: ", entry.After);
    }

    [Fact]
    public async Task Groups_SetAgain_RecordOnlyWhoCameAndWent()
    {
        var anna = SeedUser("anna");
        var (kept, left, joined) = (SeedGroup("Kept"), SeedGroup("Left"), SeedGroup("Joined"));
        await UserRepo().SetGroupsForUserAsync(anna.Id, [kept.Id, left.Id]);

        await new UserRepository(Audited()).SetGroupsForUserAsync(anna.Id, [kept.Id, joined.Id]);
        await new GroupRepository(Audited()).RemoveMemberAsync(kept.Id, anna.Id);

        Assert.Equal(
            [(AuditAction.MemberAdded, "Joined", null, "anna"), (AuditAction.MemberRemoved, "Kept", "anna", null), (AuditAction.MemberRemoved, "Left", "anna", null)],
            Entries().Select(e => (e.Action, e.TargetName, e.Before, e.After)).OrderBy(e => e.TargetName));
        await using var db = NewContext();
        Assert.Equal(joined.Id, (await db.UserGroups.SingleAsync(g => g.UserId == anna.Id)).GroupId);
    }

    [Fact]
    public async Task RoleAssignments_NameRoleAndScope()
    {
        var anna = SeedUser("anna");
        var group = SeedGroup("Staff");
        var department = SeedDepartment("Sales");
        var role = await RoleRepo().CreateAsync(new Role(Guid.NewGuid(), "Operator", ManagementPermission.None));
        var repository = new ScopedRoleAssignmentRepository(Audited());

        var global = await repository.CreateAsync(ScopedRoleAssignment.Global(anna.Id, role.Id));
        await repository.CreateAsync(ScopedRoleAssignment.ForDepartment(group.Id, role.Id, department.Id));
        await repository.DeleteAsync(global.Id);

        var entries = Entries();
        Assert.Equal((AuditAction.RoleAssigned, AuditTargetType.User, "anna", "Operator (Global)"),
            (entries[0].Action, entries[0].TargetType, entries[0].TargetName, entries[0].After));
        Assert.Equal((AuditTargetType.Group, "Staff", "Operator (Department Sales)"),
            (entries[1].TargetType, entries[1].TargetName, entries[1].After));
        Assert.Equal((AuditAction.RoleRemoved, "Operator (Global)"), (entries[2].Action, entries[2].Before));
    }

    // ── Accounts ──

    [Fact]
    public async Task PasswordChange_IsRecordedWithoutTheHash_AndStillTakesEffect()
    {
        var anna = SeedUser("anna");

        await new UserRepository(Audited()).UpdatePasswordAsync(anna.Id, "new-hash", "new-nt", changedByUser: true);

        var entry = Assert.Single(Entries());
        Assert.Equal((AuditAction.PasswordChanged, "anna", null, null), (entry.Action, entry.TargetName, entry.Before, entry.After));
        await using var db = NewContext();
        var stored = await db.Users.SingleAsync(u => u.Id == anna.Id);
        Assert.Equal(("new-hash", "new-nt", false), (stored.PasswordHash, stored.NtHash, stored.MustChangePassword));
        Assert.NotEqual(anna.SecurityStamp, stored.SecurityStamp);
    }

    [Fact]
    public async Task Rename_SmbUnlock_AndDelete_AreRecorded()
    {
        var anna = SeedUser("anna", "Anna");
        var repository = new UserRepository(Audited());

        await repository.UpdateNameAsync(anna.Id, "Anna B.");
        await repository.RequestSmbUnlockAsync(anna.Id, DateTime.UtcNow);
        await repository.DeleteAsync(anna.Id, "admin");

        var entries = Entries();
        Assert.Equal([AuditAction.Changed, AuditAction.SmbLockLifted, AuditAction.Deleted], entries.Select(e => e.Action));
        Assert.Equal(("Name: Anna", "Name: Anna B."), (entries[0].Before, entries[0].After));
        Assert.DoesNotContain("hash", entries[2].Before);
    }

    [Fact]
    public async Task SecondFactor_EnableRenewCodesRemove()
    {
        var anna = SeedUser("anna");
        var repository = new SecondFactorRepository(Audited());

        Assert.True(await repository.ConfirmAsync(anna.Id, "protected-secret", 1, ["a", "b"], DateTime.UtcNow));
        await repository.ReplaceRecoveryCodesAsync(anna.Id, ["c", "d"]);
        Assert.True(await repository.DeleteAsync(anna.Id));
        Assert.False(await repository.DeleteAsync(anna.Id));

        Assert.Equal([AuditAction.SecondFactorEnabled, AuditAction.RecoveryCodesRenewed, AuditAction.SecondFactorRemoved], Entries().Select(e => e.Action));
        Assert.All(Entries(), e => Assert.Equal(("anna", null, null), (e.TargetName, e.Before, e.After)));
    }

    [Fact]
    public async Task PersonalPreferences_AreNotAudited()
    {
        var anna = SeedUser("anna");

        await new UserRepository(Audited()).UpdateRegionPreferencesAsync(anna.Id, "de", null, null, null);

        Assert.Empty(Entries());
    }

    [Fact]
    public async Task Device_LastSeenIsNoise_RemovalIsNot()
    {
        var anna = SeedUser("anna");
        var repository = new SyncDeviceRepository(Audited());
        var device = await repository.CreateAsync(new Core.Domain.ClientSync.SyncDevice { UserId = anna.Id, DisplayName = "Phone", Platform = "android" });

        device.LastSeenUtc = DateTime.UtcNow.AddMinutes(5);
        await repository.UpdateAsync(device);
        Assert.True(await repository.DeleteAsync(device.Id));
        Assert.False(await repository.DeleteAsync(device.Id));

        Assert.Equal([AuditAction.Created, AuditAction.Deleted], Entries().Select(e => e.Action));
        Assert.Contains("UserId: anna", Entries()[0].After);
    }

    // ── Configuration ──

    [Fact]
    public async Task Setting_ShowsOnlyTheChangedFields_AndMasksSecrets()
    {
        using var _ = AuditActor.Use(Admin);
        var settings = new SmtpSettings { Host = "mail.example.test", Username = "relay", EncryptedPassword = "cipher-one" };
        await Config().SetAsync(SmtpSettings.ConfigKey, settings);
        await Config().SetAsync(SmtpSettings.ConfigKey, settings with { Port = 465, EncryptedPassword = "cipher-two" });

        var entries = Entries();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal((AuditAction.Changed, AuditTargetType.Setting, SmtpSettings.ConfigKey), (e.Action, e.TargetType, e.TargetName)));
        Assert.All(entries, e => Assert.DoesNotContain("cipher", e.Before + e.After));
        Assert.Equal(["Port: 587", "EncryptedPassword: ***"], entries[1].Before!.Split('\n').OrderByDescending(l => l.Length < 12));
        Assert.Contains("Port: 465", entries[1].After);
        Assert.DoesNotContain("Host", entries[1].After);
    }

    [Fact]
    public async Task Setting_WithoutAUser_IsRuntimeState()
    {
        await Config().SetAsync("services.smb.enabled", true);

        Assert.Empty(Entries());
    }

    [Theory]
    [InlineData("services.smb.status")]
    [InlineData("runtime.host.heartbeat")]
    [InlineData("users.deleted")]
    [InlineData("search.local.cursor")]
    [InlineData(AuditRetentionService.ConfigKey)]
    public async Task RuntimeState_WrittenDuringAUserAction_IsNotAudited(string key)
    {
        using var _ = AuditActor.Use(Admin);

        await Config().SetAsync(key, "x");

        Assert.Empty(Entries());
    }

    // A form writes all its settings. Those that never had a row until now had their default in effect.
    [Fact]
    public async Task SettingSavedForTheFirstTime_IsComparedWithItsDefault()
    {
        var config = Config();
        await config.GetBoolAsync("services.smb.enabled", true);
        await config.GetBoolAsync("services.webdav.enabled", false);
        using (AuditActor.Use(Admin))
        {
            await config.SetAsync("services.smb.enabled", true);
            await config.SetAsync("services.webdav.enabled", true);
        }

        var entry = Assert.Single(Entries());
        Assert.Equal(("services.webdav.enabled", "false", "true"), (entry.TargetName, entry.Before, entry.After));
    }

    [Fact]
    public async Task JsonSettingSavedForTheFirstTime_ShowsOnlyTheChangedFields()
    {
        var config = Config();
        var settings = await config.GetFreshAsync(SmtpSettings.ConfigKey, SmtpSettings.Default());
        using (AuditActor.Use(Admin))
            await config.SetAsync(SmtpSettings.ConfigKey, settings with { Host = "mail.example.test" });

        var entry = Assert.Single(Entries());
        Assert.Equal((null, "Host: mail.example.test"), (entry.Before, entry.After));
    }

    [Fact]
    public async Task ListInASetting_IsComparedByItem_NotByPosition()
    {
        const string first = """{"Id":"11111111-0000-0000-0000-000000000000","Name":"First","Enabled":true}""";
        const string second = """{"Id":"22222222-0000-0000-0000-000000000000","Name":"Second","Enabled":true}""";
        await Config().SetAsync("rules", $$"""{"Rules":[{{first}},{{second}}]}""");
        using (AuditActor.Use(Admin))
            await Config().SetAsync("rules", $$"""{"Rules":[{{second.Replace("true", "false")}}]}""");

        var entry = Assert.Single(Entries());
        Assert.Equal(("Rules[First].Name: First\nRules[First].Enabled: true\nRules[Second].Enabled: true", "Rules[Second].Enabled: false"),
            (entry.Before, entry.After));
    }

    // Derived from another field, so it would show one change twice.
    [Fact]
    public async Task ComputedValues_AreNoChangeOfTheirOwn()
    {
        var config = Config();
        await config.GetAsync(SecondFactorPolicy.ConfigKey, SecondFactorPolicy.Default());
        using (AuditActor.Use(Admin))
        {
            await config.SetAsync(SecondFactorPolicy.ConfigKey, new SecondFactorPolicy { Issuer = "Acme" });
            await config.SetAsync(SearchConfigKeys.EngineKey, "Elasticsearch");
            await config.SetAsync(SearchConfigKeys.ElasticEnabledKey, true);
        }

        Assert.Equal([(SecondFactorPolicy.ConfigKey, "Issuer: Acme"), (SearchConfigKeys.EngineKey, "Elasticsearch")],
            Entries().Select(e => (e.TargetName, e.After)));
    }

    // An update adds a field: the stored JSON lacks it until the next save, which is no change by the user.
    [Fact]
    public async Task JsonSettingOfAnOlderVersion_ShowsOnlyTheChangedFields()
    {
        await Config().SetAsync(SmtpSettings.ConfigKey, """{"Host":"old.example.test","Retired":1}""");
        using (AuditActor.Use(Admin))
            await Config().SetAsync(SmtpSettings.ConfigKey, new SmtpSettings { Host = "new.example.test" });

        var entry = Assert.Single(Entries());
        Assert.Equal(("Host: old.example.test", "Host: new.example.test"), (entry.Before, entry.After));
    }

    [Fact]
    public async Task PlainSetting_ShowsBothValues()
    {
        using var _ = AuditActor.Use(Admin);
        await Config().SetAsync("services.smb.enabled", true);
        await Config().SetAsync("services.smb.enabled", false);

        Assert.Equal((null, "true"), (Entries()[0].Before, Entries()[0].After));
        Assert.Equal(("true", "false"), (Entries()[1].Before, Entries()[1].After));
    }

    // Strings are stored as they are, not as JSON.
    [Theory]
    [InlineData("system.timezone", "UTC", "Europe/Berlin")]
    [InlineData("app.language", "en", "de")]
    [InlineData("logging.level", "Information", "Debug")]
    public async Task TextSetting_ShowsBothValues(string key, string before, string after)
    {
        using var _ = AuditActor.Use(Admin);
        await Config().SetAsync(key, before);
        await Config().SetAsync(key, after);

        Assert.Equal((before, after), (Entries()[1].Before, Entries()[1].After));
    }

    [Theory]
    [InlineData("services.example.apiKey", "hunter2")] // a secret by its name
    [InlineData("notifications.smtp", """{"EncryptedPassword":"hunter2" """)] // broken JSON: its fields are unknown
    public async Task TextSetting_ThatMayHoldASecret_IsMasked(string key, string value)
    {
        using var _ = AuditActor.Use(Admin);
        await Config().SetAsync(key, value);

        Assert.Equal("***", Assert.Single(Entries()).After);
    }

    [Fact]
    public async Task ConnectionCredentials_AreMasked_AndTokenRenewalIsSilent()
    {
        var connection = new StorageConnection
        {
            Name = "NAS", ProviderId = "smb", EncryptedCredentialPayload = "cipher-one",
            SettingsJson = """{"host":"nas","url":"https://bob:hunter2@nas/","password":"plain"}""",
        };
        await using (var db = Audited().CreateDbContext())
        {
            db.StorageConnections.Add(connection);
            await db.SaveChangesAsync();
            connection.EncryptedCredentialPayload = "cipher-two";
            await db.SaveChangesAsync(); // no user: the server renewed its token
            using (AuditActor.Use(Admin))
            {
                connection.EncryptedCredentialPayload = "cipher-three";
                await db.SaveChangesAsync();
            }
        }

        var entries = Entries();
        Assert.Equal([AuditAction.Created, AuditAction.Changed], entries.Select(e => e.Action));
        Assert.Contains("SettingsJson.host: nas", entries[0].After);
        Assert.Contains("https://***@nas/", entries[0].After);
        Assert.Contains("SettingsJson.password: ***", entries[0].After);
        Assert.DoesNotContain("cipher", string.Concat(entries.Select(e => e.Before + e.After)));
        Assert.DoesNotContain("plain", entries[0].After);
        Assert.Equal("EncryptedCredentialPayload: ***", entries[1].After);
    }

    [Fact]
    public async Task BackupJob_SourcesAreRecordedOnTheJob()
    {
        var share = SeedShare("projects");
        var repository = new BackupRepository { Name = "Vault" };
        var job = new BackupJob { Name = "Nightly", RepositoryId = repository.Id, Sources = [new BackupJobSource { ShareId = share.Id }] };
        await using (var db = Audited().CreateDbContext())
        {
            db.BackupRepositories.Add(repository);
            db.BackupJobs.Add(job);
            await db.SaveChangesAsync();
            db.BackupJobs.Remove(job);
            await db.SaveChangesAsync();
        }

        var onJob = Entries().Where(e => e.TargetType == AuditTargetType.BackupJob).ToList();
        Assert.Equal([AuditAction.Created, AuditAction.Changed, AuditAction.Deleted], onJob.Select(e => e.Action));
        Assert.Contains("RepositoryId: Vault", onJob[0].After);
        Assert.Equal("Source: projects", onJob[1].After);
        Assert.All(onJob, e => Assert.Equal("Nightly", e.TargetName));
    }

    [Fact]
    public async Task HiddenFromSearch_IsAuditedForEveryone_NotForOneself()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("projects");
        var repository = new SearchExclusionRepository(Audited());

        await repository.AddAsync(new SearchExclusion { ShareId = share.Id, Path = "old", UserId = anna.Id });
        await repository.AddAsync(new SearchExclusion { ShareId = share.Id, Path = "old" });
        Assert.True(await repository.RemoveAsync(share.Id, "old", null));
        Assert.False(await repository.RemoveAsync(share.Id, "old", null));

        Assert.Equal([AuditAction.Created, AuditAction.Deleted], Entries().Select(e => e.Action));
        await using var db = NewContext();
        Assert.Equal(anna.Id, (await db.SearchExclusions.SingleAsync()).UserId);
    }

    [Fact]
    public async Task HiddenFromSearch_RemovedWithItsFolder_IsAuditedForEveryoneOnly()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("projects");
        await using (var db = NewContext())
        {
            db.SearchExclusions.AddRange(
                new SearchExclusion { ShareId = share.Id, Path = "old/a" },
                new SearchExclusion { ShareId = share.Id, Path = "old/a", UserId = anna.Id },
                new SearchExclusion { ShareId = share.Id, Path = "older" });
            await db.SaveChangesAsync();
        }

        await new SearchExclusionRepository(Audited()).DeletePathAsync(share.Id, "old");

        var entry = Assert.Single(Entries());
        Assert.Equal((AuditAction.Deleted, AuditTargetType.SearchExclusion, "/old/a"), (entry.Action, entry.TargetType, entry.TargetName));
        await using var check = NewContext();
        Assert.Equal("older", (await check.SearchExclusions.SingleAsync()).Path);
    }

    // Without its user the scheduler skips the sync, so the change must be visible on the sync itself.
    [Fact]
    public async Task DeletingTheUserASyncRunsAs_IsRecordedOnTheSync()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("projects");
        var connection = new StorageConnection { Name = "NAS", ProviderId = "smb", EncryptedCredentialPayload = "cipher" };
        await using (var db = NewContext())
        {
            db.StorageConnections.Add(connection);
            db.SyncDefinitions.AddRange(
                new SyncDefinition { DisplayName = "Nightly", ConnectionId = connection.Id, LocalShareId = share.Id, LocalPath = "a", RunAsUserId = anna.Id, CreatedByUserId = anna.Id },
                new SyncDefinition { DisplayName = "Only created", ConnectionId = connection.Id, LocalShareId = share.Id, LocalPath = "b", CreatedByUserId = anna.Id });
            await db.SaveChangesAsync();
        }

        await new UserRepository(Audited()).DeleteAsync(anna.Id, "admin");

        var onSync = Assert.Single(Entries(), e => e.TargetType == AuditTargetType.Sync);
        Assert.Equal((AuditAction.Changed, "Nightly", "RunAsUserId: anna", null), (onSync.Action, onSync.TargetName, onSync.Before, onSync.After));
        Assert.Single(Entries(), e => e is { TargetType: AuditTargetType.User, Action: AuditAction.Deleted });
    }

    // ── Guard ──

    /// <summary>A new column of an audited entity must be decided on: shown, masked or left out.</summary>
    [Fact]
    public void EveryColumn_OfAnAuditedEntity_IsClassified()
    {
        using var db = NewContext();
        var problems = new List<string>();
        foreach (var audited in AuditedEntities.Objects.Values)
        {
            var columns = db.Model.FindEntityType(audited.Type)!.GetProperties().Select(p => p.Name).ToList();
            var classified = audited.Shown.Concat(audited.Masked).Concat(audited.Ignored).ToList();
            problems.AddRange(columns.Except(classified).Select(c => $"{audited.Type.Name}.{c} is not classified"));
            problems.AddRange(classified.Except(columns).Select(c => $"{audited.Type.Name}.{c} does not exist"));
            problems.AddRange(classified.GroupBy(c => c).Where(g => g.Count() > 1).Select(g => $"{audited.Type.Name}.{g.Key} is classified twice"));
        }
        Assert.Empty(problems);
    }
}
