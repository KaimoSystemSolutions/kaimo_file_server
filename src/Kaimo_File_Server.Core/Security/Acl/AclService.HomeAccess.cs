using System.Collections.Concurrent;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Services.Management;
using Microsoft.Extensions.DependencyInjection;
using Kaimo_File_Server.Core.Security.Management;

namespace Kaimo_File_Server.Core.Security.Acl;

public partial class AclService
{
    // What an owner holds in their home (HomeDirectoryService): read/write everything, but the
    // home folder itself cannot be deleted or renamed. AdminAll is never granted.
    private const FilePermission HomeContent = FilePermission.ReadAll | FilePermission.WriteAll;

    /// <summary>
    /// The home grant for one check. Its decisions live for that check only;
    /// <see cref="AclRunSession"/> overrides this to keep them for the whole sync run.
    /// </summary>
    private protected virtual HomeAccessGrant CreateHomeGrant(UserContext actor, IServiceProvider sp)
        => new(actor, sp, new ConcurrentDictionary<Guid, bool>());

    /// <summary>
    /// Virtual allow of <see cref="ManagementPermission.AccessHomeContents"/> in the home-folder
    /// share: the share root may be listed (ReadAll, this folder only) and the homes
    /// <c>&lt;userId&gt;</c> of users in the actor's scope (Global, or a department containing the
    /// owner) are granted the owner's rights. Evaluated in the ACL service itself, so web, REST,
    /// WebDAV and SMB enforce it alike. Only consulted when the explicit entries did not already
    /// allow; explicit Deny entries still win. Decisions are cached per owner in
    /// <paramref name="decisions"/> (key <see cref="Guid.Empty"/> = may list the share root).
    /// </summary>
    private protected sealed class HomeAccessGrant(
        UserContext actor, IServiceProvider sp, ConcurrentDictionary<Guid, bool> decisions)
    {
        private readonly IManagementAuthService? _mgmt = sp.GetService<IManagementAuthService>();

        /// <summary>Opens an evaluation scope for a batch of decisions; <c>null</c> without a management service.</summary>
        public IDisposable? BeginEvaluation() => _mgmt?.BeginEvaluationScope();

        public async Task<FilePermission> ForAsync(string normalizedPath)
        {
            if (_mgmt is null)
                return FilePermission.None;

            if (normalizedPath.Length == 0)
            {
                if (!decisions.TryGetValue(Guid.Empty, out var any))
                    decisions[Guid.Empty] = any = await _mgmt.HasAnyPermissionAsync(
                        actor, ManagementPermission.AccessHomeContents);
                return any ? FilePermission.ReadAll : FilePermission.None;
            }

            var slash = normalizedPath.IndexOf('/');
            var home = slash < 0 ? normalizedPath : normalizedPath[..slash];
            // Homes are named HomeDirectoryService.HomePathOf(userId) = Guid "D" format.
            // Guid.Empty is no user and is the root's cache key, so it never resolves to a home.
            if (!Guid.TryParseExact(home, "D", out var owner) || owner == Guid.Empty)
                return FilePermission.None;

            if (!decisions.TryGetValue(owner, out var allowed))
                decisions[owner] = allowed = await _mgmt.CanManageUserAsync(
                    actor, owner, ManagementPermission.AccessHomeContents);

            if (!allowed)
                return FilePermission.None;
            return slash < 0 ? HomeContent & ~FilePermission.Delete : HomeContent;
        }
    }
}
