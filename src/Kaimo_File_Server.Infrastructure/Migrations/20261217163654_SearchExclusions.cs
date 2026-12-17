using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kaimo_File_Server.Infrastructure.Migrations;

/// <inheritdoc />
public partial class SearchExclusions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "SearchHidesRecycleBin",
            table: "users",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.CreateTable(
            name: "search_exclusions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ShareId = table.Column<Guid>(type: "uuid", nullable: false),
                Path = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                IsDirectory = table.Column<bool>(type: "boolean", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_search_exclusions", x => x.Id);
                table.ForeignKey(
                    name: "FK_search_exclusions_share_definitions_ShareId",
                    column: x => x.ShareId,
                    principalTable: "share_definitions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_search_exclusions_users_UserId",
                    column: x => x.UserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_search_exclusions_ShareId_UserId",
            table: "search_exclusions",
            columns: new[] { "ShareId", "UserId" });

        migrationBuilder.CreateIndex(
            name: "IX_search_exclusions_UserId",
            table: "search_exclusions",
            column: "UserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "search_exclusions");

        migrationBuilder.DropColumn(
            name: "SearchHidesRecycleBin",
            table: "users");
    }
}
