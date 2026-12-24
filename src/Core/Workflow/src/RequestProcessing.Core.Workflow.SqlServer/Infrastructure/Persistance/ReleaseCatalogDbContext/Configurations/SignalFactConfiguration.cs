using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps SignalFact to the private admission catalog.</summary>
internal sealed class SignalFactConfiguration : IEntityTypeConfiguration<SignalFact>
{
    /// <summary>Applies scoped keys, ordinal comparisons and bounded storage.</summary>
    /// <param name="builder">Entity mapping for SignalFact.</param>
    public void Configure(EntityTypeBuilder<SignalFact> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.Stage).HasMaxLength(10).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Disposition).HasMaxLength(12).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.VisitId).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.State).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Checkpoint).HasMaxLength(4096);
        builder.Property(x => x.EvidenceDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.RunId, x.Ordinal, x.Stage });
        builder.HasOne<SignalInput>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId, x.Ordinal })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.VisitId }).IsUnique().HasFilter("[Stage] = 'reserved'");
        builder.ToTable("SignalFacts", table =>
        {
            table.HasCheckConstraint("CK_SignalFact_Evidence",
                "DATALENGTH([EvidenceDigest]) = 64 AND DATEPART(TZOFFSET, [AtUtc]) = 0");
            table.HasCheckConstraint("CK_SignalFact_Stage",
                "([Stage] = 'reserved' AND [Disposition] = 'reserved' AND [Checkpoint] IS NULL) OR " +
                "([Stage] = 'settled' AND [Disposition] IN ('expired','stale','unhandled') AND [Checkpoint] IS NULL) OR " +
                "([Stage] = 'settled' AND [Disposition] = 'applied' AND [Checkpoint] IS NOT NULL AND DATALENGTH([Checkpoint]) > 0)");
        });
    }
}
