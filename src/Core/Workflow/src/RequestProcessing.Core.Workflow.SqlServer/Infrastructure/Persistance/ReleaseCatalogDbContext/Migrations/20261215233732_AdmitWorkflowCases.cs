using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class AdmitWorkflowCases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AdmissionAuthorities",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Owner = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Actor = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Producer = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Tenant = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    PermissionRevision = table.Column<long>(type: "bigint", nullable: false),
                    RuleRevision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdmissionAuthorities", x => new { x.ScopeId, x.Owner, x.Actor, x.Producer });
                    table.CheckConstraint("CK_AdmissionAuthority_Revision", "[PermissionRevision] > 0 AND [RuleRevision] > 0");
                });

            migrationBuilder.CreateTable(
                name: "GroupGenerations",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GroupGenerations", x => new { x.ScopeId, x.GroupId, x.Generation });
                    table.CheckConstraint("CK_GroupGeneration_Revision", "[Generation] > 0 AND [Revision] > 0");
                    table.CheckConstraint("CK_GroupGeneration_State", "[State] IN ('Active','Draining','Offline')");
                });

            migrationBuilder.CreateTable(
                name: "CaseBindings",
                schema: "workflow_publication",
                columns: table => new
                {
                    CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Owner = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    SubjectNamespace = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Subject = table.Column<byte[]>(type: "varbinary(129)", maxLength: 129, nullable: false),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    PolicyRevision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CaseBindings", x => x.CaseId);
                    table.UniqueConstraint("AK_CaseBindings_ScopeId_CaseId_GroupId_Generation", x => new { x.ScopeId, x.CaseId, x.GroupId, x.Generation });
                    table.CheckConstraint("CK_CaseBinding_Revision", "[PolicyRevision] > 0");
                    table.ForeignKey(
                        name: "FK_CaseBindings_GroupGenerations_ScopeId_GroupId_Generation",
                        columns: x => new { x.ScopeId, x.GroupId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "GroupGenerations",
                        principalColumns: new[] { "ScopeId", "GroupId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "GroupEligibilities",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    Tenant = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Workload = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ConfigurationDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Allowed = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GroupEligibilities", x => new { x.ScopeId, x.GroupId, x.Generation, x.Tenant, x.Workload, x.ConfigurationDigest });
                    table.CheckConstraint("CK_GroupEligibility_Revision", "[Revision] > 0");
                    table.ForeignKey(
                        name: "FK_GroupEligibilities_GroupGenerations_ScopeId_GroupId_Generation",
                        columns: x => new { x.ScopeId, x.GroupId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "GroupGenerations",
                        principalColumns: new[] { "ScopeId", "GroupId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PlacementMappings",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    DefinitionId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Tenant = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Workload = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    PolicyRevision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlacementMappings", x => new { x.ScopeId, x.DefinitionId, x.Tenant, x.Workload, x.GroupId, x.Generation });
                    table.CheckConstraint("CK_PlacementMapping_Revision", "[PolicyRevision] > 0");
                    table.ForeignKey(
                        name: "FK_PlacementMappings_GroupGenerations_ScopeId_GroupId_Generation",
                        columns: x => new { x.ScopeId, x.GroupId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "GroupGenerations",
                        principalColumns: new[] { "ScopeId", "GroupId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PurposeAdmissions",
                schema: "workflow_publication",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Purpose = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    RouteId = table.Column<string>(type: "varchar(242)", unicode: false, maxLength: 242, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Activation = table.Column<long>(type: "bigint", nullable: false),
                    ConfigurationDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    AcceptedUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Input = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    InputDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PurposeAdmissions", x => x.RunId);
                    table.UniqueConstraint("AK_PurposeAdmissions_ScopeId_RunId", x => new { x.ScopeId, x.RunId });
                    table.UniqueConstraint("AK_PurposeAdmissions_ScopeId_RunId_GroupId_Generation", x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation });
                    table.CheckConstraint("CK_PurposeAdmission_Input", "DATALENGTH([Input]) BETWEEN 1 AND 65536");
                    table.CheckConstraint("CK_PurposeAdmission_Revision", "[Activation] > 0");
                    table.ForeignKey(
                        name: "FK_PurposeAdmissions_CaseBindings_ScopeId_CaseId_GroupId_Generation",
                        columns: x => new { x.ScopeId, x.CaseId, x.GroupId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "CaseBindings",
                        principalColumns: new[] { "ScopeId", "CaseId", "GroupId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PurposeAdmissions_RouteConfigurations_ScopeId_RouteId_Activation",
                        columns: x => new { x.ScopeId, x.RouteId, x.Activation },
                        principalSchema: "workflow_publication",
                        principalTable: "RouteConfigurations",
                        principalColumns: new[] { "ScopeId", "RouteId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AdmissionFacts",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Actor = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Producer = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    CommandKey = table.Column<byte[]>(type: "varbinary(129)", maxLength: 129, nullable: false),
                    PermissionRevision = table.Column<long>(type: "bigint", nullable: false),
                    RuleRevision = table.Column<long>(type: "bigint", nullable: false),
                    GroupRevision = table.Column<long>(type: "bigint", nullable: false),
                    MembershipRevision = table.Column<long>(type: "bigint", nullable: false),
                    EvidenceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdmissionFacts", x => new { x.ScopeId, x.RunId });
                    table.CheckConstraint("CK_AdmissionFact_Revision", "[PermissionRevision] > 0 AND [RuleRevision] > 0 AND [GroupRevision] > 0 AND [MembershipRevision] > 0");
                    table.ForeignKey(
                        name: "FK_AdmissionFacts_PurposeAdmissions_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "PurposeAdmissions",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CommandReceipts",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Producer = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    CommandKey = table.Column<byte[]>(type: "varbinary(129)", maxLength: 129, nullable: false),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CommandReceipts", x => new { x.ScopeId, x.Producer, x.CommandKey });
                    table.ForeignKey(
                        name: "FK_CommandReceipts_PurposeAdmissions_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "PurposeAdmissions",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PendingStarts",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendingStarts", x => new { x.ScopeId, x.RunId });
                    table.ForeignKey(
                        name: "FK_PendingStarts_PurposeAdmissions_ScopeId_RunId_GroupId_Generation",
                        columns: x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "PurposeAdmissions",
                        principalColumns: new[] { "ScopeId", "RunId", "GroupId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CaseBindings_ScopeId_GroupId_Generation",
                schema: "workflow_publication",
                table: "CaseBindings",
                columns: new[] { "ScopeId", "GroupId", "Generation" });

            migrationBuilder.CreateIndex(
                name: "IX_CaseBindings_ScopeId_Owner_SubjectNamespace_Subject",
                schema: "workflow_publication",
                table: "CaseBindings",
                columns: new[] { "ScopeId", "Owner", "SubjectNamespace", "Subject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CommandReceipts_ScopeId_RunId",
                schema: "workflow_publication",
                table: "CommandReceipts",
                columns: new[] { "ScopeId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_PendingStarts_ScopeId_RunId_GroupId_Generation",
                schema: "workflow_publication",
                table: "PendingStarts",
                columns: new[] { "ScopeId", "RunId", "GroupId", "Generation" });

            migrationBuilder.CreateIndex(
                name: "IX_PlacementMappings_ScopeId_GroupId_Generation",
                schema: "workflow_publication",
                table: "PlacementMappings",
                columns: new[] { "ScopeId", "GroupId", "Generation" });

            migrationBuilder.CreateIndex(
                name: "IX_PurposeAdmissions_ScopeId_CaseId_GroupId_Generation",
                schema: "workflow_publication",
                table: "PurposeAdmissions",
                columns: new[] { "ScopeId", "CaseId", "GroupId", "Generation" });

            migrationBuilder.CreateIndex(
                name: "IX_PurposeAdmissions_ScopeId_CaseId_Purpose",
                schema: "workflow_publication",
                table: "PurposeAdmissions",
                columns: new[] { "ScopeId", "CaseId", "Purpose" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PurposeAdmissions_ScopeId_RouteId_Activation",
                schema: "workflow_publication",
                table: "PurposeAdmissions",
                columns: new[] { "ScopeId", "RouteId", "Activation" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AdmissionAuthorities",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "AdmissionFacts",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "CommandReceipts",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "GroupEligibilities",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "PendingStarts",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "PlacementMappings",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "PurposeAdmissions",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "CaseBindings",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "GroupGenerations",
                schema: "workflow_publication");
        }
    }
}
