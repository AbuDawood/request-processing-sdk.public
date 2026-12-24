namespace RequestProcessing.Core.Messaging;

/// <summary>One versioned application message. Transport redelivery does not change its logical identity.</summary>
public sealed class DurableMessage
{
    private readonly byte[] content;

    /// <summary>Copies an already encoded message and validates its bounded metadata.</summary>
    /// <param name="contract">Installed contract including its revision.</param>
    /// <param name="id">Application message identity, independent of the transport envelope.</param>
    /// <param name="correlation">Business correlation shared across the interaction.</param>
    /// <param name="cause">Immediate cause at the producer.</param>
    /// <param name="body">Encoded contract data of at most one MiB.</param>
    public DurableMessage(string contract, Guid id, string correlation, string cause, ReadOnlyMemory<byte> body)
    {
        if (id == Guid.Empty || body.Length is 0 or > 1_048_576)
        {
            throw new ArgumentException("Invalid message identity or payload size.");
        }
        Contract = Token(contract);
        Id = id;
        Correlation = Token(correlation);
        Cause = Token(cause);
        content = body.ToArray();
    }

    /// <summary>Gets the installed contract to decode.</summary>
    public string Contract
    {
        get;
    }

    /// <summary>Gets the original logical message identity.</summary>
    public Guid Id
    {
        get;
    }

    /// <summary>Gets the producer's business correlation.</summary>
    public string Correlation
    {
        get;
    }

    /// <summary>Gets the immediate cause at the producer.</summary>
    public string Cause
    {
        get;
    }

    /// <summary>Gets detached encoded data, without sharing the backing array.</summary>
    public ReadOnlyMemory<byte> Body => content.ToArray();

    private static string Token(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128 || !char.IsAsciiLetterOrDigit(value[0]) ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or '@' or ':')))
        {
            throw new ArgumentException("Invalid message metadata.");
        }
        return value;
    }
}
