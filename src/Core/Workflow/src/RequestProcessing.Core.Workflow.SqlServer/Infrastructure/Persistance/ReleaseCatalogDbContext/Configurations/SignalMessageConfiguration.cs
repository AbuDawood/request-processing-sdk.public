using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps SignalMessage to the private admission catalog.</summary>
internal sealed class SignalMessageConfiguration : IEntityTypeConfiguration<SignalMessage>
{
    /// <summary>Applies scoped keys, ordinal comparisons and bounded storage.</summary>
    /// <param name="builder">Entity mapping for SignalMessage.</param>
    public void Configure(EntityTypeBuilder<SignalMessage> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Producer).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.MessageId).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasKey(x => new { x.ScopeId, x.Producer, x.MessageId });
        builder.HasOne<SignalInput>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId, x.Ordinal })
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("SignalMessages");
    }
}
