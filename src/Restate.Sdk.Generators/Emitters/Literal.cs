using Microsoft.CodeAnalysis.CSharp;

namespace Restate.Sdk.Generators.Emitters;

internal static class Literal
{
    /// <summary>The text as a C# string, with quotes.</summary>
    public static string Of(string text)
    {
        return SymbolDisplay.FormatLiteral(text, true);
    }
}
