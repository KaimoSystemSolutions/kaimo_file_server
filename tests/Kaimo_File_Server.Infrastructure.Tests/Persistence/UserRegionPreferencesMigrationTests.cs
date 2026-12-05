using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Persistence;

/// <summary>
/// The default date / time format became "browser". The UserRegionPreferences migration keeps
/// existing installations on the former defaults (ISO / 24 h) unless an admin chose a format;
/// fresh installations (no users yet when migrations run) get the new default.
/// Runs real migrations, so it needs PostgreSQL (<c>KAIMO_TEST_PG</c>).
/// </summary>
public sealed class UserRegionPreferencesMigrationTests : IAsyncLifetime
{
    private const string PreviousMigration = "20261205174932_ServerTimeZoneSetting";
    private const string DateKey = "display.dateformat";
    private const string TimeKey = "display.timeformat";

    private readonly string _server = Environment.GetEnvironmentVariable(PostgresFactAttribute.EnvironmentVariable) ?? "";
    private readonly string _database = "kaimo_regionmig_" + Guid.NewGuid().ToString("N");

    [PostgresFact]
    public async Task Fresh_install_keeps_the_browser_default()
    {
        await using (var db = Context())
            await db.Database.MigrateAsync();

        Assert.Null(await SettingAsync(DateKey));
        Assert.Null(await SettingAsync(TimeKey));
    }

    [PostgresFact]
    public async Task Upgrade_pins_the_former_iso_and_24h_defaults()
    {
        await PreUpgradeInstallationAsync();

        await using (var db = Context())
            await db.Database.MigrateAsync();

        Assert.Equal("iso", await SettingAsync(DateKey));
        Assert.Equal("24h", await SettingAsync(TimeKey));
    }

    [PostgresFact]
    public async Task Upgrade_keeps_formats_an_admin_chose()
    {
        await PreUpgradeInstallationAsync();
        await ExecuteAsync(DatabaseConnection(), $"""
            INSERT INTO config_settings ("Key", "Value", "UpdatedAt") VALUES ('{DateKey}', 'european', now());
            """);

        await using (var db = Context())
            await db.Database.MigrateAsync();

        Assert.Equal("european", await SettingAsync(DateKey));
        Assert.Equal("24h", await SettingAsync(TimeKey));
    }

    // An installation with users on the schema before this migration (as after restoring a
    // pre-upgrade dump): migrate fully to create a user, then step back to the prior migration.
    private async Task PreUpgradeInstallationAsync()
    {
        await using (var db = Context())
        {
            await db.Database.MigrateAsync();
            db.Users.Add(new User(Guid.NewGuid(), "Anna", "anna", "hash", "nthash"));
            await db.SaveChangesAsync();
        }
        await using (var db = Context())
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        NpgsqlConnection.ClearAllPools();
    }

    private async Task<string?> SettingAsync(string key)
    {
        await using var db = Context();
        return (await db.ConfigSettings.SingleOrDefaultAsync(s => s.Key == key))?.Value;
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
