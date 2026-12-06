using Kaimo_File_Server.Core.Security.Acl;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

/// <summary>
/// Runs every <see cref="CloudSyncPushAclRegressionTests"/> case through the per-run
/// <see cref="AclRunSession"/> that real sync runs use: the same rules must hold.
/// </summary>
public sealed class CloudSyncPushAclRunSessionRegressionTests : CloudSyncPushAclRegressionTests
{
    protected override IAclService CreateAcl(IServiceProvider services) => new AclRunSession(services);
}
