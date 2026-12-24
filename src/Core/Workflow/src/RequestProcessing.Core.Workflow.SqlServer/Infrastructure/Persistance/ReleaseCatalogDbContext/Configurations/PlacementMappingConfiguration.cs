using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps PlacementMappings in the private Workflow catalog.</summary>
internal sealed class PlacementMappingConfiguration : IEntityTypeConfiguration<PlacementMapping>
{
    /// <summary>Applies the scoped keys and storage constraints for PlacementMappings.</summary>
    /// <param name="builder">Mapping owned by the release catalog context.</param>
    public void Configure(EntityTypeBuilder<PlacementMapping> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.DefinitionId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Tenant).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Workload).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.DefinitionId, x.Tenant, x.Workload, x.GroupId, x.Generation });
        builder.HasOne<GroupGeneration>().WithMany().HasForeignKey(x => new { x.ScopeId, x.GroupId, x.Generation })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("PlacementMappings", table =>
        {
            table.HasCheckConstraint("CK_PlacementMapping_Revision", "[PolicyRevision] > 0");
        });
    }
}
