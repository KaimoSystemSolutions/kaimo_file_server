namespace Kaimo_File_Server.Web.Controllers.Api;

/// <summary>The caller's own search exclusions.</summary>
/// <param name="HidesRecycleBin">Whether recycle-bin contents stay out of the caller's search by default.</param>
/// <param name="Items">Hidden files and folders; a folder hides everything below it.</param>
public sealed record SearchExclusionsDto(bool HidesRecycleBin, IReadOnlyList<SearchExclusionDto> Items);

/// <summary>A hidden file or folder; <c>ShareId</c> + <c>Path</c> address it in <c>api/v1/browse</c>.</summary>
public sealed record SearchExclusionDto(Guid ShareId, string ShareName, string Path, bool IsDirectory);

/// <summary>Hide (<c>Hidden</c> true) or show again a file or folder in the caller's search.</summary>
public sealed record SetSearchExclusionDto(Guid ShareId, string? Path, bool IsDirectory, bool Hidden);

/// <summary>Whether recycle-bin contents stay out of the caller's search.</summary>
public sealed record SetSearchRecycleBinDto(bool Hide);
