using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps the scoped ReleaseLifecycle record and enforces its immutable identity.</summary>
internal sealed class ReleaseLifecycleConfiguration : IEntityTypeConfiguration<ReleaseLifecycle>
{
    /// <summary>Configures ordinal identity, command replay and database constraints.</summary>
    /// <param name="builder">Mapping in the Workflow catalog.</param>
    public void Configure(EntityTypeBuilder<ReleaseLifecycle> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.ReleaseId).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Stage).HasMaxLength(12).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.PlanDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.ReviewDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.CoverageDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Actor).HasMaxLength(128);
        builder.Property(x => x.Reason).HasMaxLength(512);
        builder.HasIndex(x => new { x.ScopeId, x.ChangeId }).IsUnique();
        builder.HasKey(x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion, x.Stage });
        builder.HasOne<PublishedArtifact>().WithMany()
            .HasForeignKey(x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<DraftRevision>().WithMany()
            .HasForeignKey(x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion, x.DraftRevision })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("ReleaseLifecycles", table => table.HasCheckConstraint("CK_ReleaseLifecycle",
            "DATALENGTH([PlanDigest]) = 64 AND DATEPART(TZOFFSET,[AtUtc]) = 0 AND (" +
            "([Stage] = 'Published' AND [DraftRevision] IS NOT NULL AND [ReviewDigest] IS NOT NULL AND " +
            "DATALENGTH([ReviewDigest]) = 64 AND [CoverageDigest] IS NULL) OR " +
            "([Stage] = 'Retired' AND [DraftRevision] IS NULL AND [ReviewDigest] IS NULL AND [CoverageDigest] IS NULL) OR " +
            "([Stage] = 'Archived' AND [DraftRevision] IS NULL AND [ReviewDigest] IS NULL AND " +
            "[CoverageDigest] IS NOT NULL AND DATALENGTH([CoverageDigest]) = 64))"));
    }
}
