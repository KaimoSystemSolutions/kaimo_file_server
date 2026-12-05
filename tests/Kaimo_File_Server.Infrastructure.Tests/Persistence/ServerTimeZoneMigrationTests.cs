using Kaimo_File_Server.Infrastructure.Persistence;
using Kaimo_File_Server.Infrastructure.Time;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Persistence;

/// <summary>
/// The ServerTimeZoneSetting migration keeps the zone the cluster was initialised with
/// (former TZ variable) as the server time zone, also when it runs again after a restore.
/// Runs real migrations, so it needs PostgreSQL (<c>KAIMO_TEST_PG</c>).
/// </summary>
public sealed class ServerTimeZoneMigrationTests : IAsyncLifetime
{
    private readonly string _server = Environment.GetEnvironmentVariable(PostgresFactAttribute.EnvironmentVariable) ?? "";
    private readonly string _database = "kaimo_tzmig_" + Guid.NewGuid().ToString("N");

    [PostgresFact]
    public async Task Upgrade_keeps_the_former_cluster_zone()
    {
        // Simulates a cluster that was initialised with TZ=Europe/Berlin.
        await ExecuteAsync(_server, $"ALTER DATABASE \"{_database}\" SET timezone TO 'Europe/Berlin'");

        await using (var db = Context())
            await db.Database.MigrateAsync();

        Assert.Equal("Europe/Berlin", await StoredZoneAsync());
    }

    [PostgresFact]
    public async Task Restoring_a_pre_upgrade_dump_seeds_the_former_zone_again()
    {
        await ExecuteAsync(_server, $"ALTER DATABASE \"{_database}\" SET timezone TO 'Europe/Berlin'");
        await using (var db = Context())
            await db.Database.MigrateAsync();

        // pg_restore --clean of a dump taken before the upgrade (e.g. the pre-migration backup):
        // the setting and the history row are gone, database-level settings stay.
        await ExecuteAsync(DatabaseConnection(), $"""
            DELETE FROM config_settings WHERE "Key" = '{ServerTimeProvider.ConfigKey}';
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%\_ServerTimeZoneSetting';
            """);
        NpgsqlConnection.ClearAllPools();
        await using (var db = Context())
            await db.Database.MigrateAsync();

        Assert.Equal("Europe/Berlin", await StoredZoneAsync());
    }

    private async Task<string> StoredZoneAsync()
    {
        await using var db = Context();
        return (await db.ConfigSettings.SingleAsync(s => s.Key == ServerTimeProvider.ConfigKey)).Value;
    }

    [PostgresFact]
    public async Task Fresh_utc_cluster_starts_with_utc_and_an_existing_setting_is_kept()
    {
        await ExecuteAsync(_server, $"ALTER DATABASE \"{_database}\" SET timezone TO 'UTC'");

        await using (var db = Context())
            await db.Database.MigrateAsync();

        await using var check = Context();
        var row = await check.ConfigSettings.SingleAsync(s => s.Key == ServerTimeProvider.ConfigKey);
        Assert.Equal(TimeZoneInfo.Utc, ServerTimeProvider.Resolve(row.Value));
    }

    public async Task InitializeAsync()
    {
        if (_server.Length == 0) return;
        await ExecuteAsync(_server, $"CREATE DATABASE \"{_database}\"");
    }

    public async Task DisposeAsync()
    {
        if (_server.Length == 0) return;
        NpgsqlConnection.ClearAllPools();
        await ExecuteAsync(_server, $"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
    }

    private string DatabaseConnection()
        => new NpgsqlConnectionStringBuilder(_server) { Database = _database }.ConnectionString;

    private ApplicationDbContext Context()
        => new PostgresDbContextFactory(ServiceCollectionExtensions.BuildConnectionString(DatabaseConnection(), "tests"))
            .CreateDbContext();

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
