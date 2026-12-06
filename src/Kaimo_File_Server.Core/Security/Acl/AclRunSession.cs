using System.Collections.Concurrent;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Management;

namespace Kaimo_File_Server.Core.Security.Acl;

/// <summary>
/// <see cref="AclService"/> for exactly one sync run: the share and the department default are
/// resolved once per (user, share), and <see cref="ManagementPermission.AccessHomeContents"/>
/// decisions once per (user, home owner). ACL rows are still read on every check, so an ACL
/// change made during the run applies at once. A department or share change, or a revoked
/// AccessHomeContents, takes effect at the next run. Never cache an instance beyond one run.
/// Thread-safe for parallel checks; a race only resolves the same value twice.
/// </summary>
public sealed class AclRunSession(IServiceProvider serviceProvider) : AclService(serviceProvider)
{
    private readonly ConcurrentDictionary<(Guid User, Guid Share), (ShareDefinition?, FilePermission)> _shares = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, bool>> _homeDecisions = new();

    private protected override async Task<(ShareDefinition? Share, FilePermission DeptDefault)> ResolveShareContextAsync(
        UserContext userContext, Guid shareId, IServiceProvider sp)
    {
        var key = (userContext.User.Id, shareId);
        if (_shares.TryGetValue(key, out var cached))
            return cached;
        return _shares[key] = await base.ResolveShareContextAsync(userContext, shareId, sp);
    }

    private protected override HomeAccessGrant CreateHomeGrant(UserContext actor, IServiceProvider sp)
        => new(actor, sp, _homeDecisions.GetOrAdd(actor.User.Id, _ => new ConcurrentDictionary<Guid, bool>()));
}
