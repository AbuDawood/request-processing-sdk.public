using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps CaseBindings in the private Workflow catalog.</summary>
internal sealed class CaseBindingConfiguration : IEntityTypeConfiguration<CaseBinding>
{
    /// <summary>Applies the scoped keys and storage constraints for CaseBindings.</summary>
    /// <param name="builder">Mapping owned by the release catalog context.</param>
    public void Configure(EntityTypeBuilder<CaseBinding> builder)
    {
        builder.Property(x => x.CaseId).ValueGeneratedNever();
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Owner).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.SubjectNamespace).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Subject).HasMaxLength(129);
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => x.CaseId);
        builder.HasAlternateKey(x => new { x.ScopeId, x.CaseId, x.GroupId, x.Generation });
        builder.HasIndex(x => new { x.ScopeId, x.Owner, x.SubjectNamespace, x.Subject }).IsUnique();
        builder.HasOne<GroupGeneration>().WithMany().HasForeignKey(x => new { x.ScopeId, x.GroupId, x.Generation })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("CaseBindings", table =>
        {
            table.HasCheckConstraint("CK_CaseBinding_Revision", "[PolicyRevision] > 0");
        });
    }
}
