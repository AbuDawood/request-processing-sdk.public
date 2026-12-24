using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps TimedRun within the SQL Server publication catalog.</summary>
internal sealed class TimedRunConfiguration : IEntityTypeConfiguration<TimedRun>
{
    /// <summary>Applies scoped keys, ordinal comparisons and consistency checks.</summary>
    /// <param name="builder">Mapping for TimedRun.</param>
    public void Configure(EntityTypeBuilder<TimedRun> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.ConfigurationDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.SnapshotDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasKey(x => new { x.ScopeId, x.RunId });
        builder.HasOne<StartDispatch>().WithOne().HasForeignKey<TimedRun>(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PurposeAdmission>().WithMany()
            .HasForeignKey(x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation })
            .HasPrincipalKey(x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.GroupId, x.Generation, x.ConfigurationDigest, x.LeaseUntilUtc, x.RunId });
        builder.ToTable("TimedRuns", table =>
        {
            table.HasCheckConstraint("CK_TimedRun_Progress",
                "[SettledOrdinal] >= 0 AND [LastOrdinal] >= [SettledOrdinal] AND [Epoch] >= 0 AND " +
                "DATALENGTH([Snapshot]) > 0 AND DATALENGTH([SnapshotDigest]) = 64 AND DATALENGTH([ConfigurationDigest]) = 64");
            table.HasCheckConstraint("CK_TimedRun_Fence",
                "([ClaimId] IS NULL AND [LeaseUntilUtc] IS NULL) OR ([ClaimId] IS NOT NULL AND [Epoch] > 0 " +
                "AND [LastOrdinal] > [SettledOrdinal] AND [LeaseUntilUtc] IS NOT NULL AND DATEPART(TZOFFSET,[LeaseUntilUtc]) = 0)");
        });
    }
}
