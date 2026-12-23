using Kaimo_File_Server.Core.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Logging;

/// <summary>
/// Area and background of a log line are derived from what is already on disk (category, event
/// id, level), so the log hot path pays nothing and lines archived earlier are classified too.
/// </summary>
public sealed class LogClassifierTests
{
    [Theory]
    // The product name itself contains "File"; only the part behind it decides.
    [InlineData("Kaimo_File_Server.Host.DataServiceReconciler", LogArea.System)]
    [InlineData("Kaimo_File_Server.Infrastructure.Database", LogArea.System)]
    [InlineData("Kaimo_File_Server.Infrastructure.Logging.LoggingLevelReloader", LogArea.System)]
    [InlineData("Kaimo_File_Server.Core.Services.File.FileService", LogArea.Files)]
    [InlineData("Kaimo_File_Server.Core.Services.Versioning.FileVersionService", LogArea.Files)]
    [InlineData("Kaimo_File_Server.Infrastructure.Services.Files.RecycleBinJanitor", LogArea.Files)]
    [InlineData("Kaimo_File_Server.Infrastructure.Services.Pools.StorageSpaceMonitor", LogArea.Files)]
    [InlineData("Kaimo_File_Server.Web.Components.ViewModels.FileBrowserViewModel", LogArea.Files)]
    [InlineData("Kaimo_File_Server.Web.Components.Pages.Acl.AclEditor", LogArea.Permissions)]
    [InlineData("Kaimo_File_Server.Web.Components.ViewModels.DepartmentViewModel", LogArea.Permissions)]
    [InlineData("Kaimo_File_Server.Web.Components.ViewModels.ShareLinkListViewModel", LogArea.Permissions)]
    [InlineData("Kaimo_File_Server.Web.Components.ViewModels.FileServiceAccessViewModel", LogArea.Permissions)]
    [InlineData("Kaimo_File_Server.Web.Components.ViewModels.LoginViewModel", LogArea.Accounts)]
    [InlineData("Kaimo_File_Server.Web.Services.Auth.JwtTokenService", LogArea.Accounts)]
    [InlineData("Kaimo_File_Server.Web.Components.ViewModels.UserListViewModel", LogArea.Accounts)]
    [InlineData("Kaimo_File_Server.Web.Services.Security.SecurityMonitorFlushService", LogArea.Accounts)]
    [InlineData("Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync.CloudSyncExecutionService", LogArea.Sync)]
    // A remote SMB server is a storage connection, not the SMB service of this server.
    [InlineData("Kaimo_File_Server.Infrastructure.ExternalStorage.Smb.SmbStorageConnectionProvider", LogArea.Sync)]
    [InlineData("Kaimo_File_Server.Web.Components.ViewModels.CloudAccessViewModel", LogArea.Sync)]
    [InlineData("Kaimo_File_Server.Web.Components.ViewModels.RemoteCloudAccessFileBrowserViewModel", LogArea.Sync)]
    [InlineData("Kaimo_File_Server.Infrastructure.Backup.Restic.BackupRunner", LogArea.Backup)]
    [InlineData("Kaimo_File_Server.Infrastructure.Backup.DatabaseBackupService", LogArea.Backup)]
    [InlineData("Kaimo_File_server.Search.ElasticSearchService", LogArea.Search)]
    [InlineData("Kaimo_File_Server.Search.FilenameSearchService", LogArea.Search)]
    [InlineData("Kaimo_File_Server.Core.Services.Search.SearchIndexingService", LogArea.Search)]
    [InlineData("Kaimo_File_Server.SmbBridge.Services.FileEventGrpcService", LogArea.Smb)]
    [InlineData("Kaimo_File_Server.SmbBridge.Services.AuthzGrpcService", LogArea.Smb)]
    [InlineData("Kaimo_File_Server.Host.SambaSmbControlService", LogArea.Smb)]
    [InlineData("Samba", LogArea.Smb)]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics", LogArea.System)]
    [InlineData("Microsoft.AspNetCore.StaticFiles.StaticFileMiddleware", LogArea.System)]
    [InlineData("", LogArea.System)]
    public void Category_decides_the_area(string category, LogArea expected)
        => Assert.Equal(expected, LogClassifier.AreaOf(category));

    [Theory]
    [InlineData(LogLevel.Information, "Microsoft.AspNetCore.Hosting.Diagnostics", 1, true)]
    [InlineData(LogLevel.Information, "Grpc.AspNetCore.Server.ServerCallHandler", 0, true)]
    [InlineData(LogLevel.Information, "Samba", 0, true)]
    // Problems are never background, whoever reports them.
    [InlineData(LogLevel.Warning, "Microsoft.EntityFrameworkCore.Infrastructure", 1, false)]
    [InlineData(LogLevel.Error, "Microsoft.EntityFrameworkCore.Database.Connection", 20004, false)]
    [InlineData(LogLevel.Critical, "Samba", 0, false)]
    // Kaimo events stay visible unless the catalog marks them as routine.
    [InlineData(LogLevel.Information, "Kaimo_File_Server.Web.Components.ViewModels.FileBrowserViewModel", 0, false)]
    [InlineData(LogLevel.Information, "Kaimo_File_server.Search.Worker", 0, false)]
    // An ASP.NET base class logs under the Kaimo type that derives from it, with its own small ids.
    [InlineData(LogLevel.Information, "Kaimo_File_Server.Web.Controllers.WebDav.WebDavBasicAuthenticationHandler", 12, true)]
    public void Framework_information_is_background(LogLevel level, string category, int eventId, bool expected)
        => Assert.Equal(expected, LogClassifier.IsBackground(level, category, eventId));

    [Fact]
    public void Catalog_marks_polling_as_routine_and_run_boundaries_as_visible()
    {
        const string bridge = "Kaimo_File_Server.SmbBridge.Services.ShareGrpcService";

        Assert.Contains(LogEvents.BridgeSharesListed.Id, LogEvents.Routine.AsEnumerable());
        Assert.Contains(LogEvents.BridgeProtocolSettingsRead.Id, LogEvents.Routine.AsEnumerable());
        Assert.True(LogClassifier.IsBackground(LogLevel.Information, bridge, LogEvents.BridgeSharesListed.Id));
        Assert.False(LogClassifier.IsBackground(LogLevel.Warning, bridge, LogEvents.BridgeSharesListed.Id));
        Assert.NotEmpty(LogClassifier.RunBoundaryEvents);
        Assert.Empty(LogClassifier.RunBoundaryEvents.Intersect(LogEvents.Routine));
    }
}
