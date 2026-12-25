using System.Net;
using System.Threading.RateLimiting;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Services.Auditing;

namespace Kaimo_File_Server.Web.Services.ShareLinks;

/// <summary>Upload links with <see cref="ShareLink.RequireUploaderName"/>: one folder per entered name.</summary>
public sealed partial class PublicUploadService
{
    public const int MaxVisitorNameLength = 64;

    /// <summary>
    /// Folders one address may create on a link per hour. Folders count against no quota, so this
    /// stops a visitor from filling the target with them; a group behind one address still fits.
    /// </summary>
    public const int MaxVisitorFoldersPerHour = 100;

    /// <summary>Folders all addresses together may create on a link per hour.</summary>
    public const int MaxVisitorFoldersPerLinkAndHour = 1000;

    // ponytail: in-process; with several web replicas each one grants its own budget.
    // The connection comes first: one that is over its own limit uses up nothing of the link's.
    private static readonly PartitionedRateLimiter<(Guid LinkId, string Connection)> FolderLimiter =
        PartitionedRateLimiter.CreateChained(
            FoldersPerHour(key => key, MaxVisitorFoldersPerHour),
            FoldersPerHour(key => key.LinkId, MaxVisitorFoldersPerLinkAndHour));

    // Held from the check to the creation, so visitors entering one name together share one folder.
    // ponytail: one lock for all links; use one per link folder if slow storage makes visitors wait.
    private static readonly SemaphoreSlim FolderLock = new(1, 1);

    /// <summary>
    /// Returns the folder named after a visitor directly below the link folder and creates it when
    /// missing. Visitors entering the same name share the folder (uploads never overwrite); an
    /// existing one keeps its spelling, because "fritz" and "Fritz" are one folder for Windows
    /// clients. The caller has checked the link's window and password.
    /// </summary>
    public async Task<VisitorFolderResult> ClaimVisitorFolderAsync(ShareLink link, string? name, string? remoteAddress)
    {
        if (!link.RequireUploaderName || link.Kind != ShareLinkKind.Upload || !await IsUploadEnabledAsync())
            return new(VisitorFolderStatus.Unavailable);
        if (!TryNormalizeVisitorName(name, out var folder))
            return new(VisitorFolderStatus.InvalidName);

        var share = await shares.GetByIdAsync(link.ShareId);
        var creator = await shareLinks.ResolveCreatorAsync(link);
        if (share is null || !share.IsEnabled || creator is null)
            return new(VisitorFolderStatus.Unavailable);

        var root = ShareRelativePath.Normalize(link.RootRelativePath);
        var path = Combine(root, folder);
        await FolderLock.WaitAsync();
        try
        {
            // Probed on disk: a write-only creator cannot list. The exact spelling wins.
            var fs = fileServices.CreateForShare(share);
            var existing = new DirectoryInfo(fs.ToAbsolutePath(root)).EnumerateFileSystemInfos()
                .Where(e => string.Equals(e.Name, folder, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e is DirectoryInfo)
                .ThenByDescending(e => e.Name == folder)
                .FirstOrDefault();
            // The visitor keeps the claimed folder, so it must be one that takes their files.
            if (existing is not null)
                return existing is DirectoryInfo { LinkTarget: null }
                       && await fs.CanCreateAsync(Combine(root, $"{existing.Name}/upload.probe"), creator)
                    ? new(VisitorFolderStatus.Claimed, existing.Name)
                    : new(VisitorFolderStatus.NameTaken);

            using var permit = FolderLimiter.AttemptAcquire((link.Id, ConnectionKey(remoteAddress)));
            if (!permit.IsAcquired)
                return new(VisitorFolderStatus.TooMany);

            using var auditActor = UseLinkActor(link);
            await fs.CreateDirectoryAsync(path, creator);
            return new(VisitorFolderStatus.Claimed, folder);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Creating a visitor folder via link {LinkId} failed", link.Id);
            return new(VisitorFolderStatus.Failed);
        }
        finally
        {
            FolderLock.Release();
        }
    }

    /// <summary>
    /// Turns an entered name into one folder name: a single segment that is valid on Windows, never
    /// hidden or relative (no leading dots), with at least one letter or digit. Normalizing the
    /// result again changes nothing, so an upload finds exactly the claimed folder.
    /// </summary>
    private static bool TryNormalizeVisitorName(string? raw, out string folder)
    {
        folder = "";
        if (raw is null)
            return false;
        try
        {
            // One form for names that look the same (macOS sends decomposed umlauts).
            raw = raw.Normalize();
        }
        catch (ArgumentException)
        {
            return false; // broken surrogate pairs
        }

        // Dots and any white space go first: ".CON" must be recognized as the reserved name "CON".
        var (start, end) = (0, raw.Length);
        while (start < end && IsPadding(raw[start])) start++;
        while (end > start && IsPadding(raw[end - 1])) end--;

        folder = WindowsFileNameHelper.Sanitize(raw[start..end]);
        return folder.Length <= MaxVisitorNameLength && folder.Any(char.IsLetterOrDigit);

        static bool IsPadding(char c) => c == '.' || char.IsWhiteSpace(c);
    }

    private static PartitionedRateLimiter<(Guid LinkId, string Connection)> FoldersPerHour<TKey>(
        Func<(Guid LinkId, string Connection), TKey> partition, int limit) where TKey : notnull
        => PartitionedRateLimiter.Create<(Guid LinkId, string Connection), TKey>(key =>
            RateLimitPartition.GetFixedWindowLimiter(partition(key), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit,
                Window = TimeSpan.FromHours(1),
                QueueLimit = 0,
            }));

    // One IPv6 connection owns a whole /64 and can use a new address for every folder.
    private static string ConnectionKey(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip))
            return address ?? "";
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        var bytes = ip.GetAddressBytes();
        return Convert.ToHexString(bytes, 0, Math.Min(bytes.Length, 8));
    }

    // The rights are the creator's, but the audit log must not say that they did it.
    private static IDisposable UseLinkActor(ShareLink link)
        => AuditActor.Use(AuditActor.Current ?? new AuditActor(null, $"Link: {link.DisplayName}", SecurityChannel.Web));
}
