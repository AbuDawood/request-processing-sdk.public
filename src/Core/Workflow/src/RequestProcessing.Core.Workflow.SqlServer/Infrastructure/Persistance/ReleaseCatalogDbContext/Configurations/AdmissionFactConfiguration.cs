using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps AdmissionFacts in the private Workflow catalog.</summary>
internal sealed class AdmissionFactConfiguration : IEntityTypeConfiguration<AdmissionFact>
{
    /// <summary>Applies the scoped keys and storage constraints for AdmissionFacts.</summary>
    /// <param name="builder">Mapping owned by the release catalog context.</param>
    public void Configure(EntityTypeBuilder<AdmissionFact> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.Actor).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Producer).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.CommandKey).HasMaxLength(129);
        builder.Property(x => x.EvidenceDigest).HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.RunId });
        builder.HasOne<PurposeAdmission>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .HasPrincipalKey(x => new { x.ScopeId, x.RunId }).OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("AdmissionFacts", table =>
        {
            table.HasCheckConstraint("CK_AdmissionFact_Revision", "[PermissionRevision] > 0 AND [RuleRevision] > 0 AND [GroupRevision] > 0 AND [MembershipRevision] > 0");
        });
    }
}
