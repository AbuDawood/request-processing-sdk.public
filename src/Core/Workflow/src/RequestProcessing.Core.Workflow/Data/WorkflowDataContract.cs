using System.Collections.Frozen;
using System.Globalization;

namespace RequestProcessing.Core.Workflow.Data;

/// <summary>Identifies the single use of a schema within a workflow.</summary>
public enum WorkflowDataRole
{
    /// <summary>Immutable facts recorded at admission.</summary>
    Start,
    /// <summary>Facts supplied to a named wait.</summary>
    Signal,
    /// <summary>Declared arguments for a logical operation.</summary>
    OperationInput,
    /// <summary>Values a provider may commit with a transition.</summary>
    Working,
    /// <summary>Evidence accompanying a named outcome.</summary>
    OperationResult,
    /// <summary>Fields eligible for release after terminal commitment.</summary>
    Output
}

/// <summary>Portable scalar types in the first workflow data profile.</summary>
public enum WorkflowFieldType
{
    /// <summary>Unicode text measured in UTF-8 bytes.</summary>
    String,
    /// <summary>A true or false value.</summary>
    Boolean,
    /// <summary>A signed integer in the interoperable JSON range.</summary>
    Integer
}

/// <summary>Distinguishes an explicit default, including null, from no default.</summary>
/// <param name="Value">The scalar applied once during initialization.</param>
public sealed record WorkflowDefault(object? Value);

/// <summary>Declares field presence, nullability and optional inclusive limits.</summary>
/// <param name="Name">Case-sensitive workflow name.</param>
/// <param name="Type">Required scalar kind for every non-null value.</param>
/// <param name="Required">Whether the key must be present after initialization.</param>
/// <param name="Nullable">Whether a present key may carry null.</param>
/// <param name="Minimum">Minimum integer or UTF-8 byte count for strings.</param>
/// <param name="Maximum">Maximum integer or UTF-8 byte count for strings.</param>
/// <param name="Default">Value supplied only for an absent key at initialization.</param>
public sealed record WorkflowField(string Name, WorkflowFieldType Type, bool Required = true,
    bool Nullable = false, long? Minimum = null, long? Maximum = null, WorkflowDefault? Default = null)
{
    /// <summary>Checks declared bounds and normalizes the optional default.</summary>
    /// <returns>An immutable field with a validated scalar default.</returns>
    internal WorkflowField Validate()
    {
        WorkflowDataContract.CheckName(Name, "/fields");
        var path = "/fields/" + Name;
        var (lower, upper) = Type switch
        {
            WorkflowFieldType.String => (0L, 4096L),
            WorkflowFieldType.Integer => (-9007199254740991L, 9007199254740991L),
            WorkflowFieldType.Boolean when Minimum is null && Maximum is null => (0L, 0L),
            _ => throw new WorkflowDataException("invalid-field", path)
        };
        if ((Minimum ?? lower) < lower || (Maximum ?? upper) > upper || (Minimum ?? lower) > (Maximum ?? upper))
        {
            throw new WorkflowDataException("invalid-bounds", path);
        }

        return Default is null ? this : this with
        {
            Default = new WorkflowDefault(Normalize(Default.Value))
        };
    }

    /// <summary>Validates one supplied scalar against its pinned field.</summary>
    /// <param name="value">A present value, possibly null.</param>
    /// <returns>An immutable scalar with integer values represented as Int64.</returns>
    internal object? Normalize(object? value)
    {
        var path = "/value/" + Name;
        if (value is null)
        {
            return Nullable ? null : throw new WorkflowDataException("null-forbidden", path);
        }

        if (Type == WorkflowFieldType.Boolean && value is bool)
        {
            return value;
        }

        long measure;
        if (Type == WorkflowFieldType.String && value is string text)
        {
            measure = WorkflowDataCodec.StringLength(text, path);
        }
        else if (Type == WorkflowFieldType.Integer && value is int or long)
        {
            measure = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            value = measure;
            if (measure is < -9007199254740991L or > 9007199254740991L)
            {
                throw new WorkflowDataException("unsafe-integer", path);
            }
        }
        else
        {
            throw new WorkflowDataException("wrong-type", path);
        }

        if (measure < Minimum || measure > Maximum)
        {
            throw new WorkflowDataException("outside-bounds", path);
        }

        return value;
    }
}

/// <summary>Reports one deterministic contract violation without disclosing payload values.</summary>
public sealed class WorkflowDataException : Exception
{
    /// <summary>Creates a safe diagnostic from a stable code and trusted path.</summary>
    /// <param name="code">Reason for rejecting the candidate.</param>
    /// <param name="path">Location using only known schema names.</param>
    internal WorkflowDataException(string code, string path) : base($"{code} at {path}")
    {
        Code = code;
        Path = path;
    }

    /// <summary>Identifies the rejection independently of display text.</summary>
    public string Code
    {
        get;
    }

    /// <summary>Locates the invalid component without returning untrusted text.</summary>
    public string Path
    {
        get;
    }
}

/// <summary>Freezes the portable descriptor shared by typed readers and mappings.</summary>
public abstract class WorkflowDataContract
{
    /// <summary>Validates the whole schema before publishing its identity.</summary>
    /// <param name="id">Workflow name for this schema family.</param>
    /// <param name="version">Positive, exact revision of this descriptor.</param>
    /// <param name="role">Permitted use of this schema.</param>
    /// <param name="fields">At most 64 distinct field declarations.</param>
    private protected WorkflowDataContract(string id, int version, WorkflowDataRole role,
        IEnumerable<WorkflowField> fields)
    {
        CheckName(id, "/schemaId");
        if (version is < 1 or > 999999999 || !Enum.IsDefined(role))
        {
            throw new WorkflowDataException("invalid-schema", "/schema");
        }

        Id = id;
        Version = version;
        Role = role;
        var declared = new Dictionary<string, WorkflowField>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (declared.Count == 64 || field is null || !declared.TryAdd(field.Name, field.Validate()))
            {
                throw new WorkflowDataException("invalid-fields", "/fields");
            }
        }

        Fields = declared.ToFrozenDictionary(StringComparer.Ordinal);
        Digest = WorkflowDataCodec.SchemaDigest(this);
    }

    /// <summary>Names the schema family independently of release selection.</summary>
    public string Id
    {
        get;
    }

    /// <summary>Identifies the exact reader revision.</summary>
    public int Version
    {
        get;
    }

    /// <summary>Restricts where this value may appear.</summary>
    public WorkflowDataRole Role
    {
        get;
    }

    /// <summary>Gives the lowercase SHA-256 of the canonical schema descriptor.</summary>
    public string Digest
    {
        get;
    }

    /// <summary>Indexes validated scalar declarations by case-sensitive name.</summary>
    public IReadOnlyDictionary<string, WorkflowField> Fields
    {
        get;
    }

    /// <summary>Enforces the complete workflow/1 ASCII name grammar.</summary>
    /// <param name="name">Candidate contract, field or outcome name.</param>
    /// <param name="path">Trusted location for a rejection.</param>
    internal static void CheckName(string? name, string path)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 80 || !char.IsAsciiLetter(name[0])
            || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
        {
            throw new WorkflowDataException("invalid-name", path);
        }
    }

    /// <summary>Checks presence and bounds without retaining caller-owned references.</summary>
    /// <param name="values">An explicit enumeration of supplied field names and scalar values.</param>
    /// <param name="initialize">Whether absent fields may receive pinned defaults.</param>
    /// <returns>A detached immutable value set, including present nulls.</returns>
    internal FrozenDictionary<string, object?> Validate(IEnumerable<KeyValuePair<string, object?>> values,
        bool initialize)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            if (name is null || !Fields.ContainsKey(name))
            {
                throw new WorkflowDataException("undeclared-field", "/value");
            }

            if (!copy.TryAdd(name, value))
            {
                throw new WorkflowDataException("duplicate-key", "/value");
            }
        }

        foreach (var (key, field) in Fields.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (copy.TryGetValue(key, out var value))
            {
                copy[key] = field.Normalize(value);
            }
            else if (initialize && field.Default is not null)
            {
                copy[key] = field.Default.Value;
            }
            else if (field.Required)
            {
                throw new WorkflowDataException("missing-field", "/value/" + key);
            }
        }

        return copy.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

/// <summary>Binds a portable schema explicitly to trusted, deterministic .NET conversions.</summary>
/// <typeparam name="T">The application value presented to a consumer.</typeparam>
public sealed class WorkflowDataContract<T> : WorkflowDataContract
{
    private readonly Func<T, IReadOnlyDictionary<string, object?>> _write;
    private readonly Func<IReadOnlyDictionary<string, object?>, T> _read;

    /// <summary>Freezes a schema with a lossless binding. Conversions must preserve key presence.</summary>
    /// <param name="id">Case-sensitive schema name.</param>
    /// <param name="version">Exact revision between 1 and 999999999.</param>
    /// <param name="role">The sole use of this payload.</param>
    /// <param name="fields">Scalar field definitions, copied on construction.</param>
    /// <param name="write">Projects an instance to strings, booleans, Int32 or Int64 values and nulls.</param>
    /// <param name="read">Creates a detached instance from immutable values with Int64 integers.</param>
    public WorkflowDataContract(string id, int version, WorkflowDataRole role, IEnumerable<WorkflowField> fields,
        Func<T, IReadOnlyDictionary<string, object?>> write, Func<IReadOnlyDictionary<string, object?>, T> read)
        : base(id, version, role, fields)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(read);
        _write = write;
        _read = read;
    }

    /// <summary>Initializes a new value and applies defaults to missing fields only.</summary>
    /// <param name="value">The typed input, working state or output to detach.</param>
    /// <returns>A frozen snapshot with validated canonical bytes.</returns>
    /// <exception cref="WorkflowDataException">The value is invalid or this role requires a named result.</exception>
    public WorkflowPayload<T> Capture(T value) => Capture(value, null);

    /// <summary>Initializes a payload, including the outcome when capturing a result.</summary>
    /// <param name="value">The value supplied through this binding.</param>
    /// <param name="outcome">The required name for operation results, otherwise null.</param>
    /// <returns>A validated snapshot.</returns>
    internal WorkflowPayload<T> Capture(T value, string? outcome) =>
        new(this, Validate(Write(value), initialize: true), outcome);

    /// <summary>Materializes a detached value and verifies that the binding preserves all fields.</summary>
    /// <param name="fields">Validated immutable values.</param>
    /// <returns>An application value with lossless field presence and types.</returns>
    internal T Read(IReadOnlyDictionary<string, object?> fields)
    {
        T value;
        try
        {
            value = _read(fields);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new WorkflowDataException("binding-failed", "/value");
        }

        var projected = Validate(Write(value), initialize: false);
        if (fields.Count != projected.Count || fields.Any(pair =>
            !projected.TryGetValue(pair.Key, out var item) || !Equals(item, pair.Value)))
        {
            throw new WorkflowDataException("lossy-binding", "/value");
        }

        return value;
    }

    private IReadOnlyDictionary<string, object?> Write(T value)
    {
        try
        {
            return _write(value) ?? throw new InvalidOperationException();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new WorkflowDataException("binding-failed", "/value");
        }
    }
}
