namespace Medientagger.Core;

/// <summary>The edition of this build, named in the log.</summary>
public static class Edition
{
    // not const: a constant condition would make the other branch unreachable code (CS0162, an error here)
    public static readonly bool IsDeveloper; // false (CA1805: no explicit default)

    /// <summary>For the log ("developer" / "public").</summary>
    public static string Name => IsDeveloper ? "developer" : "public";
}
