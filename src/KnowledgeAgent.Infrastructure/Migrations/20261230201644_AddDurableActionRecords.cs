using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KnowledgeAgent.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDurableActionRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "agent_action_records",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApprovalId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToolName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Arguments = table.Column<string>(type: "text", nullable: false),
                    ArgumentsHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PolicyFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DispatchStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ResultSummary = table.Column<string>(type: "text", nullable: true),
                    ReconciliationStateObserved = table.Column<bool>(type: "boolean", nullable: true),
                    RequestedStateObserved = table.Column<bool>(type: "boolean", nullable: true),
                    ReconciliationSummary = table.Column<string>(type: "text", nullable: true),
                    ReconciliationSource = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ReconciledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ObservedDesiredReplicas = table.Column<int>(type: "integer", nullable: true),
                    ObservedReadyReplicas = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_action_records", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_action_records_agent_runs_RunId",
                        column: x => x.RunId,
                        principalTable: "agent_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_agent_action_records_ApprovalId_PolicyFingerprint",
                table: "agent_action_records",
                columns: new[] { "ApprovalId", "PolicyFingerprint" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_action_records_RunId",
                table: "agent_action_records",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_agent_action_records_State_DispatchStartedAt",
                table: "agent_action_records",
                columns: new[] { "State", "DispatchStartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_action_records");
        }
    }
}
