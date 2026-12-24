using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Migrations
{
    /// <inheritdoc />
    public partial class BindRouteGeneration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConfigurationDigest",
                schema: "workflow_publication",
                table: "SelectionChanges",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RouteConfigurations",
                schema: "workflow_publication",
                columns: table => new
                {
                    ScopeId = table.Column<string>(type: "varchar(161)", unicode: false, maxLength: 161, nullable: false, collation: "Latin1_General_100_BIN2"),
                    RouteId = table.Column<string>(type: "varchar(242)", unicode: false, maxLength: 242, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    Evidence = table.Column<byte[]>(type: "varbinary(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RouteConfigurations", x => new { x.ScopeId, x.RouteId, x.Generation });
                    table.CheckConstraint("CK_RouteConfiguration_Size", "DATALENGTH([Evidence]) BETWEEN 1 AND 16384");
                    table.ForeignKey(
                        name: "FK_RouteConfigurations_SelectionChanges_ScopeId_RouteId_Generation",
                        columns: x => new { x.ScopeId, x.RouteId, x.Generation },
                        principalSchema: "workflow_publication",
                        principalTable: "SelectionChanges",
                        principalColumns: new[] { "ScopeId", "RouteId", "Generation" },
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RouteConfigurations",
                schema: "workflow_publication");

            migrationBuilder.DropColumn(
                name: "ConfigurationDigest",
                schema: "workflow_publication",
                table: "SelectionChanges");
        }
    }
}
