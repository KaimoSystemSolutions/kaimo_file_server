using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Core.Services.File
{
    public interface IFileServiceFactory
    {
        /// <summary>
        /// Creates the file service for <paramref name="share"/>. Takes the whole definition so
        /// share-specific behavior such as the per-home recycle bin of the home-folder share
        /// (<see cref="ShareDefinition.RecycleRootDepth"/>) can never be dropped by a caller.
        /// </summary>
        IFileService CreateForShare(ShareDefinition share);

        /// <summary>
        /// Like <see cref="CreateForShare"/>, but for exactly one sync run: ACL checks go through a
        /// fresh <see cref="Security.Acl.AclRunSession"/>, which resolves the share and the
        /// department default once. Use the returned service for that run only.
        /// </summary>
        IFileService CreateForSyncRun(ShareDefinition share);
    }
}
