using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps restricted operational decisions in the release catalog.</summary>
internal sealed class ControlAuditConfiguration : IEntityTypeConfiguration<ControlAudit>
{
    /// <summary>Constrains identity, ordering and scoped access paths.</summary>
    /// <param name="builder">Catalog model for ControlAudit.</param>
    public void Configure(EntityTypeBuilder<ControlAudit> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Stage).HasMaxLength(20).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Actor).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Action).HasMaxLength(24).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Reason).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Phase).HasMaxLength(16).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Disposition).HasMaxLength(24).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Intent).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Configuration).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Correlation).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.PriorStage).HasMaxLength(20).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.OperationDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Evidence).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasKey(x => x.Id);
        builder.HasIndex(x => new { x.ScopeId, x.CommandId }).IsUnique().HasFilter("[Phase] = 'request'");
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.CommandId, x.Id });
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.Id });
        builder.ToTable("ControlAudit", table =>
        {
            table.HasCheckConstraint("CK_ControlAudit_Observation",
                "[Phase] IN ('request','confirmation','outcome','rejected') AND DATEPART(TZOFFSET, [AtUtc]) = 0 AND " +
                "DATALENGTH([Intent]) = 64 AND DATALENGTH([Configuration]) = 64 AND [Revision] >= 0 AND [Generation] >= 0");
        });
    }
}
