using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class DispatchWorkflowStarts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StartDispatches",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Correlation = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Occurrence = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Cause = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    Tenant = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: true, collation: "Latin1_General_100_BIN2"),
                    Workload = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: true, collation: "Latin1_General_100_BIN2"),
                    EvidenceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ClaimId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    LeaseUntilUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StartDispatches", x => new { x.ScopeId, x.RunId });
                    table.CheckConstraint("CK_StartDispatch_Context", "[Occurrence] <> '00000000-0000-0000-0000-000000000000' AND DATALENGTH([Correlation]) > 0 AND DATALENGTH([EvidenceDigest]) = 64");
                    table.CheckConstraint("CK_StartDispatch_Lease", "([Epoch] >= 0 AND [ClaimId] IS NULL AND [LeaseUntilUtc] IS NULL) OR ([Epoch] > 0 AND [ClaimId] IS NOT NULL AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' AND [LeaseUntilUtc] IS NOT NULL AND DATEPART(TZOFFSET, [LeaseUntilUtc]) = 0)");
                    table.ForeignKey(
                        name: "FK_StartDispatches_PendingStarts_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "PendingStarts",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StartDispatchFacts",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Stage = table.Column<string>(type: "varchar(10)", unicode: false, maxLength: 10, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Reference = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ClaimId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    State = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: true, collation: "Latin1_General_100_BIN2"),
                    VisitId = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: true, collation: "Latin1_General_100_BIN2"),
                    EvidenceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    FactDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StartDispatchFacts", x => new { x.ScopeId, x.RunId, x.Stage });
                    table.CheckConstraint("CK_StartDispatchFact_Identity", "[Epoch] > 0 AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' AND DATEPART(TZOFFSET, [AtUtc]) = 0 AND DATALENGTH([Reference]) = 32 AND DATALENGTH([FactDigest]) = 64");
                    table.CheckConstraint("CK_StartDispatchFact_Stage", "([Stage] = 'authorized' AND [State] IS NULL AND [VisitId] IS NULL AND [EvidenceDigest] IS NULL) OR ([Stage] = 'confirmed' AND [State] IS NOT NULL AND [VisitId] IS NOT NULL AND [EvidenceDigest] IS NOT NULL AND DATALENGTH([EvidenceDigest]) = 64)");
                    table.ForeignKey(
                        name: "FK_StartDispatchFacts_StartDispatches_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "StartDispatches",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StartDispatches_ScopeId_Occurrence",
                schema: "workflow_publication",
                table: "StartDispatches",
                columns: new[] { "ScopeId", "Occurrence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StartDispatchFacts_ScopeId_Reference_Stage",
                schema: "workflow_publication",
                table: "StartDispatchFacts",
                columns: new[] { "ScopeId", "Reference", "Stage" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StartDispatchFacts",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "StartDispatches",
                schema: "workflow_publication");
        }
    }
}
