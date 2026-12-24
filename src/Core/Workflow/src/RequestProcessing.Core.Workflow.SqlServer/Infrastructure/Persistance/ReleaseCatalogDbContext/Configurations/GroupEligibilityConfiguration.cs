using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps GroupEligibilities in the private Workflow catalog.</summary>
internal sealed class GroupEligibilityConfiguration : IEntityTypeConfiguration<GroupEligibility>
{
    /// <summary>Applies the scoped keys and storage constraints for GroupEligibilities.</summary>
    /// <param name="builder">Mapping owned by the release catalog context.</param>
    public void Configure(EntityTypeBuilder<GroupEligibility> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Tenant).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Workload).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.ConfigurationDigest).HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.GroupId, x.Generation, x.Tenant, x.Workload, x.ConfigurationDigest });
        builder.HasOne<GroupGeneration>().WithMany().HasForeignKey(x => new { x.ScopeId, x.GroupId, x.Generation })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("GroupEligibilities", table =>
        {
            table.HasCheckConstraint("CK_GroupEligibility_Revision", "[Revision] > 0");
        });
    }
}
