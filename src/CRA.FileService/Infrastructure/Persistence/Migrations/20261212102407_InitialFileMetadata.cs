using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CRA.FileService.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialFileMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ArgumentNullException.ThrowIfNull(migrationBuilder);
            migrationBuilder.EnsureSchema(
                name: "files");

            migrationBuilder.CreateTable(
                name: "Inbox",
                schema: "files",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProcessedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Inbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Outbox",
                schema: "files",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Payload = table.Column<string>(type: "jsonb", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DispatchedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    Quarantined = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Outbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "UploadedFiles",
                schema: "files",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    OriginalName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    MimeType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    GridFsId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExtractedTextId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ChunkCount = table.Column<int>(type: "integer", nullable: false),
                    ExtractedTextHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ExtractionVersion = table.Column<long>(type: "bigint", nullable: true),
                    Progress = table.Column<int>(type: "integer", nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UploadedFiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Work",
                schema: "files",
                columns: table => new
                {
                    FileId = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CleanupAfter = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CleanupCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MirroredVersion = table.Column<long>(type: "bigint", nullable: false),
                    CleanupAttempts = table.Column<int>(type: "integer", nullable: false),
                    CleanupQuarantined = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Work", x => x.FileId);
                    table.ForeignKey(
                        name: "FK_Work_UploadedFiles_FileId",
                        column: x => x.FileId,
                        principalSchema: "files",
                        principalTable: "UploadedFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_DispatchedAt_Quarantined_NextAttemptAt",
                schema: "files",
                table: "Outbox",
                columns: ["DispatchedAt", "Quarantined", "NextAttemptAt"]);

            migrationBuilder.CreateIndex(
                name: "IX_UploadedFiles_Status_CreatedAt",
                schema: "files",
                table: "UploadedFiles",
                columns: ["Status", "CreatedAt"]);

            migrationBuilder.CreateIndex(
                name: "IX_UploadedFiles_UserId_Status_CreatedAt_Id",
                schema: "files",
                table: "UploadedFiles",
                columns: ["UserId", "Status", "CreatedAt", "Id"]);

            migrationBuilder.CreateIndex(
                name: "IX_Work_CleanupCompletedAt_CleanupAfter",
                schema: "files",
                table: "Work",
                columns: ["CleanupCompletedAt", "CleanupAfter"]);

            migrationBuilder.CreateIndex(
                name: "IX_Work_MirroredVersion",
                schema: "files",
                table: "Work",
                column: "MirroredVersion");

            migrationBuilder.CreateIndex(
                name: "IX_Work_NextAttemptAt_LeaseUntil",
                schema: "files",
                table: "Work",
                columns: ["NextAttemptAt", "LeaseUntil"]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ArgumentNullException.ThrowIfNull(migrationBuilder);
            migrationBuilder.DropTable(
                name: "Inbox",
                schema: "files");

            migrationBuilder.DropTable(
                name: "Outbox",
                schema: "files");

            migrationBuilder.DropTable(
                name: "Work",
                schema: "files");

            migrationBuilder.DropTable(
                name: "UploadedFiles",
                schema: "files");
        }
    }
}
