using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Restricts each dispatch to an existing pending intent and a consistent lease.</summary>
internal sealed class StartDispatchConfiguration : IEntityTypeConfiguration<StartDispatch>
{
    /// <summary>Maps the retained start context and database-clock lease.</summary>
    /// <param name="builder">Catalog mapping for one scoped dispatch.</param>
    public void Configure(EntityTypeBuilder<StartDispatch> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.Correlation).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Cause).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Tenant).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Workload).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.EvidenceDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.RunId });
        builder.HasOne<PendingStart>().WithOne().HasForeignKey<StartDispatch>(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.Occurrence }).IsUnique();
        builder.ToTable("StartDispatches", table =>
        {
            table.HasCheckConstraint("CK_StartDispatch_Context",
                "[Occurrence] <> '00000000-0000-0000-0000-000000000000' AND DATALENGTH([Correlation]) > 0 AND DATALENGTH([EvidenceDigest]) = 64");
            table.HasCheckConstraint("CK_StartDispatch_Lease",
                "([Epoch] >= 0 AND [ClaimId] IS NULL AND [LeaseUntilUtc] IS NULL) OR " +
                "([Epoch] > 0 AND [ClaimId] IS NOT NULL AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' " +
                "AND [LeaseUntilUtc] IS NOT NULL AND DATEPART(TZOFFSET, [LeaseUntilUtc]) = 0)");
        });
    }
}
