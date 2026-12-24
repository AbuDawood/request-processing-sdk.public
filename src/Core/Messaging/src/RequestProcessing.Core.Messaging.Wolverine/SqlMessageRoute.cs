using System.Data;
using Microsoft.Data.SqlClient;

namespace RequestProcessing.Core.Messaging.Wolverine;

/// <summary>Binds a single transaction owner and a transport destination to their SQL envelope stores.</summary>
public sealed class SqlMessageRoute
{
    /// <summary>Derives distinct SQL resource names from one bounded deployment identifier.</summary>
    /// <param name="scope">A lowercase ASCII letter and 1–30 lowercase letters or digits, unique per deployment.</param>
    /// <param name="unit">Installed dotted logical sender name independent of SQL credentials.</param>
    public SqlMessageRoute(string scope, string unit)
    {
        if (scope is not { Length: >= 2 and <= 31 } || !char.IsAsciiLetterLower(scope[0]) ||
            !scope.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)) ||
            scope.Length == 31 && scope.StartsWith("rmq", StringComparison.Ordinal) && scope[3..].All(char.IsAsciiHexDigitLower))
        {
            throw new ArgumentException("Invalid SQL messaging scope.", nameof(scope));
        }
        Unit = CheckUnit(unit);
        Scope = scope;
    }

    /// <summary>Binds SQL envelope storage to the selected broker, destination and transaction owner.</summary>
    /// <param name="unit">Installed logical sender independent of transport credentials.</param>
    /// <param name="rabbit">One independently approved, preinstalled RabbitMQ route.</param>
    public SqlMessageRoute(string unit, RabbitMessageRoute rabbit)
    {
        ArgumentNullException.ThrowIfNull(rabbit);
        Unit = CheckUnit(unit);
        Scope = rabbit.Scope(Unit);
        Rabbit = rabbit;
    }

    /// <summary>Whether the committed SQL envelopes travel through RabbitMQ.</summary>
    public bool IsRabbit => Rabbit != null;

    /// <summary>The approved broker settings, absent for SQL queues.</summary>
    internal RabbitMessageRoute? Rabbit
    {
        get;
    }

    private static string CheckUnit(string unit)
    {
        if (unit is not { Length: >= 3 and <= 128 } || !unit.Contains('.') ||
            unit.Split('.').Any(part => part.Length == 0 || !char.IsAsciiLetterLower(part[0]) ||
                !part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')))
        {
            throw new ArgumentException("Invalid logical sender unit.", nameof(unit));
        }
        return unit;
    }

    /// <summary>Identifies this deployment in its SQL database.</summary>
    public string Scope
    {
        get;
    }

    /// <summary>Identifies the configured transaction owner.</summary>
    public string Unit
    {
        get;
    }

    /// <summary>Isolates the sender's committed outbox and relay state.</summary>
    public string ProducerSchema => Scope + "_send";

    /// <summary>Isolates the listener's durable inbox and recovery state.</summary>
    public string ConsumerSchema => Scope + "_receive";

    /// <summary>Names the SQL transport schema. RabbitMQ routes do not provision this schema.</summary>
    public string QueueSchema => Scope + "_queues";

    /// <summary>Identifies the single permitted transport queue.</summary>
    public string QueueName => Rabbit?.QueueName ?? Scope + "_triggers";

    /// <summary>Identifies the external destination without any caller-supplied route.</summary>
    internal Uri Destination => new((IsRabbit ? "rabbitmq://queue/" : "sqlserver://") + QueueName);

    /// <summary>Checks host settings and disables automatic ambient enlistment and session replacement.</summary>
    /// <param name="connection">Host-owned SQL Server credential settings.</param>
    /// <returns>Settings for a single database and explicit transactions only.</returns>
    internal static SqlConnectionStringBuilder Settings(string connection)
    {
        if (System.Transactions.Transaction.Current != null)
        {
            throw new InvalidOperationException("Ambient transactions are unsupported.");
        }
        SqlConnectionStringBuilder options;
        try
        {
            options = new(connection);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            throw new ArgumentException("Invalid SQL messaging settings.");
        }
        if (string.IsNullOrWhiteSpace(options.DataSource) || string.IsNullOrWhiteSpace(options.InitialCatalog) ||
            options.AttachDBFilename.Length != 0 || options.MultipleActiveResultSets || options.UserInstance ||
            options.FailoverPartner.Length != 0 || options.PersistSecurityInfo)
        {
            throw new ArgumentException("Expected a single fixed SQL database.");
        }
        options.Enlist = false;
        options.ConnectRetryCount = 0;
        return options;
    }

    /// <summary>Checks the live session identity, role and transaction against the selected runtime deployment.</summary>
    /// <param name="connection">Trusted open connection from this installation.</param>
    /// <param name="settings">Original host settings for this role.</param>
    /// <param name="producer">Whether this role owns the outgoing schema.</param>
    /// <param name="transaction">The caller's active owner transaction when staging.</param>
    /// <param name="token">Deadline for the authority check.</param>
    /// <returns>Completion only for the expected unprivileged owner without access to its sibling.</returns>
    internal async Task VerifyAsync(SqlConnection connection, SqlConnectionStringBuilder settings, bool producer,
        SqlTransaction? transaction, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT DB_NAME(), ORIGINAL_LOGIN(), SUSER_SNAME(), CAST(XACT_STATE() AS int), @@TRANCOUNT,
                IS_SRVROLEMEMBER('sysadmin'), IS_MEMBER('db_owner'),
                HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE'),
                HAS_PERMS_BY_NAME(@owned, 'SCHEMA', 'INSERT'),
                COALESCE(HAS_PERMS_BY_NAME(@other, 'SCHEMA', 'INSERT'), 0), USER_NAME()
            """;
        command.Parameters.Add("@owned", SqlDbType.NVarChar, 128).Value = producer ? ProducerSchema : ConsumerSchema;
        command.Parameters.Add("@other", SqlDbType.NVarChar, 128).Value = producer ? ConsumerSchema : ProducerSchema;
        using var reader = await command.ExecuteReaderAsync(token);
        // The permission query itself can run as an autocommit statement with no explicit transaction.
        var expected = transaction == null ? 0 : 1;
        if (!await reader.ReadAsync(token) || reader.GetString(0) != settings.InitialCatalog ||
            reader.GetString(1) != reader.GetString(2) || (!settings.IntegratedSecurity && reader.GetString(1) != settings.UserID) ||
            reader.GetInt32(3) < expected || reader.GetInt32(3) > 1 || reader.GetInt32(4) != expected ||
            reader.GetInt32(5) != 0 ||
            reader.GetInt32(6) != 0 || reader.GetInt32(7) != 0 || reader.GetInt32(8) != 1 || reader.GetInt32(9) != 0 ||
            reader.GetString(10) != reader.GetString(1))
        {
            throw new InvalidOperationException("SQL messaging session rejected.");
        }
    }
}
