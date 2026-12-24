using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps PurposeAdmissions in the private Workflow catalog.</summary>
internal sealed class PurposeAdmissionConfiguration : IEntityTypeConfiguration<PurposeAdmission>
{
    /// <summary>Applies the scoped keys and storage constraints for PurposeAdmissions.</summary>
    /// <param name="builder">Mapping owned by the release catalog context.</param>
    public void Configure(EntityTypeBuilder<PurposeAdmission> builder)
    {
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.CaseId).ValueGeneratedNever();
        builder.Property(x => x.Purpose).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.RouteId).HasMaxLength(242).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.ConfigurationDigest).HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.InputDigest).HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => x.RunId);
        builder.HasAlternateKey(x => new { x.ScopeId, x.RunId });
        builder.HasAlternateKey(x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation });
        builder.HasIndex(x => new { x.ScopeId, x.CaseId, x.Purpose }).IsUnique();
        builder.HasOne<CaseBinding>().WithMany().HasForeignKey(x => new { x.ScopeId, x.CaseId, x.GroupId, x.Generation })
            .HasPrincipalKey(x => new { x.ScopeId, x.CaseId, x.GroupId, x.Generation }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<RouteConfiguration>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RouteId, x.Activation })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("PurposeAdmissions", table =>
        {
            table.HasCheckConstraint("CK_PurposeAdmission_Revision", "[Activation] > 0");
            table.HasCheckConstraint("CK_PurposeAdmission_Input", "DATALENGTH([Input]) BETWEEN 1 AND 65536");
        });
    }
}
