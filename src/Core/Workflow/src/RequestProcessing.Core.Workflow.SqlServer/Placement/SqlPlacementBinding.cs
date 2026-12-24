using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.SqlServer.Placement;

/// <summary>Checks an installation against the private catalog registration before a connection is opened.</summary>
internal static class SqlPlacementBinding
{
    /// <summary>Forbids overriding an already scoped role or replacing the backing connection.</summary>
    internal static void Check(PlacementBinding selected, PlacementBinding? current, string server, string database, string login)
    {
        if (current != null && (current.Installation != selected.Installation || current.IsExecution != selected.IsExecution))
        {
            throw new ReleaseFailure("placement-mismatch");
        }
        selected.Installation.Catalog.Demand(server, database, login);
    }
}
