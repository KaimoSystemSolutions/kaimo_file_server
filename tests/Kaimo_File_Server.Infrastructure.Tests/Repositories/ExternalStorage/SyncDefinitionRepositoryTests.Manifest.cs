using Kaimo_File_Server.Infrastructure.Repositories.ExternalStorage;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Repositories.ExternalStorage;

// The manifest is written by a finishing run and by "Run full check" at the same time: an update
// must apply to the manifest as it is when it is written, never to an older copy.
public sealed partial class SyncDefinitionRepositoryTests
{
    [Fact]
    public async Task UpdateManifestAsync_ReplacesTheManifestWithTheUpdatedValue()
    {
        var (definition, _) = await SeedSyncAsync();
        var repository = new SyncDefinitionRepository(DbFactory);
        await repository.SaveManifestAsync(definition.Id, "v1");

        await repository.UpdateManifestAsync(definition.Id, current => current + "+x");

        Assert.Equal("v1+x", await repository.GetManifestAsync(definition.Id));
    }

    [Fact]
    public async Task UpdateManifestAsync_AManifestWrittenMeanwhile_IsUpdatedInsteadOfOverwritten()
    {
        var (definition, _) = await SeedSyncAsync();
        var repository = new SyncDefinitionRepository(DbFactory);
        await repository.SaveManifestAsync(definition.Id, "v1");
        var seen = new List<string?>();

        await repository.UpdateManifestAsync(definition.Id, current =>
        {
            seen.Add(current);
            // Another writer saves between this update's read and its write.
            if (seen.Count == 1)
                repository.SaveManifestAsync(definition.Id, "v2").GetAwaiter().GetResult();
            return current + "+x";
        });

        Assert.Equal(["v1", "v2"], seen);
        Assert.Equal("v2+x", await repository.GetManifestAsync(definition.Id));
    }

    [Fact]
    public async Task UpdateManifestAsync_WithoutARuntimeRow_CreatesIt()
    {
        var (definition, _) = await SeedSyncAsync();
        var repository = new SyncDefinitionRepository(DbFactory);

        await repository.UpdateManifestAsync(definition.Id, current => current is null ? "first" : "unexpected");

        Assert.Equal("first", await repository.GetManifestAsync(definition.Id));
    }

    [Fact]
    public async Task UpdateManifestAsync_FromAnEmptyManifest_WritesTheValue()
    {
        var (definition, _) = await SeedSyncAsync();
        var repository = new SyncDefinitionRepository(DbFactory);
        await repository.SaveManifestAsync(definition.Id, null);

        await repository.UpdateManifestAsync(definition.Id, current => current is null ? "first" : "unexpected");

        Assert.Equal("first", await repository.GetManifestAsync(definition.Id));
    }
}
