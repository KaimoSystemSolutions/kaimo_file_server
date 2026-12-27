using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Web.Helpers;

namespace Kaimo_File_Server.Web.Services.ShareLinks;

/// <summary>Files whose name is already taken in the folder they go to.</summary>
public sealed partial class PublicUploadService
{
    /// <summary>
    /// Finds the files of a selection whose name is taken by a file: their position in
    /// <paramref name="files"/> and the path of the existing file. For the server only: a visitor may
    /// learn that there are such files, never which or how many. Files the link refuses anyway, and
    /// folders its creator cannot list, are left out.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, string>> FindExistingAsync(
        ShareLink link, IReadOnlyList<(string Name, string Dir)> files, string? visitorFolder = null)
    {
        var found = new Dictionary<int, string>();
        var ownFolder = "";
        if (link.Kind != ShareLinkKind.Upload ||
            (link.RequireUploaderName && !TryNormalizeVisitorName(visitorFolder, out ownFolder)))
            return found;

        var share = await shares.GetByIdAsync(link.ShareId);
        var creator = await shareLinks.ResolveCreatorAsync(link);
        if (share is null || !share.IsEnabled || creator is null)
            return found;

        var fs = fileServices.CreateForShare(share);
        var root = ShareRelativePath.Normalize(link.RootRelativePath);
        var listings = new Dictionary<string, List<FileMetadata>?>();
        for (var i = 0; i < files.Count; i++)
        {
            if (!TryNormalizeFileName(files[i].Name, out var name) || !link.IsExtensionAllowed(name) ||
                !UploadFolderPath.TryNormalize(files[i].Dir, out var subDir, MaxFolderDepth))
                continue;

            var dir = JoinFolders(ownFolder, subDir);
            var folder = dir.Length == 0 ? root : Combine(root, dir);
            if (!listings.TryGetValue(folder, out var entries))
                listings[folder] = entries = await ListFolderAsync(fs, folder, creator);
            if (FindFile(entries, name) is { } file)
                found[i] = Combine(folder, file.Name);
        }
        return found;
    }

    /// <summary>
    /// Only the leaf name counts, and names Windows cannot use are renamed ("a:b" → "a_b").
    /// Not Path.GetFileName: on Windows it treats "a:" in "a:b.txt" as a drive and drops it.
    /// </summary>
    private static bool TryNormalizeFileName(string? raw, out string name)
    {
        var path = (raw ?? string.Empty).Replace('\\', '/');
        name = path[(path.LastIndexOf('/') + 1)..].Trim();
        if (name.Length == 0 || name is "." or "..")
            return false;
        name = WindowsFileNameHelper.Sanitize(name);
        return true;
    }

    // Null when the folder does not exist or the creator may not list it (write-only drop box).
    private static async Task<List<FileMetadata>?> ListFolderAsync(IFileService fs, string folder, UserContext creator)
    {
        try { return await fs.ListAsync(folder, creator); }
        catch { return null; }
    }

    // "a.txt" and "A.txt" are one file for Windows clients; the exact spelling wins.
    private static FileMetadata? FindFile(List<FileMetadata>? entries, string name)
        => entries?.Where(e => !e.IsDirectory && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
            .MaxBy(e => e.Name == name);

    private static string JoinFolders(string ownFolder, string subDir)
        => string.Join('/', new[] { ownFolder, subDir }.Where(d => d.Length > 0));
}
