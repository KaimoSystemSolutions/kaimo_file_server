using Kaimo_File_Server.Core.Storage;

namespace Kaimo_File_Server.Infrastructure.Storage;

/// <summary>
/// Deletes a folder with its content. The runtime removes everything it can before it reports an
/// entry it could not delete, so a failure usually leaves only part of the content.
/// </summary>
internal static class FolderDeletion
{
    // Links are left out, so that the count never follows one out of the folder.
    private static readonly EnumerationOptions WholeTree = new()
    {
        RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true,
    };

    /// <summary>As <see cref="Directory.Delete(string, bool)"/>; a failure that removed something is marked as a <see cref="PartialChange"/>.</summary>
    public static void Delete(string folder)
    {
        var before = Count(folder);
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception)
        {
            if (Count(folder) < before)
                PartialChange.Mark(exception);
            throw;
        }
    }

    private static int Count(string folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder, "*", WholeTree).Count();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
