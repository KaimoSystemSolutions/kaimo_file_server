using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kaimo_File_Server.Infrastructure.Migrations;

/// <inheritdoc />
public partial class SearchExclusionsUnique : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Duplicates stored by simultaneous requests before the unique indexes existed: keep one.
        migrationBuilder.Sql("""
            DELETE FROM search_exclusions a USING search_exclusions b
            WHERE a."ShareId" = b."ShareId" AND a."Path" = b."Path"
              AND a."UserId" IS NOT DISTINCT FROM b."UserId" AND a."Id" > b."Id";
            """);

        migrationBuilder.DropIndex(
            name: "IX_search_exclusions_ShareId_UserId",
            table: "search_exclusions");

        migrationBuilder.CreateIndex(
            name: "IX_search_exclusions_ShareId_Path",
            table: "search_exclusions",
            columns: new[] { "ShareId", "Path" },
            unique: true,
            filter: "\"UserId\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_search_exclusions_ShareId_UserId_Path",
            table: "search_exclusions",
            columns: new[] { "ShareId", "UserId", "Path" },
            unique: true,
            filter: "\"UserId\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_search_exclusions_ShareId_Path",
            table: "search_exclusions");

        migrationBuilder.DropIndex(
            name: "IX_search_exclusions_ShareId_UserId_Path",
            table: "search_exclusions");

        migrationBuilder.CreateIndex(
            name: "IX_search_exclusions_ShareId_UserId",
            table: "search_exclusions",
            columns: new[] { "ShareId", "UserId" });
    }
}
