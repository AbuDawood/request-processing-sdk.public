using System.Data;
using System.Data.Common;
using System.Transactions;
using Microsoft.Data.SqlClient;
using RequestProcessing.Core.Workflow.Placement;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Execution;

/// <summary>Fences the database-wide native poller and looks up committed identities on the same SQL session.</summary>
/// <param name="connection">Dedicated connection disposed by the caller after the native host stops.</param>
/// <param name="database">Expected private database of the installed deployment.</param>
/// <param name="placement">Optional physical execution assignment.</param>
internal sealed class SqlWorkflowStore(DbConnection connection, string database, PlacementStore? placement = null)
{
    /// <summary>Identifies the private store used in committed visit identities.</summary>
    internal string Database => database;

    /// <summary>Checks the runtime principal and acquires ownership before any native access.</summary>
    /// <param name="token">Cancels connection setup and acquisition.</param>
    /// <returns>The original settings to use for the host's native persistence registration.</returns>
    internal async Task<string> AcquireAsync(CancellationToken token)
    {
        if (Transaction.Current != null || connection.State != ConnectionState.Closed ||
            connection.GetType().FullName != "Microsoft.Data.SqlClient.SqlConnection" || connection.Database != database)
        {
            throw new ReleaseFailure("deployment-mismatch");
        }
        // Keep the original settings private. SqlClient removes the password from ConnectionString after opening.
        var settings = connection.ConnectionString;
        var builder = new DbConnectionStringBuilder { ConnectionString = settings };
        var options = builder.Keys.Cast<string>().ToDictionary(key => key.Replace(" ", ""),
            key => builder[key].ToString(), StringComparer.OrdinalIgnoreCase);
        if (!bool.TryParse(options.GetValueOrDefault("Pooling"), out var pooling) || pooling ||
            !bool.TryParse(options.GetValueOrDefault("Enlist"), out var enlist) || enlist ||
            options.GetValueOrDefault("ConnectRetryCount") != "0" ||
            options.TryGetValue("MultipleActiveResultSets", out var mars) && (!bool.TryParse(mars, out var enabled) || enabled))
        {
            throw new ReleaseFailure("deployment-mismatch");
        }

        if (placement != null)
        {
            // The same checked settings also configure the native persistence service.
            var route = new SqlConnectionStringBuilder(settings);
            if (route.FailoverPartner.Length != 0 || route.AttachDBFilename.Length != 0 ||
                route.ApplicationIntent != ApplicationIntent.ReadWrite || route.UserInstance ||
                route.PersistSecurityInfo || route.IntegratedSecurity)
            {
                throw new ReleaseFailure("placement-mismatch");
            }
            placement.Demand(connection.DataSource, database, route.UserID);
        }
        await connection.OpenAsync(token);
        using var check = connection.CreateCommand();
        check.CommandText = """
            SELECT DB_NAME(), ORIGINAL_LOGIN(), IS_SRVROLEMEMBER('sysadmin'), IS_MEMBER('db_owner'),
                   HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'),
                   (SELECT COUNT(*) FROM sys.tables
                    WHERE schema_id=SCHEMA_ID('wfc')
                      AND name IN ('Workflow','Subscription','Event','ExecutionPointer','ExtensionAttribute',
                                   'ScheduledCommand','ExecutionError')
                      AND HAS_PERMS_BY_NAME('wfc.' + name, 'OBJECT', 'SELECT')=1
                      AND HAS_PERMS_BY_NAME('wfc.' + name, 'OBJECT', 'INSERT')=1
                      AND HAS_PERMS_BY_NAME('wfc.' + name, 'OBJECT', 'UPDATE')=1
                      AND HAS_PERMS_BY_NAME('wfc.' + name, 'OBJECT', 'DELETE')=1)
            """;
        await using (var row = await check.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token) || row.GetString(0) != database ||
                row.GetString(1) != options.GetValueOrDefault("UserID") ||
                row.GetInt32(2) != 0 || row.GetInt32(3) != 0 || row.GetInt32(4) != 0 || row.GetInt32(5) != 7)
            {
                throw new ReleaseFailure("deployment-mismatch");
            }
        }

        using var claim = connection.CreateCommand();
        claim.CommandText = """
            DECLARE @status int;
            EXEC @status = sys.sp_getapplock @Resource=N'a6.native-host', @LockMode=N'Exclusive',
                @LockOwner=N'Session', @LockTimeout=0, @DbPrincipal=N'public';
            SELECT @status;
            """;
        if (await claim.ExecuteScalarAsync(token) is not (0 or 1))
        {
            throw new ReleaseFailure("provider-busy");
        }
        return settings;
    }

    /// <summary>Confirms the original session still owns the database-wide worker lock.</summary>
    /// <returns>Completion only while exclusive ownership is current.</returns>
    internal async Task VerifyAsync()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT APPLOCK_MODE(N'public', N'a6.native-host', N'Session')";
        if (await command.ExecuteScalarAsync() is not "Exclusive")
        {
            throw new ReleaseFailure("provider-unavailable");
        }
    }

    /// <summary>Preserves ambiguity instead of choosing a winner for duplicate native references.</summary>
    /// <param name="reference">Historical reference generated from admission and placement.</param>
    /// <returns>At most two private identifiers in the checked deployment.</returns>
    internal async Task<string[]> FindAsync(string reference)
    {
        await VerifyAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT TOP (2) InstanceId FROM wfc.Workflow WHERE [Reference]=@reference";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@reference";
        parameter.Value = reference;
        command.Parameters.Add(parameter);
        await using var rows = await command.ExecuteReaderAsync();
        var matches = new List<string>(2);
        while (await rows.ReadAsync())
        {
            matches.Add(rows.GetValue(0).ToString()!);
        }
        return matches.ToArray();
    }

    /// <summary>Restricts the existing bounded checkpoint read recovery to SQL Server deadlock victims.</summary>
    /// <param name="error">Provider exception from a snapshot read.</param>
    /// <returns>True only for SqlClient error number 1205.</returns>
    internal static bool IsDeadlock(Exception error) =>
        error.GetBaseException() is DbException sql && sql.GetType().FullName == "Microsoft.Data.SqlClient.SqlException" &&
        sql.GetType().GetProperty("Number")?.GetValue(sql) is 1205;
}
