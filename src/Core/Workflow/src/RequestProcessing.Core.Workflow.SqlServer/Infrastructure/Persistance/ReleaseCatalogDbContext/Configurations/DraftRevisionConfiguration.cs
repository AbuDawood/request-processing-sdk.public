using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps the scoped DraftRevision record and enforces its immutable identity.</summary>
internal sealed class DraftRevisionConfiguration : IEntityTypeConfiguration<DraftRevision>
{
    /// <summary>Configures ordinal identity, command replay and database constraints.</summary>
    /// <param name="builder">Mapping in the Workflow catalog.</param>
    public void Configure(EntityTypeBuilder<DraftRevision> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.ReleaseId).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Format).HasMaxLength(4).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.SourceDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Actor).HasMaxLength(128);
        builder.Property(x => x.Reason).HasMaxLength(512);
        builder.HasIndex(x => new { x.ScopeId, x.ChangeId }).IsUnique();
        builder.HasKey(x => new { x.ScopeId, x.ReleaseId, x.ReleaseVersion, x.Revision });
        builder.ToTable("DraftRevisions", table => table.HasCheckConstraint("CK_DraftRevision",
            "[Revision] > 0 AND [ReleaseVersion] > 0 AND [Format] IN ('json','yaml') AND " +
            "DATALENGTH([SourceDigest]) = 64 AND DATEPART(TZOFFSET,[AtUtc]) = 0"));
    }
}
