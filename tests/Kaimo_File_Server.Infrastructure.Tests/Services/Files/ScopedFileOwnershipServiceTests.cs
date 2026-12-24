using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Files;
using Kaimo_File_Server.Infrastructure.Repositories.Files;
using Kaimo_File_Server.Infrastructure.Services.Files;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Services.Files;

/// <summary>Whether a file saved over SMB counts as created depends on the row being new.</summary>
public sealed class ScopedFileOwnershipServiceTests : DatabaseTestBase
{
    [Fact]
    public async Task EnsureOwner_TellsWhetherTheItemWasUnknown()
    {
        var user = new User(Guid.NewGuid(), "Anna", "anna", "hash", "nt");
        var share = new ShareDefinition("docs", "/data/docs");
        await using (var db = NewContext())
        {
            db.Users.Add(user);
            db.ShareDefinitions.Add(share);
            await db.SaveChangesAsync();
        }
        var services = new ServiceCollection().AddScoped<IFileMetadataRepository>(_ => new FileMetadataRepository(DbFactory)).BuildServiceProvider();
        var sut = new ScopedFileOwnershipService(services);

        Assert.True(await sut.EnsureOwnerAsync(share.Id, "a.txt", false, user.Id));
        Assert.False(await sut.EnsureOwnerAsync(share.Id, "a.txt", false, user.Id));
        Assert.False(await sut.EnsureOwnerAsync(share.Id, "b.txt", false, Guid.Empty));
    }
}
