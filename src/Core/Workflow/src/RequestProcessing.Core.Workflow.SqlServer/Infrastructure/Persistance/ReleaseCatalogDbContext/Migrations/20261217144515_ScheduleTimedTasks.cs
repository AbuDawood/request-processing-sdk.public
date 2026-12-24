using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class ScheduleTimedTasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TimedRuns",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    ConfigurationDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Snapshot = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    SnapshotDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    LastOrdinal = table.Column<long>(type: "bigint", nullable: false),
                    SettledOrdinal = table.Column<long>(type: "bigint", nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    ClaimId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LeaseUntilUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TimedRuns", x => new { x.ScopeId, x.RunId });
                    table.CheckConstraint("CK_TimedRun_Fence", "([ClaimId] IS NULL AND [LeaseUntilUtc] IS NULL) OR ([ClaimId] IS NOT NULL AND [Epoch] > 0 AND [LastOrdinal] > [SettledOrdinal] AND [LeaseUntilUtc] IS NOT NULL AND DATEPART(TZOFFSET,[LeaseUntilUtc]) = 0)");
                    table.CheckConstraint("CK_TimedRun_Progress", "[SettledOrdinal] >= 0 AND [LastOrdinal] >= [SettledOrdinal] AND [Epoch] >= 0 AND DATALENGTH([Snapshot]) > 0 AND DATALENGTH([SnapshotDigest]) = 64 AND DATALENGTH([ConfigurationDigest]) = 64");
                    table.ForeignKey(
                        name: "FK_TimedRuns_PurposeAdmissions_ScopeId_RunId_GroupId_Generation",
                        columns: x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "PurposeAdmissions",
                        principalColumns: new[] { "ScopeId", "RunId", "GroupId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TimedRuns_StartDispatches_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "StartDispatches",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TimedInputs",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Ordinal = table.Column<long>(type: "bigint", nullable: false),
                    InputKey = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    InputDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Timer = table.Column<bool>(type: "bit", nullable: false),
                    Body = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    AcceptedUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Disposition = table.Column<string>(type: "varchar(48)", unicode: false, maxLength: 48, nullable: true, collation: "Latin1_General_100_BIN2"),
                    Evidence = table.Column<byte[]>(type: "varbinary(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TimedInputs", x => new { x.ScopeId, x.RunId, x.Ordinal });
                    table.CheckConstraint("CK_TimedInput_Receipt", "[Ordinal] > 0 AND DATALENGTH([InputKey]) = 64 AND DATALENGTH([InputDigest]) = 64 AND DATALENGTH([Body]) BETWEEN 1 AND 65536 AND DATEPART(TZOFFSET,[AcceptedUtc]) = 0 AND (([Disposition] IS NULL AND [Evidence] IS NULL) OR ([Disposition] IS NOT NULL AND [Evidence] IS NOT NULL))");
                    table.ForeignKey(
                        name: "FK_TimedInputs_TimedRuns_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "TimedRuns",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TimedIntents",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Operation = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Ordinal = table.Column<long>(type: "bigint", nullable: false),
                    Slot = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    VisitId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Activation = table.Column<int>(type: "int", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TimedIntents", x => new { x.ScopeId, x.RunId, x.Operation });
                    table.CheckConstraint("CK_TimedIntent_Source", "DATALENGTH([Operation]) = 64 AND DATALENGTH([VisitId]) = 64 AND [Ordinal] >= 0 AND [Activation] > 0 AND [Revision] >= 0 AND DATEPART(TZOFFSET,[CreatedUtc]) = 0");
                    table.ForeignKey(
                        name: "FK_TimedIntents_TimedRuns_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "TimedRuns",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TimedWaits",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VisitId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Name = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RuleDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    AnchorUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DueUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    EnqueuedOrdinal = table.Column<long>(type: "bigint", nullable: true),
                    RetiredUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TimedWaits", x => new { x.ScopeId, x.RunId, x.VisitId, x.Name });
                    table.CheckConstraint("CK_TimedWait_Clock", "DATALENGTH([VisitId]) = 64 AND DATALENGTH([RuleDigest]) = 64 AND [DueUtc] > [AnchorUtc] AND DATEPART(TZOFFSET,[AnchorUtc]) = 0 AND DATEPART(TZOFFSET,[DueUtc]) = 0 AND ([EnqueuedOrdinal] IS NULL OR [EnqueuedOrdinal] > 0)");
                    table.ForeignKey(
                        name: "FK_TimedWaits_TimedRuns_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "TimedRuns",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TimedInputs_ScopeId_RunId_InputKey",
                schema: "workflow_publication",
                table: "TimedInputs",
                columns: new[] { "ScopeId", "RunId", "InputKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TimedIntents_ScopeId_RunId_Ordinal",
                schema: "workflow_publication",
                table: "TimedIntents",
                columns: new[] { "ScopeId", "RunId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_TimedRuns_ScopeId_GroupId_Generation_ConfigurationDigest_LeaseUntilUtc_RunId",
                schema: "workflow_publication",
                table: "TimedRuns",
                columns: new[] { "ScopeId", "GroupId", "Generation", "ConfigurationDigest", "LeaseUntilUtc", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_TimedRuns_ScopeId_RunId_GroupId_Generation",
                schema: "workflow_publication",
                table: "TimedRuns",
                columns: new[] { "ScopeId", "RunId", "GroupId", "Generation" });

            migrationBuilder.CreateIndex(
                name: "IX_TimedWaits_ScopeId_DueUtc_Name_RunId",
                schema: "workflow_publication",
                table: "TimedWaits",
                columns: new[] { "ScopeId", "DueUtc", "Name", "RunId" },
                filter: "[RetiredUtc] IS NULL AND [EnqueuedOrdinal] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TimedWaits_ScopeId_RunId_EnqueuedOrdinal",
                schema: "workflow_publication",
                table: "TimedWaits",
                columns: new[] { "ScopeId", "RunId", "EnqueuedOrdinal" },
                unique: true,
                filter: "[EnqueuedOrdinal] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TimedInputs",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "TimedIntents",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "TimedWaits",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "TimedRuns",
                schema: "workflow_publication");
        }
    }
}
