namespace Kaimo_File_Server.Web.Services.ShareLinks;

/// <summary>Outcome of claiming the folder named after a visitor on an upload link.</summary>
public enum VisitorFolderStatus
{
    Claimed,
    InvalidName,
    /// <summary>A file of that name is in the way; an existing folder is shared instead.</summary>
    NameTaken,
    /// <summary>This address created too many folders on the link within the last hour.</summary>
    TooMany,
    Unavailable,
    Failed,
}

/// <summary>Result of <see cref="PublicUploadService.ClaimVisitorFolderAsync"/>; <paramref name="Folder"/> is the name of the created or shared folder.</summary>
public sealed record VisitorFolderResult(VisitorFolderStatus Status, string? Folder = null);
