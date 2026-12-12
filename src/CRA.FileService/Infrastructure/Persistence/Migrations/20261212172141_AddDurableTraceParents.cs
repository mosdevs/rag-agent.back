using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CRA.FileService.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDurableTraceParents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ArgumentNullException.ThrowIfNull(migrationBuilder);
            migrationBuilder.AddColumn<string>(
                name: "TraceParent",
                schema: "files",
                table: "Work",
                type: "character varying(55)",
                maxLength: 55,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TraceParent",
                schema: "files",
                table: "Outbox",
                type: "character varying(55)",
                maxLength: 55,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ArgumentNullException.ThrowIfNull(migrationBuilder);
            migrationBuilder.DropColumn(
                name: "TraceParent",
                schema: "files",
                table: "Work");

            migrationBuilder.DropColumn(
                name: "TraceParent",
                schema: "files",
                table: "Outbox");
        }
    }
}
