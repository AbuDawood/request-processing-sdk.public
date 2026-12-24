using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Maps CommandReceipts in the private Workflow catalog.</summary>
internal sealed class CommandReceiptConfiguration : IEntityTypeConfiguration<CommandReceipt>
{
    /// <summary>Applies the scoped keys and storage constraints for CommandReceipts.</summary>
    /// <param name="builder">Mapping owned by the release catalog context.</param>
    public void Configure(EntityTypeBuilder<CommandReceipt> builder)
    {
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.Producer).HasMaxLength(80).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        builder.Property(x => x.CommandKey).HasMaxLength(129);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasKey(x => new { x.ScopeId, x.Producer, x.CommandKey });
        builder.HasOne<PurposeAdmission>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .HasPrincipalKey(x => new { x.ScopeId, x.RunId }).OnDelete(DeleteBehavior.Restrict);
        builder.ToTable("CommandReceipts");
    }
}
