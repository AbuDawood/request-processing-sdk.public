using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps TimedInput within the SQL Server publication catalog.</summary>
internal sealed class TimedInputConfiguration : IEntityTypeConfiguration<TimedInput>
{
    /// <summary>Applies scoped keys, ordinal comparisons and consistency checks.</summary>
    /// <param name="builder">Mapping for TimedInput.</param>
    public void Configure(EntityTypeBuilder<TimedInput> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.InputKey).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.InputDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Disposition).HasMaxLength(48).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasOne<TimedRun>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasKey(x => new { x.ScopeId, x.RunId, x.Ordinal });
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.InputKey }).IsUnique();
        builder.ToTable("TimedInputs", table => table.HasCheckConstraint("CK_TimedInput_Receipt",
            "[Ordinal] > 0 AND DATALENGTH([InputKey]) = 64 AND DATALENGTH([InputDigest]) = 64 AND " +
            "DATALENGTH([Body]) BETWEEN 1 AND 65536 AND DATEPART(TZOFFSET,[AcceptedUtc]) = 0 AND " +
            "(([Disposition] IS NULL AND [Evidence] IS NULL) OR ([Disposition] IS NOT NULL AND [Evidence] IS NOT NULL))"));
    }
}
