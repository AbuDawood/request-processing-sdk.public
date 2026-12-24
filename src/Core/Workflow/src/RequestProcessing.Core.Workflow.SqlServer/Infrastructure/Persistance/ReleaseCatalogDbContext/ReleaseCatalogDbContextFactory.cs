using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext;

/// <summary>Builds the offline SQL Server model without discovering credentials or opening a database.</summary>
public sealed class ReleaseCatalogDbContextFactory : IDesignTimeDbContextFactory<ReleaseCatalogDbContext>
{
    /// <summary>Builds a connectionless design context for scaffold replay.</summary>
    /// <param name="args">Unused EF arguments. Credentials are never required.</param>
    /// <returns>The SQL Server catalog model.</returns>
    public ReleaseCatalogDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ReleaseCatalogDbContext>()
            .UseSqlServer(sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ReleaseCatalogDbContext.Schema));
        return new(options.Options);
    }
}
