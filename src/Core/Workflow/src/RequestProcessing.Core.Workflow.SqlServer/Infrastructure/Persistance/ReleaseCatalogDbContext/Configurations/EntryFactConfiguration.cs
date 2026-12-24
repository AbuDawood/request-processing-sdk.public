using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps EntryFact within the original admission and signal catalog.</summary>
internal sealed class EntryFactConfiguration : IEntityTypeConfiguration<EntryFact>
{
    /// <summary>Constrains scoped identity, ordering and bounded evidence.</summary>
    /// <param name="builder">Entity mapping owned by the catalog.</param>
    public void Configure(EntityTypeBuilder<EntryFact> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.Stage).HasMaxLength(10).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.FactDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.RunId, x.Epoch, x.Stage, x.Sequence });
        builder.HasOne<EntryWork>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.RunId }).IsUnique().HasFilter("[Stage] = 'authorized'");
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.Sequence }).IsUnique().HasFilter("[Stage] = 'probe'");
        builder.ToTable("EntryFacts", table =>
        {
            table.HasCheckConstraint("CK_EntryFact_Identity",
                "[Epoch] > 0 AND [ClaimId] <> '00000000-0000-0000-0000-000000000000' AND " +
                "DATEPART(TZOFFSET, [AtUtc]) = 0 AND DATALENGTH([FactDigest]) = 64");
            table.HasCheckConstraint("CK_EntryFact_Stage",
                "([Stage] IN ('claimed','authorized') AND [Sequence] = 0) OR ([Stage] = 'probe' AND [Sequence] > 0)");
        });
    }
}
