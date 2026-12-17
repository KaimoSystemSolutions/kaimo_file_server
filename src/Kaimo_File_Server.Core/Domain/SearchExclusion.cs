namespace Kaimo_File_Server.Core.Domain;

/// <summary>
/// A file or folder hidden from search results. Search is only filtered: the index stays complete,
/// so hiding and showing again take effect at once. A folder hides everything below it.
/// <list type="bullet">
/// <item><see cref="UserId"/> set: the user hid it for themself ("hide from my search").</item>
/// <item><see cref="UserId"/> null: hidden for everyone by an administrator holding
/// <c>ManagementPermission.ManageSearchExclusions</c> for the share. A default only: every user can
/// still reveal it with "Show hidden".</item>
/// </list>
/// The path follows renames and moves of the item and is dropped when the item is deleted for good.
/// </summary>
public sealed class SearchExclusion
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ShareId { get; set; }

    /// <summary>Share-relative path (normalized, forward slashes); empty for the whole share.</summary>
    public string Path { get; set; } = string.Empty;

    public bool IsDirectory { get; set; }

    /// <summary>The user the entry applies to; null = everyone.</summary>
    public Guid? UserId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public Guid? CreatedByUserId { get; set; }

    public bool IsForEveryone => UserId is null;
}
