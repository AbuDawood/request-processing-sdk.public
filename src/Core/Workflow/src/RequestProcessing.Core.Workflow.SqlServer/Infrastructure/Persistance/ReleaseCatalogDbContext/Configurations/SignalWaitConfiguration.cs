using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps SignalWait to the private admission catalog.</summary>
internal sealed class SignalWaitConfiguration : IEntityTypeConfiguration<SignalWait>
{
    /// <summary>Applies scoped keys, ordinal comparisons and bounded storage.</summary>
    /// <param name="builder">Entity mapping for SignalWait.</param>
    public void Configure(EntityTypeBuilder<SignalWait> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.Reference).HasMaxLength(129);
        builder.Property(x => x.Specification).HasMaxLength(8192);
        builder.Property(x => x.EvidenceDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.Reference });
        builder.HasAlternateKey(x => new { x.ScopeId, x.RunId, x.Reference });
        builder.HasOne<SignalWork>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("SignalWaits", table => table.HasCheckConstraint("CK_SignalWait_Bounds",
            "DATALENGTH([Reference]) BETWEEN 2 AND 129 AND DATALENGTH([Specification]) BETWEEN 1 AND 8192 " +
            "AND [ParkingTicks] BETWEEN 1 AND 864000000000 AND DATALENGTH([EvidenceDigest]) = 64"));
    }
}
