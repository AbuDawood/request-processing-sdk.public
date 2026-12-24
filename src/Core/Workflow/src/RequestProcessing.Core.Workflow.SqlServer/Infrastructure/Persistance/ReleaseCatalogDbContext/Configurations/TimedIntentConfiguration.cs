using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps TimedIntent within the SQL Server publication catalog.</summary>
internal sealed class TimedIntentConfiguration : IEntityTypeConfiguration<TimedIntent>
{
    /// <summary>Applies scoped keys, ordinal comparisons and consistency checks.</summary>
    /// <param name="builder">Mapping for TimedIntent.</param>
    public void Configure(EntityTypeBuilder<TimedIntent> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Operation).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Slot).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.VisitId).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasOne<TimedRun>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasKey(x => new { x.ScopeId, x.RunId, x.Operation });
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.Ordinal });
        builder.ToTable("TimedIntents", table => table.HasCheckConstraint("CK_TimedIntent_Source",
            "DATALENGTH([Operation]) = 64 AND DATALENGTH([VisitId]) = 64 AND [Ordinal] >= 0 AND " +
            "[Activation] > 0 AND [Revision] >= 0 AND DATEPART(TZOFFSET,[CreatedUtc]) = 0"));
    }
}
