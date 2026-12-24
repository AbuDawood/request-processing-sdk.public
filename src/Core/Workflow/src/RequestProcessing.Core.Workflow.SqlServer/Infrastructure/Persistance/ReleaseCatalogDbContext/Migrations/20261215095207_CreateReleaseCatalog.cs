using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class CreateReleaseCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "workflow_publication");

            migrationBuilder.CreateTable(
                name: "MachineRevisions",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    MachineId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    MachineVersion = table.Column<int>(type: "int", nullable: false),
                    Digest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MachineRevisions", x => new { x.ScopeId, x.MachineId, x.MachineVersion });
                    table.CheckConstraint("CK_MachineRevision", "[MachineVersion] > 0 AND LEN([Digest]) = 64");
                });

            migrationBuilder.CreateTable(
                name: "PublishedArtifacts",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReleaseId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReleaseVersion = table.Column<int>(type: "int", nullable: false),
                    MachineId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    MachineVersion = table.Column<int>(type: "int", nullable: false),
                    Digest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Source = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Format = table.Column<string>(type: "varchar(4)", unicode: false, maxLength: 4, nullable: false, collation: "Latin1_General_100_BIN2"),
                    SourceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Reader = table.Column<int>(type: "int", nullable: false),
                    Graph = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Publisher = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PublishedArtifacts", x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion });
                    table.CheckConstraint("CK_PublishedArtifact", "[ReleaseVersion] > 0 AND LEN([Digest]) = 64 AND LEN([SourceDigest]) = 64");
                    table.ForeignKey(
                        name: "FK_PublishedArtifacts_MachineRevisions_ScopeId_MachineId_MachineVersion",
                        columns: x => new { x.ScopeId, x.MachineId, x.MachineVersion },
                        principalSchema: "workflow_publication",
                        principalTable: "MachineRevisions",
                        principalColumns: new[] { "ScopeId", "MachineId", "MachineVersion" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RouteHeads",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RouteId = table.Column<string>(type: "varchar(242)", unicode: false, maxLength: 242, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    ReleaseId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReleaseVersion = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RouteHeads", x => new { x.ScopeId, x.RouteId });
                    table.CheckConstraint("CK_HeadGeneration", "[Generation] > 0");
                    table.ForeignKey(
                        name: "FK_RouteHeads_PublishedArtifacts_ScopeId_ReleaseId_ReleaseVersion",
                        columns: x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion },
                        principalSchema: "workflow_publication",
                        principalTable: "PublishedArtifacts",
                        principalColumns: new[] { "ScopeId", "ReleaseId", "ReleaseVersion" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SelectionChanges",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RouteId = table.Column<string>(type: "varchar(242)", unicode: false, maxLength: 242, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    ChangeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PreviousId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: true, collation: "Latin1_General_100_BIN2"),
                    PreviousVersion = table.Column<int>(type: "int", nullable: true),
                    ReleaseId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReleaseVersion = table.Column<int>(type: "int", nullable: false),
                    Actor = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SelectionChanges", x => new { x.ScopeId, x.RouteId, x.Generation });
                    table.CheckConstraint("CK_SelectionPrevious", "([Generation] = 1 AND [PreviousId] IS NULL AND [PreviousVersion] IS NULL) OR ([Generation] > 1 AND [PreviousId] IS NOT NULL AND [PreviousVersion] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_SelectionChanges_PublishedArtifacts_ScopeId_PreviousId_PreviousVersion",
                        columns: x => new { x.ScopeId, x.PreviousId, x.PreviousVersion },
                        principalSchema: "workflow_publication",
                        principalTable: "PublishedArtifacts",
                        principalColumns: new[] { "ScopeId", "ReleaseId", "ReleaseVersion" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SelectionChanges_PublishedArtifacts_ScopeId_ReleaseId_ReleaseVersion",
                        columns: x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion },
                        principalSchema: "workflow_publication",
                        principalTable: "PublishedArtifacts",
                        principalColumns: new[] { "ScopeId", "ReleaseId", "ReleaseVersion" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SelectionChanges_RouteHeads_ScopeId_RouteId",
                        columns: x => new { x.ScopeId, x.RouteId },
                        principalSchema: "workflow_publication",
                        principalTable: "RouteHeads",
                        principalColumns: new[] { "ScopeId", "RouteId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PublishedArtifacts_ScopeId_MachineId_MachineVersion",
                schema: "workflow_publication",
                table: "PublishedArtifacts",
                columns: new[] { "ScopeId", "MachineId", "MachineVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_RouteHeads_ScopeId_ReleaseId_ReleaseVersion",
                schema: "workflow_publication",
                table: "RouteHeads",
                columns: new[] { "ScopeId", "ReleaseId", "ReleaseVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_SelectionChanges_ScopeId_PreviousId_PreviousVersion",
                schema: "workflow_publication",
                table: "SelectionChanges",
                columns: new[] { "ScopeId", "PreviousId", "PreviousVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_SelectionChanges_ScopeId_ReleaseId_ReleaseVersion",
                schema: "workflow_publication",
                table: "SelectionChanges",
                columns: new[] { "ScopeId", "ReleaseId", "ReleaseVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_SelectionChanges_ScopeId_RouteId_ChangeId",
                schema: "workflow_publication",
                table: "SelectionChanges",
                columns: new[] { "ScopeId", "RouteId", "ChangeId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SelectionChanges",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "RouteHeads",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "PublishedArtifacts",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "MachineRevisions",
                schema: "workflow_publication");
        }
    }
}
