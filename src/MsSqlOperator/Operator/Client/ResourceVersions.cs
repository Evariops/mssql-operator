namespace MsSqlOperator.Operator.Client;

/// <summary>
/// The order of two resourceVersions of the same resource. They are decimal numbers that only grow;
/// anything else is compared for equality only, which reads as "not known to be as recent".
/// </summary>
internal static class ResourceVersions
{
    public static bool IsAtLeast(string? version, string? other)
        => string.Equals(version, other, StringComparison.Ordinal)
           || (ulong.TryParse(version, out var a) && ulong.TryParse(other, out var b) && a > b);
}
