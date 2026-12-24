using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Repositories.Files;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Kaimo_File_Server.Infrastructure.Services.Versioning;

namespace Kaimo_File_Server.Infrastructure.Services.Files
{
    public class FileServiceFactory : IFileServiceFactory
    {
        private readonly IServiceProvider _serviceProvider;

        public FileServiceFactory(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider
                ?? throw new ArgumentNullException(nameof(serviceProvider));
        }

        public IFileService CreateForShare(ShareDefinition share)
            => Create(share, new AclService(_serviceProvider));

        public IFileService CreateForSyncRun(ShareDefinition share)
            => Create(share, new AclRunSession(_serviceProvider));

        private FileService Create(ShareDefinition share, IAclService aclService)
        {
            var shareId = share.Id;
            var sharePath = share.Path;
            var storage = new FileSystemStorage(sharePath, shareId, _serviceProvider);

            // Versioning depends on a scoped DbContext, but the FileService lives
            // for the whole process — wrap it so each call gets its own DI scope.
            var versionService = new ScopedFileVersionService(_serviceProvider);

            // Same scoping concern for ownership persistence (writes a FileMetadata row).
            var ownershipService = new ScopedFileOwnershipService(_serviceProvider);

            // Same scoping concern for the per-share change log (appends one row per mutation).
            var changeLog = new ScopedFileChangeLog(_serviceProvider);

            // Elasticsearch is no longer written from the file-operation path: the
            // SearchIndexingService tails the change log and owns all indexing. Passing
            // null keeps every ES call in FileService inert (all are null-guarded).
            return new FileService(
                storage, aclService, null, shareId, versionService,
                ownershipService,
                _serviceProvider.GetRequiredService<ILogger<FileService>>(),
                _serviceProvider.GetRequiredService<ICloudSyncPathUpdater>(),
                _serviceProvider.GetRequiredService<ICloudSyncOperationCoordinator>(),
                changeLog,
                share.RecycleRootDepth,
                _serviceProvider.GetService<ICloudAccessMountGuard>(),
                _serviceProvider.GetService<ISearchExclusionRepository>(),
                _serviceProvider.GetService<IAuditLog>() is { } auditLog ? new FileAudit(auditLog, share) : null);
        }
    }
}
