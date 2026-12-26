using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Restate.Sdk.Internal.Serde;

/// <summary>Reads a value that is in the state or in the journal.</summary>
internal static class StoredJson
{
    // The default of System.Text.Json, and the limit of version 0.6.2 and earlier whatever the options said.
    private const int DefaultMaxDepth = 64;

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "An app that is trimmed registers a source-generated JsonSerializerContext.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "A native app registers a source-generated JsonSerializerContext.")]
    public static T Read<T>(ReadOnlySpan<byte> json, JsonSerializerOptions options)
    {
        if (options.MaxDepth is 0 or >= DefaultMaxDepth)
            return JsonSerializer.Deserialize<T>(json, options)!;

        // A JsonElement is written without a check of its depth, so a stored value can be deeper than a low limit.
        var reader = new Utf8JsonReader(json, new JsonReaderOptions
        {
            MaxDepth = DefaultMaxDepth,
            AllowTrailingCommas = options.AllowTrailingCommas,
            CommentHandling = options.ReadCommentHandling
        });
        var value = JsonSerializer.Deserialize<T>(ref reader, options)!;
        reader.Read(); // Throws when text follows the value.
        return value;
    }
}
