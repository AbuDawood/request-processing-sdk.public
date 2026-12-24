using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class PublishWorkflowEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EventInboxes",
                schema: "workflow_publication",
                columns: table => new
                {
                    Source = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    SubscriptionId = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    EventId = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Sequence = table.Column<int>(type: "int", nullable: false),
                    Scope = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    SubscriptionDigest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Subject = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Stage = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Attempt = table.Column<int>(type: "int", nullable: false),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Reason = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    State = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: true, collation: "Latin1_General_100_BIN2"),
                    Digest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Body = table.Column<byte[]>(type: "varbinary(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventInboxes", x => new { x.Source, x.SubscriptionId, x.EventId, x.Sequence });
                    table.CheckConstraint("CK_EventInbox_Identity", "[Generation] > 0 AND [Revision] > 0 AND [Attempt] >= 0 AND DATEPART(TZOFFSET, [AtUtc]) = 0 AND DATALENGTH([Digest]) = 64 AND DATALENGTH([SubscriptionDigest]) = 64");
                    table.CheckConstraint("CK_EventInbox_Outcome", "(([Stage] = 'applied' AND [State] IS NOT NULL) OR ([Stage] <> 'applied' AND [State] IS NULL)) AND (([Stage] = 'redriven' AND [Reason] IS NOT NULL) OR ([Stage] <> 'redriven' AND [Reason] IS NULL))");
                    table.CheckConstraint("CK_EventInbox_Receipt", "([Stage] = 'received' AND [Sequence] = 1 AND [Attempt] = 0 AND [Body] IS NOT NULL AND DATALENGTH([Body]) BETWEEN 1 AND 65536) OR ([Sequence] > 1 AND [Body] IS NULL AND [Stage] IN ('conflict','contradiction','applied','obsolete','failed','quarantined','redriven'))");
                });

            migrationBuilder.CreateTable(
                name: "EventPublications",
                schema: "workflow_publication",
                columns: table => new
                {
                    Source = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    EventId = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Scope = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Tenant = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: true, collation: "Latin1_General_100_BIN2"),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    PlacementGeneration = table.Column<long>(type: "bigint", nullable: false),
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Type = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Body = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    Digest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventPublications", x => new { x.Source, x.EventId });
                    table.CheckConstraint("CK_EventPublication_Content", "DATALENGTH([Digest]) = 64 AND DATALENGTH([Body]) BETWEEN 1 AND 65536");
                    table.CheckConstraint("CK_EventPublication_Origin", "[PlacementGeneration] > 0 AND DATEPART(TZOFFSET, [AtUtc]) = 0");
                    table.ForeignKey(
                        name: "FK_EventPublications_AdmissionFacts_ScopeId_RunId",
                        columns: x => new { x.ScopeId, x.RunId },
                        principalSchema: "workflow_publication",
                        principalTable: "AdmissionFacts",
                        principalColumns: new[] { "ScopeId", "RunId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "EventSubscriptions",
                schema: "workflow_publication",
                columns: table => new
                {
                    Source = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    SubscriptionId = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    Scope = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Tenant = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: true, collation: "Latin1_General_100_BIN2"),
                    GroupId = table.Column<string>(type: "varchar(80)", unicode: false, maxLength: 80, nullable: false, collation: "Latin1_General_100_BIN2"),
                    PlacementGeneration = table.Column<long>(type: "bigint", nullable: false),
                    Destination = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Digest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    AtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventSubscriptions", x => new { x.Source, x.SubscriptionId, x.Generation });
                    table.CheckConstraint("CK_EventSubscription_Pin", "[PlacementGeneration] > 0 AND [Generation] > 0 AND DATALENGTH([Digest]) = 64 AND DATEPART(TZOFFSET, [AtUtc]) = 0");
                });

            migrationBuilder.CreateTable(
                name: "EventDeliveries",
                schema: "workflow_publication",
                columns: table => new
                {
                    DeliveryId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Source = table.Column<string>(type: "varchar(256)", unicode: false, maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    EventId = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    SubscriptionId = table.Column<string>(type: "varchar(128)", unicode: false, maxLength: 128, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    StagedUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventDeliveries", x => x.DeliveryId);
                    table.CheckConstraint("CK_EventDelivery_Handoff", "[DeliveryId] <> '00000000-0000-0000-0000-000000000000' AND ([StagedUtc] IS NULL OR DATEPART(TZOFFSET, [StagedUtc]) = 0)");
                    table.ForeignKey(
                        name: "FK_EventDeliveries_EventPublications_Source_EventId",
                        columns: x => new { x.Source, x.EventId },
                        principalSchema: "workflow_publication",
                        principalTable: "EventPublications",
                        principalColumns: new[] { "Source", "EventId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EventDeliveries_EventSubscriptions_Source_SubscriptionId_Generation",
                        columns: x => new { x.Source, x.SubscriptionId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "EventSubscriptions",
                        principalColumns: new[] { "Source", "SubscriptionId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EventDeliveries_Source_EventId_SubscriptionId",
                schema: "workflow_publication",
                table: "EventDeliveries",
                columns: new[] { "Source", "EventId", "SubscriptionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EventDeliveries_Source_SubscriptionId_Generation_StagedUtc",
                schema: "workflow_publication",
                table: "EventDeliveries",
                columns: new[] { "Source", "SubscriptionId", "Generation", "StagedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_EventInboxes_Source_SubscriptionId_Subject_Revision",
                schema: "workflow_publication",
                table: "EventInboxes",
                columns: new[] { "Source", "SubscriptionId", "Subject", "Revision" },
                unique: true,
                filter: "[Stage] = 'applied'");

            migrationBuilder.CreateIndex(
                name: "IX_EventPublications_ScopeId_RunId_Type",
                schema: "workflow_publication",
                table: "EventPublications",
                columns: new[] { "ScopeId", "RunId", "Type" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EventSubscriptions_Destination",
                schema: "workflow_publication",
                table: "EventSubscriptions",
                column: "Destination");

            migrationBuilder.CreateIndex(
                name: "IX_EventSubscriptions_ScopeId_Tenant_GroupId_PlacementGeneration",
                schema: "workflow_publication",
                table: "EventSubscriptions",
                columns: new[] { "ScopeId", "Tenant", "GroupId", "PlacementGeneration" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EventDeliveries",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "EventInboxes",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "EventPublications",
                schema: "workflow_publication");

            migrationBuilder.DropTable(
                name: "EventSubscriptions",
                schema: "workflow_publication");
        }
    }
}
