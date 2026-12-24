using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps the scoped immutable transition and its audit evidence and its integrity constraints.</summary>
internal sealed class SelectionChangeConfiguration : IEntityTypeConfiguration<SelectionChange>
{
    /// <summary>Configures ordinal keys and database constraints for this table.</summary>
    /// <param name="builder">Entity mapping owned by the catalog context.</param>
    public void Configure(EntityTypeBuilder<SelectionChange> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.RouteId).HasMaxLength(242).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.PreviousId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.ReleaseId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.ConfigurationDigest).HasMaxLength(64).IsUnicode(false);
        builder.HasKey(x => new { x.ScopeId, x.RouteId, x.Generation });
        builder.HasIndex(x => new { x.ScopeId, x.RouteId, x.ChangeId }).IsUnique();
        builder.HasOne<RouteHead>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RouteId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PublishedArtifact>().WithMany()
            .HasForeignKey(x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PublishedArtifact>().WithMany()
            .HasForeignKey(x => new { x.ScopeId, x.PreviousId, x.PreviousVersion }).OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("SelectionChanges", table => table.HasCheckConstraint("CK_SelectionPrevious",
            "([Generation] = 1 AND [PreviousId] IS NULL AND [PreviousVersion] IS NULL) OR " +
            "([Generation] > 1 AND [PreviousId] IS NOT NULL AND [PreviousVersion] IS NOT NULL)"));
    }
}
