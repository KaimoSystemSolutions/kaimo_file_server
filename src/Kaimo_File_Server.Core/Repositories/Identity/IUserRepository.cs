using Kaimo_File_Server.Core.Domain.Identity;

namespace Kaimo_File_Server.Core.Repositories.Identity
{
    /// <summary>
    /// Repository for managing user accounts and their relationship
    /// to groups and roles.
    /// </summary>
    public interface IUserRepository
    {
        // --------------------------------------------
        //  CRUD
        // --------------------------------------------

        /// <summary>
        /// Retrieves a user by their unique identifier.
        /// </summary>
        Task<User?> GetByIdAsync(Guid id);

        /// <summary>
        /// Retrieves a user by their login name (case-insensitive match expected).
        /// </summary>
        Task<User?> GetByUsernameAsync(string username);

        /// <summary>
        /// Retrieves a user by login name ignoring case, for names a client typed in any case
        /// (SMB login events); null when there is none.
        /// </summary>
        Task<User?> GetByUsernameIgnoreCaseAsync(string username);

        /// <summary>
        /// Returns every user in the system.
        /// </summary>
        Task<IEnumerable<User>> GetAllAsync();

        /// <summary>
        /// Returns every user as a <see cref="PrincipalSummary"/> (id, display name, username, e-mail),
        /// projected in the database so photos and credential hashes are never loaded.
        /// </summary>
        Task<IReadOnlyList<PrincipalSummary>> GetSummariesAsync();

        /// <summary>
        /// Returns one deterministic, bounded projection of active Samba
        /// credential source rows. Stored NT hashes remain protected.
        /// </summary>
        Task<IReadOnlyList<SambaCredentialSource>> GetSambaCredentialBatchAsync(
            int offset,
            int count,
            CancellationToken cancellationToken);

        /// <summary>
        /// Creates a new user account.
        /// </summary>
        /// <returns>The created user with server-generated fields populated.</returns>
        Task<User> CreateAsync(User user);

        /// <summary>
        /// Persists all changes to an existing user entity.
        /// </summary>
        Task UpdateAsync(User user);

        /// <summary>
        /// Deletes a user account by its identifier.
        /// Implementations should cascade-delete related membership and assignment rows and
        /// remember the account as a <see cref="DeletedUserRecord"/>.
        /// </summary>
        /// <param name="deletedBy">Username of the administrator deleting the account, if known.</param>
        Task DeleteAsync(Guid id, string? deletedBy = null);

        /// <summary>Former accounts remembered by <see cref="DeleteAsync"/>, keyed by their old id.</summary>
        Task<IReadOnlyDictionary<Guid, DeletedUserRecord>> GetDeletedUsersAsync();

        /// <summary>Forgets a former account once nothing refers to it any more (e.g. its home folder was deleted).</summary>
        Task ForgetDeletedUserAsync(Guid id);

        // --------------------------------------------
        //  Group / Role membership
        // --------------------------------------------

        /// <summary>Returns all groups the user belongs to.</summary>
        Task<List<Group>> GetGroupsForUserAsync(Guid userId);

        /// <summary>Returns all roles directly assigned to the user.</summary>
        Task<List<Role>> GetRolesForUserAsync(Guid userId);

        /// <summary>
        /// Replaces the user's group membership with the given set of group IDs.
        /// Groups not in <paramref name="groupIds"/> are removed; new ones are added.
        /// </summary>
        Task SetGroupsForUserAsync(Guid userId, List<Guid> groupIds);

        /// <summary>
        /// Replaces the user's role assignments with the given set of role IDs.
        /// Roles not in <paramref name="roleIds"/> are removed; new ones are added.
        /// </summary>
        Task SetRolesForUserAsync(Guid userId, List<Guid> roleIds);

        // --------------------------------------------
        //  Targeted property updates
        // --------------------------------------------

        /// <summary>
        /// Updates only the user's display name.
        /// </summary>
        Task UpdateNameAsync(Guid userId, string newName);

        /// <summary>
        /// Updates the user's password hash and NT hash.
        /// Both values must already be hashed by the caller. In the same transaction all
        /// active client-API refresh tokens of the user are revoked and the security stamp
        /// is replaced, which invalidates every previously issued web and API token.
        /// </summary>
        /// <param name="userId">The user to update.</param>
        /// <param name="passwordHash">The new bcrypt/argon2 password hash.</param>
        /// <param name="ntHash">The new MD4-based NT hash (required for SMB/NTLM).</param>
        /// <param name="changedByUser">
        /// True when the account holder chose the password themselves; clears a pending
        /// <c>MustChangePassword</c> requirement.
        /// </param>
        Task UpdatePasswordAsync(Guid userId, string passwordHash, string ntHash, bool changedByUser = false);

        /// <summary>
        /// Updates the user's profile fields in a single round-trip.
        /// </summary>
        /// <param name="userId">The user to update.</param>
        /// <param name="description">Free-text description or job title.</param>
        /// <param name="email">The user's email address.</param>
        /// <param name="isEnabled">Whether the account is active.</param>
        /// <param name="canChangePassword">Whether the user is allowed to change their own password.</param>
        Task UpdateProfileAsync(Guid userId, string description, string email, bool isEnabled, bool canChangePassword);

        /// <summary>
        /// Updates the user's given/sur name (AD <c>givenName</c>/<c>sn</c>).
        /// Passing <c>null</c> clears the respective field.
        /// </summary>
        Task UpdatePersonalNamesAsync(Guid userId, string? firstName, string? lastName);

        /// <summary>
        /// Sets or clears (when <paramref name="photo"/> is <c>null</c>) the user's
        /// profile picture and its MIME type.
        /// </summary>
        Task UpdatePhotoAsync(Guid userId, byte[]? photo, string? contentType);

        /// <summary>
        /// Stores the user's own language, date format, time format and time zone;
        /// <c>null</c> resets the respective value to the default.
        /// </summary>
        Task UpdateRegionPreferencesAsync(Guid userId, string? language, string? dateFormat, string? timeFormat, string? timeZone);

        /// <summary>The user's own interface language, or <c>null</c> for the global default (or an unknown user).</summary>
        Task<string?> GetPreferredLanguageAsync(Guid userId);

        /// <summary>Sets whether the user's personal home folder is available.</summary>
        Task UpdateHomeDirectoryEnabledAsync(Guid userId, bool enabled);

        /// <summary>Sets which file services (app, web, SMB, WebDAV) the user may use.</summary>
        Task UpdateServiceAccessAsync(Guid userId, UserServiceAccess access);

        /// <summary>Records a request to lift the user's SMB account lockout (see <see cref="User.SmbUnlockRequestedAtUtc"/>).</summary>
        Task RequestSmbUnlockAsync(Guid userId, DateTime requestedAtUtc);
    }

    /// <summary>Minimal database projection used by Samba credential export.</summary>
    public sealed record SambaCredentialSource(
        string Username,
        string StoredNtHash,
        DateTime? SmbUnlockRequestedAtUtc = null);
}
