using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Infrastructure.Repositories.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Auditing;

/// <summary>The recording of administrative changes under Npgsql: its queries, transactions and retry strategy.</summary>
public sealed class PostgresAdminAuditTests : PostgresTestBase
{
    [PostgresFact]
    public async Task UserLifecycle_IsRecordedInsideTheRepositoryTransactions()
    {
        var factory = FactoryWith(new AdminAuditInterceptor());
        var users = new UserRepository(factory);
        var anna = await users.CreateAsync(new User(Guid.NewGuid(), "Anna", "anna", "hash", "nt"));
        var group = await new GroupRepository(factory).CreateAsync(new Group(Guid.NewGuid(), "Staff"));

        await users.SetGroupsForUserAsync(anna.Id, [group.Id]);
        await users.SetGroupsForUserAsync(anna.Id, [group.Id]);
        await users.UpdatePasswordAsync(anna.Id, "hash2", "nt2");
        await users.DeleteAsync(anna.Id);

        await using var db = NewContext();
        var entries = await db.AuditEntries.OrderBy(e => e.Id).ToListAsync();
        Assert.Equal(
            [AuditAction.Created, AuditAction.Created, AuditAction.MemberAdded, AuditAction.PasswordChanged, AuditAction.Deleted],
            entries.Select(e => e.Action));
        Assert.Equal(("Staff", "anna"), (entries[2].TargetName, entries[2].After));
    }
}
