using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class OrderWorkflowSignals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SignalWork",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    ConfigurationDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    LastOrdinal = table.Column<long>(type: "bigint", nullable: false),
                    SettledOrdinal = table.Column<long>(type: "bigint", nullable: false),
                    WakeUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ClaimId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    LeaseUntilUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignalWork", x => new { x.ScopeId, x.RunId });
                    table.CheckConstraint("CK_SignalWork_Lease", "([Epoch] >= 0 AND [ClaimId] IS NULL AND [LeaseUntilUtc] IS NULL) OR ([Epoch] > 0 AND [ClaimId] IS NOT NULL AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' AND [LeaseUntilUtc] IS NOT NULL AND [WakeUtc] IS NOT NULL AND [LeaseUntilUtc] = [WakeUtc])");
                    table.CheckConstraint("CK_SignalWork_Progress", "[SettledOrdinal] >= 0 AND [LastOrdinal] >= [SettledOrdinal] AND DATALENGTH([ConfigurationDigest]) = 64 AND (([SettledOrdinal] = [LastOrdinal] AND [WakeUtc] IS NULL) OR ([SettledOrdinal] < [LastOrdinal] AND [WakeUtc] IS NOT NULL))");
                    table.ForeignKey(
                        name: "FK_SignalWork_PurposeAdmissions_ScopeId_RunId_GroupId_Generation",
                        columns: x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "PurposeAdmissions",
                        principalColumns: new[] { "ScopeId", "RunId", "GroupId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SignalWork_StartDispatches_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "StartDispatches",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SignalWaits",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Reference = table.Column<byte[]>(type: "varbinary(129)", maxLength: 129, nullable: false),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Specification = table.Column<byte[]>(type: "varbinary(max)", maxLength: 8192, nullable: false),
                    ParkingTicks = table.Column<long>(type: "bigint", nullable: false),
                    EvidenceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignalWaits", x => new { x.ScopeId, x.Reference });
                    table.UniqueConstraint("AK_SignalWaits_ScopeId_RunId_Reference", x => new { x.ScopeId, x.RunId, x.Reference });
                    table.CheckConstraint("CK_SignalWait_Bounds", "DATALENGTH([Reference]) BETWEEN 2 AND 129 AND DATALENGTH([Specification]) BETWEEN 1 AND 8192 AND [ParkingTicks] BETWEEN 1 AND 864000000000 AND DATALENGTH([EvidenceDigest]) = 64");
                    table.ForeignKey(
                        name: "FK_SignalWaits_SignalWork_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "SignalWork",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SignalInputs",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Ordinal = table.Column<long>(type: "bigint", nullable: false),
                    Reference = table.Column<byte[]>(type: "varbinary(129)", maxLength: 129, nullable: false),
                    Producer = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    MessageId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Actor = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    PermissionRevision = table.Column<long>(type: "bigint", nullable: false),
                    Operation = table.Column<byte[]>(type: "varbinary(129)", maxLength: 129, nullable: false),
                    Result = table.Column<byte[]>(type: "varbinary(max)", maxLength: 65536, nullable: false),
                    InputDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    AcceptedUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Disposition = table.Column<string>(type: "varchar(12)", unicode: false, maxLength: 12, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ExpiresUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    EvidenceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignalInputs", x => new { x.ScopeId, x.RunId, x.Ordinal });
                    table.CheckConstraint("CK_SignalInput_Bounds", "[Ordinal] > 0 AND [PermissionRevision] > 0 AND DATALENGTH([Operation]) BETWEEN 2 AND 129 AND DATALENGTH([Result]) BETWEEN 1 AND 65536 AND DATALENGTH([InputDigest]) = 64 AND DATALENGTH([EvidenceDigest]) = 64");
                    table.CheckConstraint("CK_SignalInput_Receipt", "DATEPART(TZOFFSET, [AcceptedUtc]) = 0 AND (([Disposition] = 'received' AND [ExpiresUtc] IS NULL) OR ([Disposition] = 'parked' AND [ExpiresUtc] IS NOT NULL AND [ExpiresUtc] > [AcceptedUtc]))");
                    table.ForeignKey(
                        name: "FK_SignalInputs_SignalWaits_ScopeId_RunId_Reference",
                        columns: x => new { x.ScopeId, x.RunId, x.Reference },
                        principalSchema: "workflow_publication",
                        principalTable: "SignalWaits",
                        principalColumns: new[] { "ScopeId", "RunId", "Reference" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SignalFacts",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Ordinal = table.Column<long>(type: "bigint", nullable: false),
                    Stage = table.Column<string>(type: "varchar(10)", unicode: false, maxLength: 10, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Disposition = table.Column<string>(type: "varchar(12)", unicode: false, maxLength: 12, nullable: false, collation: "Latin1_General_100_BIN2"),
                    VisitId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    State = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Checkpoint = table.Column<byte[]>(type: "varbinary(4096)", maxLength: 4096, nullable: true),
                    EvidenceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignalFacts", x => new { x.ScopeId, x.RunId, x.Ordinal, x.Stage });
                    table.CheckConstraint("CK_SignalFact_Evidence", "DATALENGTH([EvidenceDigest]) = 64 AND DATEPART(TZOFFSET, [AtUtc]) = 0");
                    table.CheckConstraint("CK_SignalFact_Stage", "([Stage] = 'reserved' AND [Disposition] = 'reserved' AND [Checkpoint] IS NULL) OR ([Stage] = 'settled' AND [Disposition] IN ('expired','stale','unhandled') AND [Checkpoint] IS NULL) OR ([Stage] = 'settled' AND [Disposition] = 'applied' AND [Checkpoint] IS NOT NULL AND DATALENGTH([Checkpoint]) > 0)");
                    table.ForeignKey(
                        name: "FK_SignalFacts_SignalInputs_ScopeId_RunId_Ordinal",
                        columns: x => new { x.ScopeId, x.RunId, x.Ordinal },
                        principalSchema: "workflow_publication",
                        principalTable: "SignalInputs",
                        principalColumns: new[] { "ScopeId", "RunId", "Ordinal" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SignalMessages",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Producer = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    MessageId = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Ordinal = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignalMessages", x => new { x.ScopeId, x.Producer, x.MessageId });
                    table.ForeignKey(
                        name: "FK_SignalMessages_SignalInputs_ScopeId_RunId_Ordinal",
                        columns: x => new { x.ScopeId, x.RunId, x.Ordinal },
                        principalSchema: "workflow_publication",
                        principalTable: "SignalInputs",
                        principalColumns: new[] { "ScopeId", "RunId", "Ordinal" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SignalFacts_ScopeId_RunId_VisitId",
                schema: "workflow_publication",
                table: "SignalFacts",
                columns: new[] { "ScopeId", "RunId", "VisitId" },
                unique: true,
                filter: "[Stage] = 'reserved'");

            migrationBuilder.CreateIndex(
                name: "IX_SignalInputs_ScopeId_RunId_Operation",
                schema: "workflow_publication",
                table: "SignalInputs",
                columns: new[] { "ScopeId", "RunId", "Operation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SignalInputs_ScopeId_RunId_Reference",
                schema: "workflow_publication",
                table: "SignalInputs",
                columns: new[] { "ScopeId", "RunId", "Reference" });

            migrationBuilder.CreateIndex(
                name: "IX_SignalMessages_ScopeId_RunId_Ordinal",
                schema: "workflow_publication",
                table: "SignalMessages",
                columns: new[] { "ScopeId", "RunId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_SignalWork_ScopeId_GroupId_Generation_ConfigurationDigest_WakeUtc_RunId",
                schema: "workflow_publication",
                table: "SignalWork",
                columns: new[] { "ScopeId", "GroupId", "Generation", "ConfigurationDigest", "WakeUtc", "RunId" },
                filter: "[WakeUtc] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SignalWork_ScopeId_RunId_GroupId_Generation",
                schema: "workflow_publication",
                table: "SignalWork",
                columns: new[] { "ScopeId", "RunId", "GroupId", "Generation" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SignalFacts",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "SignalMessages",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "SignalInputs",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "SignalWaits",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "SignalWork",
                schema: "workflow_publication");
        }
    }
}
