using System.Reflection;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Kaimo_File_Server.Infrastructure.Persistence;
using Kaimo_File_Server.Infrastructure.Backup;
using Kaimo_File_Server.Web.Startup;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Startup;

public sealed class BackgroundJobsSetupTests
{
    /// <summary>
    /// The optional dependencies of the restore executor default to null, so a registration that
    /// forgets one still works, only without the audit entries or the mount protection.
    /// </summary>
    [Theory]
    [InlineData(typeof(IAuditLog))]
    [InlineData(typeof(ICloudAccessMountGuard))]
    public async Task RestoreExecutor_GetsItsOptionalDependencies(Type dependency)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Mock.Of<IDbContextFactory<ApplicationDbContext>>());
        builder.Services.AddSingleton(Mock.Of<IProcessRunner>());
        builder.Services.AddSingleton(Mock.Of<ICredentialVault>());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ShareLockManager>();
        builder.Services.AddSingleton(Mock.Of<IAuditLog>());
        builder.Services.AddSingleton(Mock.Of<ICloudAccessMountGuard>());
        builder.AddKaimoBackgroundJobs(Path.GetTempPath());
        await using var services = builder.Services.BuildServiceProvider();

        var executor = services.GetRequiredService<BackupRestoreExecutor>();

        var field = typeof(BackupRestoreExecutor).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(f => f.FieldType == dependency);
        Assert.Same(services.GetRequiredService(dependency), field.GetValue(executor));
    }
}
