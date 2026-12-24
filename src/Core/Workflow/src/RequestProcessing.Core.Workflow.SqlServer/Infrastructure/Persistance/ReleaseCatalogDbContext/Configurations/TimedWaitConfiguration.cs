using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps TimedWait within the SQL Server publication catalog.</summary>
internal sealed class TimedWaitConfiguration : IEntityTypeConfiguration<TimedWait>
{
    /// <summary>Applies scoped keys, ordinal comparisons and consistency checks.</summary>
    /// <param name="builder">Mapping for TimedWait.</param>
    public void Configure(EntityTypeBuilder<TimedWait> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.VisitId).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Name).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RuleDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasOne<TimedRun>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasKey(x => new { x.ScopeId, x.RunId, x.VisitId, x.Name });
        builder.HasIndex(x => new { x.ScopeId, x.DueUtc, x.Name, x.RunId })
            .HasFilter("[RetiredUtc] IS NULL AND [EnqueuedOrdinal] IS NULL");
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.EnqueuedOrdinal }).IsUnique()
            .HasFilter("[EnqueuedOrdinal] IS NOT NULL");
        builder.ToTable("TimedWaits", table => table.HasCheckConstraint("CK_TimedWait_Clock",
            "DATALENGTH([VisitId]) = 64 AND DATALENGTH([RuleDigest]) = 64 AND [DueUtc] > [AnchorUtc] AND " +
            "DATEPART(TZOFFSET,[AnchorUtc]) = 0 AND DATEPART(TZOFFSET,[DueUtc]) = 0 AND " +
            "([EnqueuedOrdinal] IS NULL OR [EnqueuedOrdinal] > 0)"));
    }
}
