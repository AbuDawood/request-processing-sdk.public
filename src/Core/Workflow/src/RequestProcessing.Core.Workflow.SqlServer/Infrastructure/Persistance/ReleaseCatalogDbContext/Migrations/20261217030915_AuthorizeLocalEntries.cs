using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class AuthorizeLocalEntries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EntryWork",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StartStage = table.Column<string>(type: "varchar(10)", unicode: false, maxLength: 10, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Reference = table.Column<byte[]>(type: "varbinary(129)", maxLength: 129, nullable: false),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    ConfigurationDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Operation = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    OwnerKey = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Input = table.Column<byte[]>(type: "varbinary(max)", maxLength: 65536, nullable: false),
                    InputDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    BindingDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RegisteredUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    EvidenceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    WakeUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ClaimId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    LeaseUntilUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EntryWork", x => new { x.ScopeId, x.RunId });
                    table.CheckConstraint("CK_EntryWork_Lease", "([Epoch] >= 0 AND [ClaimId] IS NULL AND [LeaseUntilUtc] IS NULL) OR ([Epoch] > 0 AND [ClaimId] IS NOT NULL AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' AND [LeaseUntilUtc] IS NOT NULL AND [WakeUtc] IS NOT NULL AND [WakeUtc] = [LeaseUntilUtc])");
                    table.CheckConstraint("CK_EntryWork_Origin", "[StartStage] = 'confirmed' AND [Generation] > 0 AND DATEPART(TZOFFSET, [RegisteredUtc]) = 0 AND DATALENGTH([Input]) BETWEEN 1 AND 65536 AND DATALENGTH([Operation]) = 64 AND DATALENGTH([OwnerKey]) = 64 AND DATALENGTH([ConfigurationDigest]) = 64 AND DATALENGTH([InputDigest]) = 64 AND DATALENGTH([BindingDigest]) = 64 AND DATALENGTH([EvidenceDigest]) = 64");
                    table.ForeignKey(
                        name: "FK_EntryWork_SignalWaits_ScopeId_RunId_Reference",
                        columns: x => new { x.ScopeId, x.RunId, x.Reference },
                        principalSchema: "workflow_publication",
                        principalTable: "SignalWaits",
                        principalColumns: new[] { "ScopeId", "RunId", "Reference" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EntryWork_StartDispatchFacts_ScopeId_RunId_StartStage",
                        columns: x => new { x.ScopeId, x.RunId, x.StartStage },
                        principalSchema: "workflow_publication",
                        principalTable: "StartDispatchFacts",
                        principalColumns: new[] { "ScopeId", "RunId", "Stage" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "EntryFacts",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    Stage = table.Column<string>(type: "varchar(10)", unicode: false, maxLength: 10, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Sequence = table.Column<int>(type: "int", nullable: false),
                    ClaimId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    FactDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EntryFacts", x => new { x.ScopeId, x.RunId, x.Epoch, x.Stage, x.Sequence });
                    table.CheckConstraint("CK_EntryFact_Identity", "[Epoch] > 0 AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' AND DATEPART(TZOFFSET, [AtUtc]) = 0 AND DATALENGTH([FactDigest]) = 64");
                    table.CheckConstraint("CK_EntryFact_Stage", "([Stage] IN ('claimed','authorized') AND [Sequence] = 0) OR ([Stage] = 'probe' AND [Sequence] > 0)");
                    table.ForeignKey(
                        name: "FK_EntryFacts_EntryWork_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "EntryWork",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EntryFacts_ScopeId_RunId",
                schema: "workflow_publication",
                table: "EntryFacts",
                columns: new[] { "ScopeId", "RunId" },
                unique: true,
                filter: "[Stage] = 'authorized'");

            migrationBuilder.CreateIndex(
                name: "IX_EntryFacts_ScopeId_RunId_Sequence",
                schema: "workflow_publication",
                table: "EntryFacts",
                columns: new[] { "ScopeId", "RunId", "Sequence" },
                unique: true,
                filter: "[Stage] = 'probe'");

            migrationBuilder.CreateIndex(
                name: "IX_EntryWork_ScopeId_GroupId_Generation_ConfigurationDigest_WakeUtc_RunId",
                schema: "workflow_publication",
                table: "EntryWork",
                columns: new[] { "ScopeId", "GroupId", "Generation", "ConfigurationDigest", "WakeUtc", "RunId" },
                filter: "[WakeUtc] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_EntryWork_ScopeId_Operation",
                schema: "workflow_publication",
                table: "EntryWork",
                columns: new[] { "ScopeId", "Operation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EntryWork_ScopeId_OwnerKey",
                schema: "workflow_publication",
                table: "EntryWork",
                columns: new[] { "ScopeId", "OwnerKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EntryWork_ScopeId_RunId_Reference",
                schema: "workflow_publication",
                table: "EntryWork",
                columns: new[] { "ScopeId", "RunId", "Reference" });

            migrationBuilder.CreateIndex(
                name: "IX_EntryWork_ScopeId_RunId_StartStage",
                schema: "workflow_publication",
                table: "EntryWork",
                columns: new[] { "ScopeId", "RunId", "StartStage" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EntryFacts",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "EntryWork",
                schema: "workflow_publication");
        }
    }
}
