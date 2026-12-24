using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps one optional immutable configuration per selection change.</summary>
internal sealed class RouteConfigurationMapping : IEntityTypeConfiguration<RouteConfiguration>
{
    /// <summary>Restricts evidence to an existing scoped transition with the same generation.</summary>
    /// <param name="builder">Catalog configuration mapping.</param>
    public void Configure(EntityTypeBuilder<RouteConfiguration> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.RouteId).HasMaxLength(242).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.RouteId, x.Generation });
        builder.HasOne<SelectionChange>().WithOne()
            .HasForeignKey<RouteConfiguration>(x => new { x.ScopeId, x.RouteId, x.Generation })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("RouteConfigurations", table => table.HasCheckConstraint("CK_RouteConfiguration_Size",
            "DATALENGTH([Evidence]) BETWEEN 1 AND 16384"));
    }
}
