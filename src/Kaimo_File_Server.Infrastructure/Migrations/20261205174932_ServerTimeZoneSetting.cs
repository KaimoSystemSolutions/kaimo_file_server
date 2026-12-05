using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kaimo_File_Server.Infrastructure.Migrations
{
    /// <summary>
    /// The containers no longer get a TZ variable; the server time zone becomes a setting.
    /// Existing installations keep the zone their PostgreSQL cluster was initialised with
    /// (it was started with the same TZ as the other containers), so wall-clock schedules
    /// do not shift on upgrade. New installations initialise without TZ and therefore
    /// start with UTC.
    /// The database time zone itself is deliberately left alone: every column is timestamptz
    /// and Npgsql reads it as UTC, so it changes nothing for the application, while a
    /// database-level override would survive <c>pg_restore --clean</c> and make a re-run of
    /// this migration (restore of a pre-upgrade dump) seed UTC instead of the former zone.
    /// </summary>
    public partial class ServerTimeZoneSetting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                INSERT INTO config_settings ("Key", "Value", "UpdatedAt")
                SELECT 'system.timezone', current_setting('TimeZone'), now()
                WHERE NOT EXISTS (SELECT 1 FROM config_settings WHERE "Key" = 'system.timezone');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DELETE FROM config_settings WHERE "Key" = 'system.timezone';""");
        }
    }
}
