using Microsoft.EntityFrameworkCore;
using RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Owns release publication, selection and durable case admission in the private catalog schema.</summary>
/// <param name="options">Explicit SQL connection or offline design options.</param>
public sealed class ReleaseCatalogDbContext(DbContextOptions<ReleaseCatalogDbContext> options) : DbContext(options)
{
    /// <summary>Identifies the private schema, including its EF history.</summary>
    public const string Schema = "workflow_publication";

    /// <summary>Applies the scoped mappings in the publication schema.</summary>
    /// <param name="modelBuilder">EF model under construction.</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfiguration(new MachineRevisionConfiguration());
        modelBuilder.ApplyConfiguration(new PublishedArtifactConfiguration());
        modelBuilder.ApplyConfiguration(new RouteHeadConfiguration());
        modelBuilder.ApplyConfiguration(new SelectionChangeConfiguration());
        modelBuilder.ApplyConfiguration(new RouteConfigurationMapping());
        modelBuilder.ApplyConfiguration(new AdmissionAuthorityConfiguration());
        modelBuilder.ApplyConfiguration(new GroupGenerationConfiguration());
        modelBuilder.ApplyConfiguration(new PlacementMappingConfiguration());
        modelBuilder.ApplyConfiguration(new GroupEligibilityConfiguration());
        modelBuilder.ApplyConfiguration(new CaseBindingConfiguration());
        modelBuilder.ApplyConfiguration(new PurposeAdmissionConfiguration());
        modelBuilder.ApplyConfiguration(new CommandReceiptConfiguration());
        modelBuilder.ApplyConfiguration(new AdmissionFactConfiguration());
        modelBuilder.ApplyConfiguration(new PendingStartConfiguration());
        modelBuilder.ApplyConfiguration(new StartDispatchConfiguration());
        modelBuilder.ApplyConfiguration(new StartDispatchFactConfiguration());
        modelBuilder.ApplyConfiguration(new SignalWorkConfiguration());
        modelBuilder.ApplyConfiguration(new SignalWaitConfiguration());
        modelBuilder.ApplyConfiguration(new SignalInputConfiguration());
        modelBuilder.ApplyConfiguration(new SignalMessageConfiguration());
        modelBuilder.ApplyConfiguration(new SignalFactConfiguration());
        modelBuilder.ApplyConfiguration(new EntryWorkConfiguration());
        modelBuilder.ApplyConfiguration(new EntryFactConfiguration());
        modelBuilder.ApplyConfiguration(new EntryAttemptFactConfiguration());
        modelBuilder.ApplyConfiguration(new EventPublicationConfiguration());
        modelBuilder.ApplyConfiguration(new EventSubscriptionConfiguration());
        modelBuilder.ApplyConfiguration(new EventDeliveryConfiguration());
        modelBuilder.ApplyConfiguration(new EventInboxConfiguration());
        modelBuilder.ApplyConfiguration(new TimedRunConfiguration());
        modelBuilder.ApplyConfiguration(new TimedWaitConfiguration());
        modelBuilder.ApplyConfiguration(new TimedInputConfiguration());
        modelBuilder.ApplyConfiguration(new TimedIntentConfiguration());
        modelBuilder.ApplyConfiguration(new DraftRevisionConfiguration());
        modelBuilder.ApplyConfiguration(new ReleaseLifecycleConfiguration());
        modelBuilder.ApplyConfiguration(new RunControlConfiguration());
        modelBuilder.ApplyConfiguration(new ControlAuditConfiguration());
    }
}
