using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kaimo_File_Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SyncRunHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "sync_runs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SyncDefinitionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FinishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ErrorCode = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Mode = table.Column<int>(type: "integer", nullable: false),
                    LocalShareId = table.Column<Guid>(type: "uuid", nullable: false),
                    LocalPath = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    RemotePath = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    ConnectionName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProviderId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CreatedToLocal = table.Column<int>(type: "integer", nullable: false),
                    CreatedToRemote = table.Column<int>(type: "integer", nullable: false),
                    ChangedToLocal = table.Column<int>(type: "integer", nullable: false),
                    ChangedToRemote = table.Column<int>(type: "integer", nullable: false),
                    DeletedLocal = table.Column<int>(type: "integer", nullable: false),
                    DeletedRemote = table.Column<int>(type: "integer", nullable: false),
                    MovedGuessed = table.Column<int>(type: "integer", nullable: false),
                    FailureCount = table.Column<int>(type: "integer", nullable: false),
                    BytesDownloaded = table.Column<long>(type: "bigint", nullable: false),
                    BytesUploaded = table.Column<long>(type: "bigint", nullable: false),
                    ItemsTruncated = table.Column<bool>(type: "boolean", nullable: false),
                    HasItemDetails = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_runs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "sync_run_items",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    SyncDefinitionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    OldPath = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    IsDirectory = table.Column<bool>(type: "boolean", nullable: false),
                    ChildCount = table.Column<int>(type: "integer", nullable: true),
                    Action = table.Column<int>(type: "integer", nullable: false),
                    Direction = table.Column<int>(type: "integer", nullable: true),
                    SizeBefore = table.Column<long>(type: "bigint", nullable: true),
                    SizeAfter = table.Column<long>(type: "bigint", nullable: true),
                    ModifiedBeforeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ModifiedAfterUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MoveConfidence = table.Column<int>(type: "integer", nullable: true),
                    FailureOperation = table.Column<int>(type: "integer", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_run_items", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sync_run_items_sync_runs_RunId",
                        column: x => x.RunId,
                        principalTable: "sync_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_sync_run_items_RunId_Path",
                table: "sync_run_items",
                columns: new[] { "RunId", "Path" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_run_items_SyncDefinitionId_Path_RunId",
                table: "sync_run_items",
                columns: new[] { "SyncDefinitionId", "Path", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_StartedAtUtc",
                table: "sync_runs",
                column: "StartedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_sync_runs_SyncDefinitionId_StartedAtUtc",
                table: "sync_runs",
                columns: new[] { "SyncDefinitionId", "StartedAtUtc" },
                descending: new[] { false, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sync_run_items");

            migrationBuilder.DropTable(
                name: "sync_runs");
        }
    }
}
