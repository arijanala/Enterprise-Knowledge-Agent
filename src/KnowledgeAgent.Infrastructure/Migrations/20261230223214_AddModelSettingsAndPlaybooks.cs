using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KnowledgeAgent.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddModelSettingsAndPlaybooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Model",
                table: "agent_runs",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PlaybookId",
                table: "agent_runs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlaybookName",
                table: "agent_runs",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlaybookSnapshot",
                table: "agent_runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PlaybookVersion",
                table: "agent_runs",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "model_settings",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SelectedModel = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    LastTestModel = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    LastTestRoute = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastTestStatus = table.Column<int>(type: "integer", nullable: true),
                    LastTestMessage = table.Column<string>(type: "text", nullable: true),
                    LastTestAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_settings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "playbooks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Service = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    GoalTemplate = table.Column<string>(type: "text", nullable: false),
                    AllowedTools = table.Column<string[]>(type: "text[]", nullable: false),
                    RequiredEvidenceSources = table.Column<string[]>(type: "text[]", nullable: false),
                    ApprovalExpectationsJson = table.Column<string>(type: "text", nullable: false),
                    VerificationStepsJson = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PublishedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RetiredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ValidationSummary = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_playbooks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_playbooks_TenantId_Name_Version",
                table: "playbooks",
                columns: new[] { "TenantId", "Name", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_playbooks_TenantId_Status",
                table: "playbooks",
                columns: new[] { "TenantId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "model_settings");

            migrationBuilder.DropTable(
                name: "playbooks");

            migrationBuilder.DropColumn(
                name: "Model",
                table: "agent_runs");

            migrationBuilder.DropColumn(
                name: "PlaybookId",
                table: "agent_runs");

            migrationBuilder.DropColumn(
                name: "PlaybookName",
                table: "agent_runs");

            migrationBuilder.DropColumn(
                name: "PlaybookSnapshot",
                table: "agent_runs");

            migrationBuilder.DropColumn(
                name: "PlaybookVersion",
                table: "agent_runs");
        }
    }
}
