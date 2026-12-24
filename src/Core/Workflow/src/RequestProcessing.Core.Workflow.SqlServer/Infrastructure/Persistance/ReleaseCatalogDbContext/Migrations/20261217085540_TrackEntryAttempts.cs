using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class TrackEntryAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EntryAttemptFacts",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Sequence = table.Column<int>(type: "int", nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    Attempt = table.Column<int>(type: "int", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Probe = table.Column<int>(type: "int", nullable: false),
                    Stage = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Code = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: false, collation: "Latin1_General_100_BIN2"),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DueUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EvidenceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    FactDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EntryAttemptFacts", x => new { x.ScopeId, x.RunId, x.Sequence });
                    table.CheckConstraint("CK_EntryAttemptFact_Identity", "[Sequence] > 0 AND [Epoch] > 0 AND [Attempt] > 0 AND [Probe] >= 0 AND [AttemptId] <> '00000000-0000-0000-0000-000000000000' AND DATEPART(TZOFFSET, [AtUtc]) = 0 AND DATALENGTH([Code]) > 0 AND DATALENGTH([FactDigest]) = 64");
                    table.CheckConstraint("CK_EntryAttemptFact_Schedule", "([Stage] = 'decision' AND [Code] = 'retry-scheduled' AND [DueUtc] IS NOT NULL AND DATEPART(TZOFFSET, [DueUtc]) = 0 AND [DueUtc] >= [AtUtc]) OR ([Code] <> 'retry-scheduled' AND [DueUtc] IS NULL)");
                    table.CheckConstraint("CK_EntryAttemptFact_Stage", "(([Stage] = 'reserved' AND [Probe] = 0 OR [Stage] = 'probe' AND [Probe] > 0 OR [Stage] = 'decision') AND [EvidenceDigest] IS NULL) OR ([Stage] IN ('resolved','conflict') AND [EvidenceDigest] IS NOT NULL AND DATALENGTH([EvidenceDigest]) = 64)");
                    table.ForeignKey(
                        name: "FK_EntryAttemptFacts_EntryWork_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "EntryWork",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EntryAttemptFacts_ScopeId_RunId",
                schema: "workflow_publication",
                table: "EntryAttemptFacts",
                columns: new[] { "ScopeId", "RunId" },
                unique: true,
                filter: "[Stage] = 'resolved'");

            migrationBuilder.CreateIndex(
                name: "IX_EntryAttemptFacts_ScopeId_RunId_Attempt",
                schema: "workflow_publication",
                table: "EntryAttemptFacts",
                columns: new[] { "ScopeId", "RunId", "Attempt" },
                unique: true,
                filter: "[Stage] = 'reserved'");

            migrationBuilder.CreateIndex(
                name: "IX_EntryAttemptFacts_ScopeId_RunId_AttemptId",
                schema: "workflow_publication",
                table: "EntryAttemptFacts",
                columns: new[] { "ScopeId", "RunId", "AttemptId" },
                unique: true,
                filter: "[Stage] = 'reserved'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EntryAttemptFacts",
                schema: "workflow_publication");
        }
    }
}
