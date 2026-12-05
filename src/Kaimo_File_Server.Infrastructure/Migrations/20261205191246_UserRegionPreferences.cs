using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kaimo_File_Server.Infrastructure.Migrations
{
    /// <summary>
    /// Adds each user's own language, date format, time format and time zone.
    /// The default date / time format changed from ISO / 24 h to the browser's format at the
    /// same time; existing installations (users already present, which is never the case on a
    /// fresh install because the seeder runs after the migrations) keep the former defaults
    /// unless an admin already chose a format. Down leaves those settings alone: they cannot be
    /// told apart from a format an admin saved, and ISO / 24 h is what the former release showed.
    /// </summary>
    public partial class UserRegionPreferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PreferredDateFormat",
                table: "users",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreferredLanguage",
                table: "users",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreferredTimeFormat",
                table: "users",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreferredTimeZone",
                table: "users",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.Sql("""
                INSERT INTO config_settings ("Key", "Value", "UpdatedAt")
                SELECT k.key, k.value, now()
                FROM (VALUES ('display.dateformat', 'iso'), ('display.timeformat', '24h')) AS k(key, value)
                WHERE EXISTS (SELECT 1 FROM users)
                  AND NOT EXISTS (SELECT 1 FROM config_settings c WHERE c."Key" = k.key);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PreferredDateFormat",
                table: "users");

            migrationBuilder.DropColumn(
                name: "PreferredLanguage",
                table: "users");

            migrationBuilder.DropColumn(
                name: "PreferredTimeFormat",
                table: "users");

            migrationBuilder.DropColumn(
                name: "PreferredTimeZone",
                table: "users");
        }
    }
}
