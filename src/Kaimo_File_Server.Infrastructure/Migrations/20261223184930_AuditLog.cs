using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Kaimo_File_Server.Infrastructure.Migrations;

/// <inheritdoc />
public partial class AuditLog : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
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

        migrationBuilder.CreateIndex(
            name: "IX_audit_entries_AtUtc_Id",
            table: "audit_entries",
            columns: new[] { "AtUtc", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "audit_entries");
    }
}
