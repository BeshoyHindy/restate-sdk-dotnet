namespace Restate.Sdk.Generators;

/// <summary>
///     The rules of Restate for names. The patterns are those of the discovery schema
///     (endpoint_manifest_schema.json), and the reserved names are in the code of the server.
/// </summary>
internal static class RestateName
{
    /// <summary>What is wrong with the name of a service and how to repair it, or null.</summary>
    public static string? CheckService(string name)
    {
        if (!Matches(name, "_.-"))
            return "Use the letters A to Z and a to z, digits, '.', '_' and '-', and start with a letter. " +
                   "Set it with 'Name' on the attribute";

        return name.StartsWith("restate", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("openapi", StringComparison.OrdinalIgnoreCase)
            ? "It keeps 'openapi' and every name that starts with 'restate' for itself. " +
              "Set another one with 'Name' on the attribute"
            : null;
    }

    /// <summary>What is wrong with the name of a handler and how to repair it, or null.</summary>
    public static string? CheckHandler(string name)
    {
        return Matches(name, "_")
            ? null
            : "Use the letters A to Z and a to z, digits and '_', and start with a letter. " +
              "Set it with 'Name' on the attribute";
    }

    private static bool Matches(string name, string others)
    {
        // A letter, or "_" and a letter or digit.
        if (name.Length == 0 || !(IsLetter(name[0]) || (name[0] == '_' && name.Length > 1 && IsLetterOrDigit(name[1]))))
            return false;

        return name.All(c => IsLetterOrDigit(c) || others.IndexOf(c) >= 0);
    }

    private static bool IsLetter(char c)
    {
        return c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    }

    private static bool IsLetterOrDigit(char c)
    {
        return IsLetter(c) || c is >= '0' and <= '9';
    }
}
