using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps SignalInput to the private admission catalog.</summary>
internal sealed class SignalInputConfiguration : IEntityTypeConfiguration<SignalInput>
{
    /// <summary>Applies scoped keys, ordinal comparisons and bounded storage.</summary>
    /// <param name="builder">Entity mapping for SignalInput.</param>
    public void Configure(EntityTypeBuilder<SignalInput> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.Reference).HasMaxLength(129);
        builder.Property(x => x.Producer).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.MessageId).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Actor).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Operation).HasMaxLength(129);
        builder.Property(x => x.Result).HasMaxLength(65536);
        builder.Property(x => x.InputDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Disposition).HasMaxLength(12).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.EvidenceDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.RunId, x.Ordinal });
        builder.HasOne<SignalWait>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId, x.Reference })
            .HasPrincipalKey(x => new { x.ScopeId, x.RunId, x.Reference }).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.Operation }).IsUnique();
        builder.ToTable("SignalInputs", table =>
        {
            table.HasCheckConstraint("CK_SignalInput_Bounds",
                "[Ordinal] > 0 AND [PermissionRevision] > 0 AND DATALENGTH([Operation]) BETWEEN 2 AND 129 " +
                "AND DATALENGTH([Result]) BETWEEN 1 AND 65536 AND DATALENGTH([InputDigest]) = 64 AND DATALENGTH([EvidenceDigest]) = 64");
            table.HasCheckConstraint("CK_SignalInput_Receipt",
                "DATEPART(TZOFFSET, [AcceptedUtc]) = 0 AND (([Disposition] = 'received' AND [ExpiresUtc] IS NULL) " +
                "OR ([Disposition] = 'parked' AND [ExpiresUtc] IS NOT NULL AND [ExpiresUtc] > [AcceptedUtc]))");
        });
    }
}
