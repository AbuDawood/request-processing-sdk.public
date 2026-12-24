using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps EntryWork within the original admission and signal catalog.</summary>
internal sealed class EntryWorkConfiguration : IEntityTypeConfiguration<EntryWork>
{
    /// <summary>Constrains scoped identity, ordering and bounded evidence.</summary>
    /// <param name="builder">Entity mapping owned by the catalog.</param>
    public void Configure(EntityTypeBuilder<EntryWork> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.StartStage).HasMaxLength(10).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Reference).HasMaxLength(129);
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.ConfigurationDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Operation).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.OwnerKey).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Input).HasMaxLength(65536);
        builder.Property(x => x.InputDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.BindingDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.EvidenceDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.RunId });
        builder.HasOne<StartDispatchFact>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId, x.StartStage })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<SignalWait>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId, x.Reference })
            .HasPrincipalKey(x => new { x.ScopeId, x.RunId, x.Reference }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.Operation }).IsUnique();
        builder.HasIndex(x => new { x.ScopeId, x.OwnerKey }).IsUnique();
        builder.HasIndex(x => new { x.ScopeId, x.GroupId, x.Generation, x.ConfigurationDigest, x.WakeUtc, x.RunId })
            .HasFilter("[WakeUtc] IS NOT NULL");
        builder.ToTable("EntryWork", table =>
        {
            table.HasCheckConstraint("CK_EntryWork_Origin",
                "[StartStage] = 'confirmed' AND [Generation] > 0 AND DATEPART(TZOFFSET, [RegisteredUtc]) = 0 AND " +
                "DATALENGTH([Input]) BETWEEN 1 AND 65536 AND DATALENGTH([Operation]) = 64 AND DATALENGTH([OwnerKey]) = 64 AND " +
                "DATALENGTH([ConfigurationDigest]) = 64 AND DATALENGTH([InputDigest]) = 64 AND " +
                "DATALENGTH([BindingDigest]) = 64 AND DATALENGTH([EvidenceDigest]) = 64");
            table.HasCheckConstraint("CK_EntryWork_Lease",
                "([Epoch] >= 0 AND [ClaimId] IS NULL AND [LeaseUntilUtc] IS NULL) OR " +
                "([Epoch] > 0 AND [ClaimId] IS NOT NULL AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' " +
                "AND [LeaseUntilUtc] IS NOT NULL AND [WakeUtc] IS NOT NULL AND [WakeUtc] = [LeaseUntilUtc])");
        });
    }
}
