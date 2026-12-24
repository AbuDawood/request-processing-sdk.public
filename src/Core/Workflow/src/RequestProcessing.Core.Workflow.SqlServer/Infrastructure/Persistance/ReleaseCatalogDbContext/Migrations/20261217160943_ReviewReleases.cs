using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class ReviewReleases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DraftRevisions",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReleaseId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReleaseVersion = table.Column<int>(type: "int", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Format = table.Column<string>(type: "varchar(4)", unicode: false, maxLength: 4, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Source = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SourceDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ChangeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Actor = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DraftRevisions", x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion, x.Revision });
                    table.CheckConstraint("CK_DraftRevision", "[Revision] > 0 AND [ReleaseVersion] > 0 AND [Format] IN ('json','yaml') AND DATALENGTH([SourceDigest]) = 64 AND DATEPART(TZOFFSET,[AtUtc]) = 0");
                });

            migrationBuilder.CreateTable(
                name: "ReleaseLifecycles",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReleaseId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReleaseVersion = table.Column<int>(type: "int", nullable: false),
                    Stage = table.Column<string>(type: "varchar(12)", unicode: false, maxLength: 12, nullable: false, collation: "Latin1_General_100_BIN2"),
                    DraftRevision = table.Column<long>(type: "bigint", nullable: true),
                    PlanDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReviewDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    CoverageDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    ChangeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Actor = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReleaseLifecycles", x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion, x.Stage });
                    table.CheckConstraint("CK_ReleaseLifecycle", "DATALENGTH([PlanDigest]) = 64 AND DATEPART(TZOFFSET,[AtUtc]) = 0 AND (([Stage] = 'Published' AND [DraftRevision] IS NOT NULL AND [ReviewDigest] IS NOT NULL AND DATALENGTH([ReviewDigest]) = 64 AND [CoverageDigest] IS NULL) OR ([Stage] = 'Retired' AND [DraftRevision] IS NULL AND [ReviewDigest] IS NULL AND [CoverageDigest] IS NULL) OR ([Stage] = 'Archived' AND [DraftRevision] IS NULL AND [ReviewDigest] IS NULL AND [CoverageDigest] IS NOT NULL AND DATALENGTH([CoverageDigest]) = 64))");
                    table.ForeignKey(
                        name: "FK_ReleaseLifecycles_DraftRevisions_ScopeId_ReleaseId_ReleaseVersion_DraftRevision",
                        columns: x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion, x.DraftRevision },
                        principalSchema: "workflow_publication",
                        principalTable: "DraftRevisions",
                        principalColumns: new[] { "ScopeId", "ReleaseId", "ReleaseVersion", "Revision" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReleaseLifecycles_PublishedArtifacts_ScopeId_ReleaseId_ReleaseVersion",
                        columns: x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion },
                        principalSchema: "workflow_publication",
                        principalTable: "PublishedArtifacts",
                        principalColumns: new[] { "ScopeId", "ReleaseId", "ReleaseVersion" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DraftRevisions_ScopeId_ChangeId",
                schema: "workflow_publication",
                table: "DraftRevisions",
                columns: new[] { "ScopeId", "ChangeId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseLifecycles_ScopeId_ChangeId",
                schema: "workflow_publication",
                table: "ReleaseLifecycles",
                columns: new[] { "ScopeId", "ChangeId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseLifecycles_ScopeId_ReleaseId_ReleaseVersion_DraftRevision",
                schema: "workflow_publication",
                table: "ReleaseLifecycles",
                columns: new[] { "ScopeId", "ReleaseId", "ReleaseVersion", "DraftRevision" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReleaseLifecycles",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "DraftRevisions",
                schema: "workflow_publication");
        }
    }
}
