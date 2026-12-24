using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Limits a scoped dispatch to one authorization and one checkpoint confirmation.</summary>
internal sealed class StartDispatchFactConfiguration : IEntityTypeConfiguration<StartDispatchFact>
{
    /// <summary>Maps immutable dispatch facts and limits provider evidence to the confirmation stage.</summary>
    /// <param name="builder">Catalog mapping for one fact.</param>
    public void Configure(EntityTypeBuilder<StartDispatchFact> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.Stage).HasMaxLength(10).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Reference).HasMaxLength(32).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.State).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.VisitId).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.EvidenceDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.FactDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.RunId, x.Stage });
        builder.HasOne<StartDispatch>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.Reference, x.Stage }).IsUnique();
        builder.ToTable("StartDispatchFacts", table =>
        {
            table.HasCheckConstraint("CK_StartDispatchFact_Identity",
                "[Epoch] > 0 AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' AND DATEPART(TZOFFSET, [AtUtc]) = 0 " +
                "AND DATALENGTH([Reference]) = 32 AND DATALENGTH([FactDigest]) = 64");
            table.HasCheckConstraint("CK_StartDispatchFact_Stage",
                "([Stage] = 'authorized' AND [State] IS NULL AND [VisitId] IS NULL AND [EvidenceDigest] IS NULL) OR " +
                "([Stage] = 'confirmed' AND [State] IS NOT NULL AND [VisitId] IS NOT NULL " +
                "AND [EvidenceDigest] IS NOT NULL AND DATALENGTH([EvidenceDigest]) = 64)");
        });
    }
}
