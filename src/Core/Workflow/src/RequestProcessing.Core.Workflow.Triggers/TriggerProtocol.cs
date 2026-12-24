using System.Text.Json;
using RequestProcessing.Core.Messaging;
using RequestProcessing.Core.Workflow.Admissions;
using RequestProcessing.Core.Workflow.Data;
using RequestProcessing.Core.Workflow.Ingress;
using RequestProcessing.Core.Workflow.Releases;

namespace RequestProcessing.Core.Workflow.Messaging;

/// <summary>Defines the two closed trigger encodings and binds them to the installed Start schema.</summary>
internal static class TriggerProtocol
{
    /// <summary>Identifies an explicit purpose-bearing command.</summary>
    internal const string Start = "workflow.start@1";

    /// <summary>Identifies a referral with an installation-owned purpose mapping.</summary>
    internal const string Referral = "workflow.referral@1";

    /// <summary>Rejects any operation or result reader used as a Start contract.</summary>
    /// <typeparam name="T">Installed input type.</typeparam>
    /// <param name="reader">Proposed schema and historical reader.</param>
    /// <returns>The checked Start contract.</returns>
    internal static WorkflowDataContract<T> Reader<T>(WorkflowDataContract<T> reader) =>
        reader?.Role == WorkflowDataRole.Start ? reader : throw new ArgumentException("Expected a Start schema.", nameof(reader));

    /// <summary>Emits only business coordinates and a canonical workflow data envelope.</summary>
    /// <param name="contract">Versioned trigger contract.</param>
    /// <param name="subject">Business subject or referral identifier.</param>
    /// <param name="purpose">Explicit Start purpose, absent on a referral.</param>
    /// <param name="key">Stable producer key.</param>
    /// <param name="input">Captured Start bytes.</param>
    /// <returns>Detached UTF-8 trigger body.</returns>
    internal static byte[] Encode(string contract, string subject, string? purpose, string key, byte[] input)
    {
        CaseIdentity.ValidateOpaque(subject);
        CaseIdentity.ValidateOpaque(key);
        return contract switch
        {
            Start when purpose != null => JsonSerializer.SerializeToUtf8Bytes(new
            {
                subject,
                purpose = ReleaseScope.Coordinate(purpose),
                key,
                input
            }),
            Referral when purpose == null => JsonSerializer.SerializeToUtf8Bytes(new { referralId = subject, key, input }),
            _ => throw new ReleaseFailure("invalid-ingress")
        };
    }

    /// <summary>Validates the exact wire representation before applying the host's referral mapping.</summary>
    /// <typeparam name="T">Installed Start value.</typeparam>
    /// <param name="message">Received logical envelope.</param>
    /// <param name="expected">Original assignment obtained from the authenticated producer binding.</param>
    /// <param name="reader">Pinned Start reader.</param>
    /// <param name="referralPurpose">Purpose assigned to a verified referral by the installation.</param>
    /// <returns>Bounded ingress control and validated original input.</returns>
    internal static (byte[] Control, WorkflowPayload<T> Input) Read<T>(DurableMessage message,
        DurableMessage expected, WorkflowDataContract<T> reader, string referralPurpose)
    {
        var body = message.Body;
        using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 2 });
        var root = document.RootElement;
        string Field(string name)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var field) ||
                field.ValueKind != JsonValueKind.String)
            {
                throw new ReleaseFailure("invalid-ingress");
            }
            try
            {
                return field.GetString()!;
            }
            catch (InvalidOperationException)
            {
                // Escaped unpaired surrogates can parse as JSON but cannot form a command key.
                throw new ReleaseFailure("invalid-ingress");
            }
        }

        var referral = message.Contract == Referral;
        var subject = Field(referral ? "referralId" : "subject");
        var purpose = referral ? null : Field("purpose");
        var key = Field("key");
        var bytes = Convert.FromBase64String(Field("input"));
        // Re-encoding excludes duplicate, extra or silently normalized fields before typed decoding.
        if (!body.Span.SequenceEqual(Encode(message.Contract, subject, purpose, key, bytes)))
        {
            throw new ReleaseFailure("invalid-ingress");
        }
        if (message.Contract != expected.Contract || message.Correlation != expected.Correlation ||
            message.Cause != expected.Cause || !body.Span.SequenceEqual(expected.Body.Span))
        {
            throw new ReleaseFailure("command-conflict");
        }
        var input = WorkflowDataCodec.Decode(bytes, reader);
        if (!bytes.AsSpan().SequenceEqual(input.ToArray()))
        {
            throw new ReleaseFailure("invalid-ingress");
        }
        var control = WorkflowControl.Encode(message.Correlation, ("subject", subject),
            ("purpose", purpose ?? referralPurpose), ("key", key));
        return (control, input);
    }
}
