using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KnowledgeAgent.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class QueueRunsAndScopeSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "ScopeGroups",
                table: "agent_runs",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ScopeIsAdministrator",
                table: "agent_runs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string[]>(
                name: "ScopeRoles",
                table: "agent_runs",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "ScopeUserIds",
                table: "agent_runs",
                type: "text[]",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ScopeGroups",
                table: "agent_runs");

            migrationBuilder.DropColumn(
                name: "ScopeIsAdministrator",
                table: "agent_runs");

            migrationBuilder.DropColumn(
                name: "ScopeRoles",
                table: "agent_runs");

            migrationBuilder.DropColumn(
                name: "ScopeUserIds",
                table: "agent_runs");
        }
    }
}
