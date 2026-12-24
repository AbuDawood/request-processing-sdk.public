using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps GroupGenerations in the private Workflow catalog.</summary>
internal sealed class GroupGenerationConfiguration : IEntityTypeConfiguration<GroupGeneration>
{
    /// <summary>Applies the scoped keys and storage constraints for GroupGenerations.</summary>
    /// <param name="builder">Mapping owned by the release catalog context.</param>
    public void Configure(EntityTypeBuilder<GroupGeneration> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.State).HasMaxLength(16).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.GroupId, x.Generation });
        builder.ToTable("GroupGenerations", table =>
        {
            table.HasCheckConstraint("CK_GroupGeneration_Revision", "[Generation] > 0 AND [Revision] > 0");
            table.HasCheckConstraint("CK_GroupGeneration_State", "[State] IN ('Active','Draining','Offline')");
        });
    }
}
