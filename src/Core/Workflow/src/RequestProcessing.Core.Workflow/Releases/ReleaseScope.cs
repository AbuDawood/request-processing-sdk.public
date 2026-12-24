using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RequestProcessing.Core.Workflow.Releases;

/// <summary>Identifies a trusted catalog independently of the release family.</summary>
public sealed record ReleaseScope
{
    /// <summary>Creates an ordinal scope with unambiguous, bounded coordinates.</summary>
    /// <param name="environment">Host-assigned environment.</param>
    /// <param name="catalog">Catalog namespace authorized by the host.</param>
    public ReleaseScope(string environment, string catalog)
    {
        Environment = Coordinate(environment);
        Catalog = Coordinate(catalog);
    }

    /// <summary>Names the trusted environment.</summary>
    public string Environment
    {
        get;
    }

    /// <summary>Names the catalog within the environment.</summary>
    public string Catalog
    {
        get;
    }

    /// <summary>Checks a single segment before encoding an address.</summary>
    /// <param name="value">Case-sensitive coordinate supplied by the host.</param>
    /// <returns>The unmodified coordinate.</returns>
    internal static string Coordinate(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z")
            ? value : throw new ArgumentException("Expected a workflow identifier.", nameof(value));

    /// <summary>Checks the public key before contacting a store.</summary>
    /// <param name="key">Exact release identity.</param>
    internal static void Validate(ReleaseKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Coordinate(key.Id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(key.Version);
    }
}

/// <summary>Identifies a selection within one authorized catalog.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReleaseRouteKey
{
    /// <summary>Binds trusted route coordinates to a catalog.</summary>
    /// <param name="scope">Only catalog used for this route.</param>
    /// <param name="coordinate">Trusted selector within the scope.</param>
    /// <param name="purpose">Selection purpose.</param>
    /// <param name="variant">Explicit host-approved variant.</param>
    public ReleaseRouteKey(ReleaseScope scope, string coordinate, string purpose, string variant)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Scope = scope;
        Coordinate = ReleaseScope.Coordinate(coordinate);
        Purpose = ReleaseScope.Coordinate(purpose);
        Variant = ReleaseScope.Coordinate(variant);
    }

    /// <summary>Identifies the route's catalog.</summary>
    public ReleaseScope Scope
    {
        get;
    }

    /// <summary>Names the host-selected coordinate.</summary>
    [JsonPropertyName("coordinate")]
    public string Coordinate
    {
        get;
    }

    /// <summary>Names the selection purpose.</summary>
    public string Purpose
    {
        get;
    }

    /// <summary>Names the authorized route variant.</summary>
    public string Variant
    {
        get;
    }
}
