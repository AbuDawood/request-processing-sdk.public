using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps the run admission gate in the release catalog.</summary>
internal sealed class RunControlConfiguration : IEntityTypeConfiguration<RunControl>
{
    /// <summary>Constrains identity, ordering and scoped access paths.</summary>
    /// <param name="builder">Catalog model for RunControl.</param>
    public void Configure(EntityTypeBuilder<RunControl> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Stage).HasMaxLength(20).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasKey(x => new { x.ScopeId, x.RunId });
        builder.HasOne<StartDispatch>().WithOne().HasForeignKey<RunControl>(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("RunControls", table =>
        {
            table.HasCheckConstraint("CK_RunControl_Progress",
                "[Revision] >= 0 AND [Generation] >= 0 AND [ThroughOrdinal] >= 0 AND DATEPART(TZOFFSET, [ChangedUtc]) = 0 AND " +
                "([Stage] = 'draining' OR [ThroughOrdinal] = 0) AND " +
                "(([Stage] = 'enabled' AND [HoldId] IS NULL) OR " +
                "([Stage] IN ('pauseRequested','paused','resumeRequested','draining') AND [HoldId] IS NOT NULL AND [Generation] > 0))");
        });
    }
}
