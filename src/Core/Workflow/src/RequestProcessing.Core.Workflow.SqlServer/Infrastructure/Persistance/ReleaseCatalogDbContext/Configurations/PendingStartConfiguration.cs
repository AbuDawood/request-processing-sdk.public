using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps PendingStarts in the private Workflow catalog.</summary>
internal sealed class PendingStartConfiguration : IEntityTypeConfiguration<PendingStart>
{
    /// <summary>Applies the scoped keys and storage constraints for PendingStarts.</summary>
    /// <param name="builder">Mapping owned by the release catalog context.</param>
    public void Configure(EntityTypeBuilder<PendingStart> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.RunId });
        builder.HasOne<PurposeAdmission>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation })
            .HasPrincipalKey(x => new { x.ScopeId, x.RunId, x.GroupId, x.Generation }).OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("PendingStarts");
    }
}
