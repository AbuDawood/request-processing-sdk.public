using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps the scoped first accepted source and linked graph and its integrity constraints.</summary>
internal sealed class PublishedArtifactConfiguration : IEntityTypeConfiguration<PublishedArtifact>
{
    /// <summary>Configures ordinal keys and database constraints for this table.</summary>
    /// <param name="builder">Entity mapping owned by the catalog context.</param>
    public void Configure(EntityTypeBuilder<PublishedArtifact> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.ReleaseId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.MachineId).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Digest).HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Format).HasMaxLength(4).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.SourceDigest).HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.HasKey(x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion });
        builder.HasOne<MachineRevision>().WithMany()
            .HasForeignKey(x => new { x.ScopeId, x.MachineId, x.MachineVersion }).OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("PublishedArtifacts", table =>
            table.HasCheckConstraint("CK_PublishedArtifact", "[ReleaseVersion] > 0 AND LEN([Digest]) = 64 AND LEN([SourceDigest]) = 64"));
    }
}
