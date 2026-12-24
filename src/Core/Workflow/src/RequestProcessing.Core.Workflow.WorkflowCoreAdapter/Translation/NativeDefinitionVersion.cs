using System.Globalization;
using RequestProcessing.Core.Workflow.Capabilities;

namespace RequestProcessing.Core.Workflow.WorkflowCoreAdapter.Translation;

/// <summary>Translates only canonical Workflow Core registration revisions at the native boundary.</summary>
internal static class NativeDefinitionVersion
{
    /// <summary>Emits canonical invariant text for a registered native graph.</summary>
    /// <param name="version">Positive Workflow Core revision.</param>
    /// <returns>Unsigned decimal text without padding.</returns>
    internal static string Format(int version) => version > 0
        ? version.ToString(CultureInfo.InvariantCulture)
        : throw new BindingFailure("simulation-pin-mismatch", "/pins");

    /// <summary>Checks range and exact spelling before selecting a native graph.</summary>
    /// <param name="text">Opaque value from the expected pin.</param>
    /// <returns>The unique positive integer with precisely this spelling.</returns>
    internal static int Parse(string text)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version <= 0 || !string.Equals(text, Format(version), StringComparison.Ordinal))
        {
            throw new BindingFailure("simulation-pin-mismatch", "/pins");
        }
        return version;
    }
}
