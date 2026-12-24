using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps the scoped current route selection and its integrity constraints.</summary>
internal sealed class RouteHeadConfiguration : IEntityTypeConfiguration<RouteHead>
{
    /// <summary>Configures ordinal keys and database constraints for this table.</summary>
    /// <param name="builder">Entity mapping owned by the catalog context.</param>
    public void Configure(EntityTypeBuilder<RouteHead> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.RouteId).HasMaxLength(242).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.ReleaseId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.RouteId });
        builder.Property(x => x.Generation).IsConcurrencyToken();
        builder.Property(x => x.ReleaseId).IsConcurrencyToken();
        builder.Property(x => x.ReleaseVersion).IsConcurrencyToken();
        builder.HasOne<PublishedArtifact>().WithMany()
            .HasForeignKey(x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion }).OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("RouteHeads", table => table.HasCheckConstraint("CK_HeadGeneration", "[Generation] > 0"));
    }
}
