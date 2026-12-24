using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps the scoped immutable graph revision and its integrity constraints.</summary>
internal sealed class MachineRevisionConfiguration : IEntityTypeConfiguration<MachineRevision>
{
    /// <summary>Configures ordinal keys and database constraints for this table.</summary>
    /// <param name="builder">Entity mapping owned by the catalog context.</param>
    public void Configure(EntityTypeBuilder<MachineRevision> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.MachineId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Digest).HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.MachineId, x.MachineVersion });
        builder.ToTable("MachineRevisions", table =>
            table.HasCheckConstraint("CK_MachineRevision", "[MachineVersion] > 0 AND LEN([Digest]) = 64"));
    }
}
