using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;

namespace RequestProcessing.Core.RemoteCapability;

/// <summary>Closed wire settings shared by discovery, local dispatch and HTTPS.</summary>
internal static class RemoteJson
{
    /// <summary>Limits an entire manifest, request or response, including its envelope.</summary>
    internal const int Limit = 128 * 1024;

    /// <summary>Rejects conflicting names, unexpected fields, missing constructor arguments and invalid numbers.</summary>
    internal static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowDuplicateProperties = false,
            MaxDepth = 24,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter<RestOperation>(allowIntegerValues: false) }
        };
        options.MakeReadOnly(true);
        return options;
    }

    /// <summary>Checks the canonical ASCII identifier used in a private route.</summary>
    /// <param name="value">Identifier to check before registration or addressing.</param>
    /// <returns>The unchanged canonical value.</returns>
    internal static string Name(string value)
    {
        if (value is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(value[0]) ||
            value.EndsWith('.') || value.Contains("..", StringComparison.Ordinal) ||
            value.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')))
        {
            throw new RemoteFailure(RemoteError.Invalid);
        }
        return value;
    }

    /// <summary>Encodes a bounded document without application-specific converters.</summary>
    /// <typeparam name="T">Declared type.</typeparam>
    /// <param name="value">Non-null document.</param>
    /// <returns>Canonical serializer output.</returns>
    internal static byte[] Write<T>(T value)
    {
        if (value is null)
            throw new RemoteFailure(RemoteError.Invalid);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        return bytes.Length <= Limit ? bytes : throw new RemoteFailure(RemoteError.Invalid);
    }

    /// <summary>Reports a lost result as uncertain even when only the outer envelope exceeds the limit.</summary>
    /// <typeparam name="T">Completed result or its reply frame.</typeparam>
    /// <param name="value">Result after handler dispatch.</param>
    /// <returns>Bounded reply bytes.</returns>
    internal static byte[] Reply<T>(T value)
    {
        try
        {
            return Write(value);
        }
        catch (RemoteFailure) { throw new RemoteFailure(RemoteError.Unavailable); }
    }

    /// <summary>Reads a bounded document through its declared reader.</summary>
    /// <typeparam name="T">Expected type.</typeparam>
    /// <param name="bytes">Entire document.</param>
    /// <returns>The validated non-null value.</returns>
    internal static T Read<T>(byte[] bytes)
    {
        if (bytes.Length is 0 or > Limit)
            throw new RemoteFailure(RemoteError.Invalid);
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new RemoteFailure(RemoteError.Invalid);
        }
        catch (JsonException) { throw new RemoteFailure(RemoteError.Invalid); }
    }

    /// <summary>Computes the digest of a typed value in this protocol.</summary>
    /// <typeparam name="T">Value shape.</typeparam>
    /// <param name="value">Document to identify.</param>
    /// <returns>Lowercase SHA-256.</returns>
    internal static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(Write(value)));

    /// <summary>Exports a self-contained reader with a bounded schema.</summary>
    /// <typeparam name="T">Locally installed contract.</typeparam>
    /// <returns>Schema text used literally by both producer and reader.</returns>
    internal static string Schema<T>()
    {
        var schema = Options.GetJsonSchemaAsNode(typeof(T), new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = static (context, node) =>
            {
                // JSON Schema's integer, number and date-time alone do not identify compatible readers.
                var type = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;
                var format = Type.GetTypeCode(type) switch
                {
                    TypeCode.SByte => "int8",
                    TypeCode.Byte => "uint8",
                    TypeCode.Int16 => "int16",
                    TypeCode.UInt16 => "uint16",
                    TypeCode.Int32 => "int32",
                    TypeCode.UInt32 => "uint32",
                    TypeCode.Int64 => "int64",
                    TypeCode.UInt64 => "uint64",
                    TypeCode.Single => "float32",
                    TypeCode.Double => "float64",
                    TypeCode.Decimal => "decimal",
                    TypeCode.DateTime => "datetime",
                    TypeCode.Char => "char",
                    _ when type == typeof(DateTimeOffset) => "datetime-offset",
                    _ when type == typeof(Half) => "float16",
                    _ when type == typeof(Int128) => "int128",
                    _ when type == typeof(UInt128) => "uint128",
                    _ => null
                };
                if (format != null && node is JsonObject obj)
                    obj["x-reader"] = format;
                return node;
            }
        });
        var text = schema.ToJsonString(Options);
        CheckSchema(text);
        return text;
    }

    /// <summary>Refuses schema indirection. This protocol never fetches or executes a schema.</summary>
    /// <param name="text">Literal JSON schema.</param>
    internal static void CheckSchema(string text)
    {
        if (text is not { Length: > 0 and <= 16384 })
            throw new RemoteFailure(RemoteError.Invalid);
        var schema = Read<JsonElement>(Encoding.UTF8.GetBytes(text));
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out _))
            throw new RemoteFailure(RemoteError.Invalid);
        Visit(schema);
        static void Visit(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                    Visit(item);
            }
            if (value.ValueKind != JsonValueKind.Object)
                return;
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name.StartsWith('$') || property.Name is "contentSchema" or "contentMediaType")
                    throw new RemoteFailure(RemoteError.Invalid);
                Visit(property.Value);
            }
        }
    }
}

/// <summary>One bounded declaration. Receipts have an independent read permission.</summary>
/// <param name="ServiceId">Stable service identifier within the application.</param>
/// <param name="Operation">Service-local name.</param>
/// <param name="Version">Positive contract version.</param>
/// <param name="Kind">Typed verb or trigger.</param>
/// <param name="InputSchema">Exact input reader.</param>
/// <param name="ResultSchema">Exact result reader for a callable operation.</param>
/// <param name="Grant">Required scope for delivery.</param>
/// <param name="Receipt">Whether the owner supplies an authoritative lookup.</param>
public sealed record RemoteDescription(string ServiceId, string Operation, int Version, RestOperation Kind, string InputSchema,
    string? ResultSchema, string Grant, bool Receipt)
{
    /// <summary>Identifies the entire declaration, including its reply terms.</summary>
    [JsonIgnore]
    public string Digest => RemoteJson.Hash(this);

    /// <summary>Checks identity, schema and method-specific receipt rules.</summary>
    internal void Validate()
    {
        RemoteJson.Name(ServiceId);
        RemoteJson.Name(Operation);
        RemoteJson.CheckSchema(InputSchema);
        bool trigger = Kind is RestOperation.Start or RestOperation.Referral;
        if (Version < 1 || !Enum.IsDefined(Kind) || trigger != (ResultSchema == null) ||
            Grant != (trigger ? "publish" : "invoke") ||
            Receipt && (trigger || Kind is RestOperation.Search or RestOperation.Selected))
            throw new RemoteFailure(RemoteError.Invalid);
        if (ResultSchema != null)
            RemoteJson.CheckSchema(ResultSchema);
    }
}

/// <summary>Authenticated declarations for one application. Other applications expose opaque hashes only.</summary>
public sealed class RemoteManifest
{
    /// <summary>Bounded versioned application inventory.</summary>
    /// <param name="Protocol">Wire protocol version.</param>
    /// <param name="Environment">Deployment boundary.</param>
    /// <param name="Server">Server ID.</param>
    /// <param name="Application">Authorized application.</param>
    /// <param name="Operations">Application-local contracts.</param>
    /// <param name="Siblings">Remaining application hashes.</param>
    internal sealed record Document(int Protocol, string Environment, string Server, string Application,
        ImmutableArray<RemoteDescription> Operations, ImmutableArray<string> Siblings);

    /// <summary>Retains the bounded wire representation for authorized discovery.</summary>
    internal Document Data
    {
        get;
    }

    /// <summary>Gets the environment of the authenticated server.</summary>
    public string Environment => Data.Environment;
    /// <summary>Gets the stable server identifier.</summary>
    public string Server => Data.Server;
    /// <summary>Gets the application whose declarations are visible.</summary>
    public string Application => Data.Application;
    /// <summary>Gets the verified operation descriptions.</summary>
    public ImmutableArray<RemoteDescription> Operations => Data.Operations;
    /// <summary>Gets the full installed server digest verified against enrollment.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Constructs an application view and verifies the entire enrollment commitment.</summary>
    /// <param name="data">Application view and other application hashes.</param>
    /// <param name="trust">Local enrolled peer.</param>
    /// <param name="application">Explicit selection.</param>
    internal RemoteManifest(Document data, RemoteTrust trust, string application)
    {
        if (data.Protocol != 1 || data.Environment != trust.Environment || data.Server != trust.Server ||
            data.Application != RemoteJson.Name(application) || data.Operations.IsDefaultOrEmpty ||
            data.Operations.Length > 128 || data.Siblings.IsDefault || data.Siblings.Length > 63 ||
            data.Operations.Any(o => o == null) || data.Siblings.Any(d => d is not { Length: 64 }) ||
            data.Operations.DistinctBy(o => (o.ServiceId, o.Operation, o.Version)).Count() != data.Operations.Length)
            throw new RemoteFailure(RemoteError.Invalid);
        foreach (var operation in data.Operations)
            operation.Validate();
        Data = data;
        Digest = Commit(data.Environment, data.Server, data.Siblings.Append(Leaf(data.Application, data.Operations)));
        if (Digest != trust.ManifestDigest)
            throw new RemoteFailure(RemoteError.Conflict);
    }

    /// <summary>Identifies one application's ordered declaration set.</summary>
    /// <param name="application">Application identifier.</param>
    /// <param name="operations">Ordered contract set.</param>
    /// <returns>Application hash.</returns>
    internal static string Leaf(string application, ImmutableArray<RemoteDescription> operations) =>
        RemoteJson.Hash(new
        {
            application,
            operations
        });

    /// <summary>Binds a set of application hashes to one server.</summary>
    /// <param name="environment">Deployment environment.</param>
    /// <param name="server">Server identity.</param>
    /// <param name="applications">Hashes of all registered applications.</param>
    /// <returns>Enrollment digest for this protocol.</returns>
    internal static string Commit(string environment, string server, IEnumerable<string> applications) =>
        RemoteJson.Hash(new
        {
            protocol = 1,
            environment,
            server,
            applications = applications.Order(StringComparer.Ordinal).ToArray()
        });
}

/// <summary>Historical selection persisted by the publisher, never taken from a business request.</summary>
/// <param name="Caller">Exact enrolled scope.</param>
/// <param name="Address">Predeclared canonical business address.</param>
/// <param name="Manifest">Enrolled manifest fingerprint.</param>
/// <param name="Contract">Expected operation fingerprint.</param>
/// <param name="Revision">Positive binding revision.</param>
/// <param name="Publisher">Approving authority recorded by the host.</param>
public sealed record RemotePin(RemoteCaller Caller, Uri Address, string Manifest, string Contract, int Revision, string Publisher);

/// <summary>Immutable callable operation with a verified local reader for both directions.</summary>
/// <typeparam name="TIn">Expected request.</typeparam>
/// <typeparam name="TOut">Expected response.</typeparam>
public sealed class RemoteBinding<TIn, TOut>
{
    /// <summary>Gets the approved host selection.</summary>
    public RemotePin Pin
    {
        get;
    }
    /// <summary>Gets the original operation and receipt policy.</summary>
    public RemoteDescription Description
    {
        get;
    }

    /// <summary>Materializes a matching reader after publisher approval.</summary>
    /// <param name="pin">Exact selected revision.</param>
    /// <param name="description">Authenticated operation description.</param>
    internal RemoteBinding(RemotePin pin, RemoteDescription description)
    {
        if (description.InputSchema != RemoteJson.Schema<TIn>() || description.ResultSchema != RemoteJson.Schema<TOut>())
            throw new RemoteFailure(RemoteError.Conflict);
        Pin = pin;
        Description = description;
    }
}

/// <summary>Publisher-owned history. Supply prior approvals from the host's trusted release store on restart.</summary>
public sealed class RemoteBindings
{
    private readonly Dictionary<(RemoteCaller Caller, int Revision), RemotePin> history = new();

    /// <summary>Loads trusted history so an unavailable implementation cannot be silently redefined after restart.</summary>
    /// <param name="retained">Original immutable approvals from the publisher's store.</param>
    public RemoteBindings(IEnumerable<RemotePin>? retained = null)
    {
        foreach (var pin in retained ?? [])
        {
            ValidatePin(pin);
            Remember(pin);
        }
    }

    private static void ValidatePin(RemotePin pin)
    {
        var caller = pin.Caller;
        RemoteJson.Name(pin.Publisher);
        RemoteJson.Name(caller.Environment);
        RemoteJson.Name(caller.Server);
        RemoteJson.Name(caller.Application);
        RemoteJson.Name(caller.ServiceId);
        RemoteJson.Name(caller.Operation);
        if (pin.Revision < 1 || caller.Version < 1 || pin.Address == null ||
            RemoteTrust.Canonical(pin.Address).AbsoluteUri != pin.Address.OriginalString ||
            pin.Contract is not { Length: 64 } || pin.Manifest is not { Length: 64 } ||
            !pin.Contract.All(char.IsAsciiHexDigitLower) || !pin.Manifest.All(char.IsAsciiHexDigitLower))
            throw new RemoteFailure(RemoteError.Invalid);
    }

    private void Remember(RemotePin pin)
    {
        lock (history)
        {
            if (history.Any(row => row.Key.Caller == pin.Caller && row.Value.Contract != pin.Contract) ||
                history.TryGetValue((pin.Caller, pin.Revision), out var existing) && existing != pin)
                throw new RemoteFailure(RemoteError.Conflict);
            history[(pin.Caller, pin.Revision)] = pin;
        }
    }

    /// <summary>Rechecks the publisher's explicit selection against authenticated discovery.</summary>
    /// <typeparam name="TIn">Installed request reader.</typeparam>
    /// <typeparam name="TOut">Installed result reader.</typeparam>
    /// <param name="trust">Enrolled Workflow endpoint.</param>
    /// <param name="manifest">Authenticated application manifest.</param>
    /// <param name="pin">Host-approved selection, including separate binding revision.</param>
    /// <param name="authorize">Trusted publisher policy invoked even on restoration.</param>
    /// <returns>The original typed binding, never a substituted version.</returns>
    public RemoteBinding<TIn, TOut> Approve<TIn, TOut>(RemoteTrust trust, RemoteManifest manifest,
        RemotePin pin, Func<RemotePin, bool> authorize)
    {
        var caller = pin.Caller;
        ValidatePin(pin);
        if (trust.Side != RemoteSide.Workflow || pin.Address != trust.Business ||
            pin.Manifest != manifest.Digest || pin.Manifest != trust.ManifestDigest ||
            caller.Environment != manifest.Environment || caller.Server != manifest.Server ||
            caller.Application != manifest.Application || caller.Environment != trust.Environment ||
            caller.Server != trust.Server || !authorize(pin))
            throw new RemoteFailure(RemoteError.Forbidden);
        var description = manifest.Operations.SingleOrDefault(o => o.ServiceId == caller.ServiceId &&
            o.Operation == caller.Operation && o.Version == caller.Version);
        if (description == null || description.Grant != "invoke" || description.Digest != pin.Contract)
            throw new RemoteFailure(RemoteError.Conflict);
        trust.Demand(new(caller.Application, caller.ServiceId, RemoteDirection.ToBusiness, "invoke", caller.Operation, caller.Version));
        var binding = new RemoteBinding<TIn, TOut>(pin, description);
        Remember(pin);
        return binding;
    }

    /// <summary>Finds an explicitly selected revision without choosing a latest version.</summary>
    /// <param name="caller">Exact scoped contract.</param>
    /// <param name="revision">Historical binding revision.</param>
    /// <returns>The retained approval or null if absent.</returns>
    public RemotePin? At(RemoteCaller caller, int revision)
    {
        lock (history)
            return history.GetValueOrDefault((caller, revision));
    }
}
