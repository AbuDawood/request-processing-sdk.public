using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class AuditRunControls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ControlAudit",
                schema: "workflow_publication",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CommandId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    HoldId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Stage = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Actor = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Action = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Reason = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Phase = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Disposition = table.Column<string>(type: "varchar(24)", unicode: false, maxLength: 24, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Intent = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Configuration = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Correlation = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    ExpectedRevision = table.Column<long>(type: "bigint", nullable: false),
                    ExpectedGeneration = table.Column<long>(type: "bigint", nullable: false),
                    ExpectedHold = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PriorStage = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false, collation: "Latin1_General_100_BIN2"),
                    OperationDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    JournalSequence = table.Column<long>(type: "bigint", nullable: true),
                    Evidence = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ControlAudit", x => x.Id);
                    table.CheckConstraint("CK_ControlAudit_Observation", "[Phase] IN ('request','confirmation','outcome','rejected') AND DATEPART(TZOFFSET, [AtUtc]) = 0 AND DATALENGTH([Intent]) = 64 AND DATALENGTH([Configuration]) = 64 AND [Revision] >= 0 AND [Generation] >= 0");
                });

            migrationBuilder.CreateTable(
                name: "RunControls",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CommandId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    HoldId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Stage = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ThroughOrdinal = table.Column<long>(type: "bigint", nullable: false),
                    ChangedUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunControls", x => new { x.ScopeId, x.RunId });
                    table.CheckConstraint("CK_RunControl_Progress", "[Revision] >= 0 AND [Generation] >= 0 AND [ThroughOrdinal] >= 0 AND DATEPART(TZOFFSET, [ChangedUtc]) = 0 AND ([Stage] = 'draining' OR [ThroughOrdinal] = 0) AND (([Stage] = 'enabled' AND [HoldId] IS NULL) OR ([Stage] IN ('pauseRequested','paused','resumeRequested','draining') AND [HoldId] IS NOT NULL AND [Generation] > 0))");
                    table.ForeignKey(
                        name: "FK_RunControls_StartDispatches_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "StartDispatches",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ControlAudit_ScopeId_CommandId",
                schema: "workflow_publication",
                table: "ControlAudit",
                columns: new[] { "ScopeId", "CommandId" },
                unique: true,
                filter: "[Phase] = 'request'");

            migrationBuilder.CreateIndex(
                name: "IX_ControlAudit_ScopeId_RunId_CommandId_Id",
                schema: "workflow_publication",
                table: "ControlAudit",
                columns: new[] { "ScopeId", "RunId", "CommandId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_ControlAudit_ScopeId_RunId_Id",
                schema: "workflow_publication",
                table: "ControlAudit",
                columns: new[] { "ScopeId", "RunId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ControlAudit",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "RunControls",
                schema: "workflow_publication");
        }
    }
}
