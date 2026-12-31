using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KnowledgeAgent.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddActorDisplayNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CreatedByDisplayName",
                table: "incident_tickets",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolvedByDisplayName",
                table: "incident_tickets",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ActorDisplayName",
                table: "audit_events",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CreatedByDisplayName",
                table: "agent_runs",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecidedByDisplayName",
                table: "agent_approvals",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestedByDisplayName",
                table: "agent_approvals",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CreatedByDisplayName",
                table: "incident_tickets");

            migrationBuilder.DropColumn(
                name: "ResolvedByDisplayName",
                table: "incident_tickets");

            migrationBuilder.DropColumn(
                name: "ActorDisplayName",
                table: "audit_events");

            migrationBuilder.DropColumn(
                name: "CreatedByDisplayName",
                table: "agent_runs");

            migrationBuilder.DropColumn(
                name: "DecidedByDisplayName",
                table: "agent_approvals");

            migrationBuilder.DropColumn(
                name: "RequestedByDisplayName",
                table: "agent_approvals");
        }
    }
}
