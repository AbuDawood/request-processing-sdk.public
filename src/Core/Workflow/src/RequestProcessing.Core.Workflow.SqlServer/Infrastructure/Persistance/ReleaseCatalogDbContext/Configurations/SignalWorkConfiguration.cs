using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps SignalWork to the private admission catalog.</summary>
internal sealed class SignalWorkConfiguration : IEntityTypeConfiguration<SignalWork>
{
    /// <summary>Applies scoped keys, ordinal comparisons and bounded storage.</summary>
    /// <param name="builder">Entity mapping for SignalWork.</param>
    public void Configure(EntityTypeBuilder<SignalWork> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.ConfigurationDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.RunId });
        builder.HasOne<StartDispatch>().WithOne().HasForeignKey<SignalWork>(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PurposeAdmission>().WithMany()
            .HasForeignKey(x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation })
            .HasPrincipalKey(x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.GroupId, x.Generation, x.ConfigurationDigest, x.WakeUtc, x.RunId })
            .HasFilter("[WakeUtc] IS NOT NULL");
        builder.ToTable("SignalWork", table =>
        {
            table.HasCheckConstraint("CK_SignalWork_Progress",
                "[SettledOrdinal] >= 0 AND [LastOrdinal] >= [SettledOrdinal] AND DATALENGTH([ConfigurationDigest]) = 64 AND " +
                "(([SettledOrdinal] = [LastOrdinal] AND [WakeUtc] IS NULL) OR " +
                "([SettledOrdinal] < [LastOrdinal] AND [WakeUtc] IS NOT NULL))");
            table.HasCheckConstraint("CK_SignalWork_Lease",
                "([Epoch] >= 0 AND [ClaimId] IS NULL AND [LeaseUntilUtc] IS NULL) OR " +
                "([Epoch] > 0 AND [ClaimId] IS NOT NULL AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' " +
                "AND [LeaseUntilUtc] IS NOT NULL AND [WakeUtc] IS NOT NULL AND [LeaseUntilUtc] = [WakeUtc])");
        });
    }
}
