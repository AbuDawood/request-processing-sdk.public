using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Constrains the identities and retained evidence in EventPublications.</summary>
internal sealed class EventPublicationConfiguration : IEntityTypeConfiguration<EventPublication>
{
    /// <summary>Applies the catalog keys and validation for EventPublications.</summary>
    /// <param name="builder">Mapping owned by the catalog context.</param>
    public void Configure(EntityTypeBuilder<EventPublication> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.Source).HasMaxLength(256).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.EventId).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Scope).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Tenant).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Type).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Digest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.HasKey(x => new { x.Source, x.EventId });
        builder.HasOne<AdmissionFact>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.Type }).IsUnique();
        builder.ToTable("EventPublications", table =>
        {
            table.HasCheckConstraint("CK_EventPublication_Origin",
                "[PlacementGeneration] > 0 AND DATEPART(TZOFFSET, [AtUtc]) = 0");
            table.HasCheckConstraint("CK_EventPublication_Content",
                "DATALENGTH([Digest]) = 64 AND DATALENGTH([Body]) BETWEEN 1 AND 65536");
        });
    }
}
