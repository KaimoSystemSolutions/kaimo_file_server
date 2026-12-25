using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kaimo_File_Server.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261225230800_Release_1_2_3 : Migration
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

        migrationBuilder.AddColumn<bool>(
            name: "RequireUploaderName",
            table: "share_links",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "audit_entries",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                AtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                ActorName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Channel = table.Column<int>(type: "integer", nullable: true),
                Action = table.Column<int>(type: "integer", nullable: false),
                TargetType = table.Column<int>(type: "integer", nullable: false),
                TargetId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                TargetName = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                Before = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                After = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                CorrelationId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_audit_entries", x => x.Id);
            });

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
            name: "IX_audit_entries_AtUtc_Id",
            table: "audit_entries",
            columns: new[] { "AtUtc", "Id" });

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

        migrationBuilder.CreateIndex(
            name: "IX_search_exclusions_UserId",
            table: "search_exclusions",
            column: "UserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "audit_entries");

        migrationBuilder.DropTable(
            name: "search_exclusions");

        migrationBuilder.DropColumn(
            name: "SearchHidesRecycleBin",
            table: "users");

        migrationBuilder.DropColumn(
            name: "RequireUploaderName",
            table: "share_links");
    }
}
