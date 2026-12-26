using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Restate.Sdk.Internal.Serde;

/// <summary>What the SDK adds to the JSON options it is given.</summary>
internal static class RestateJson
{
    /// <summary>
    ///     A copy of <paramref name="options" /> that writes and reads the elements of value tuples,
    ///     and has metadata for the types in <see cref="SdkJsonContext" /> when the options have none.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Reached only with JsonSerializer.IsReflectionEnabledByDefault, which trimming turns off.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Reached only with JsonSerializer.IsReflectionEnabledByDefault, which NativeAOT turns off.")]
    public static JsonSerializerOptions Build(JsonSerializerOptions options)
    {
        // System.Text.Json adds the reflection resolver by itself only while there is no other.
        var resolver = JsonTypeInfoResolver.Combine(
            options.TypeInfoResolver ??
            (JsonSerializer.IsReflectionEnabledByDefault ? new DefaultJsonTypeInfoResolver() : null),
            SdkJsonContext.Default);

        return new JsonSerializerOptions(options)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(new ValueTupleResolver(resolver), resolver)
        };
    }

    // System.Text.Json skips fields unless IncludeFields is on, and a value tuple has only fields.
    // Turning it on for every type would change what classes with public fields store.
    private sealed class ValueTupleResolver(IJsonTypeInfoResolver inner) : IJsonTypeInfoResolver
    {
        [UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "The element's metadata is resolved on the line before, so nothing is reflected over.")]
        [UnconditionalSuppressMessage("AOT", "IL3050",
            Justification = "The element's metadata is resolved on the line before, so no code is generated.")]
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (!type.IsValueType || !type.IsAssignableTo(typeof(ITuple)) ||
                inner.GetTypeInfo(type, options) is not { Kind: JsonTypeInfoKind.Object, Properties.Count: 0 } info)
                return null;

            var withFields = new JsonSerializerOptions(options) { IncludeFields = true, TypeInfoResolver = inner };
            var fields = withFields.GetTypeInfo(type).Properties;
            for (var i = 0; i < fields.Count; i++)
            {
                // From the eighth element on a tuple keeps its values in Rest, the last field. A
                // JsonSerializerContext lists those elements beside Rest, reflection does not.
                if (i >= 7 && i < fields.Count - 1)
                    continue;

                var field = fields[i];
                _ = options.GetTypeInfo(field.PropertyType);
                var property = info.CreateJsonPropertyInfo(field.PropertyType, field.Name);
                property.Get = field.Get;
                property.Set = field.Set;
                info.Properties.Add(property);
            }

            return info;
        }
    }
}

/// <summary>
///     The types the SDK stores itself, such as the time of <c>Now</c>, and the simple types a
///     handler, a run or a state key usually has. A user's <see cref="JsonSerializerContext" /> need
///     not list them.
/// </summary>
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Uri))]
[JsonSerializable(typeof(Version))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(char?))]
[JsonSerializable(typeof(sbyte?))]
[JsonSerializable(typeof(byte?))]
[JsonSerializable(typeof(short?))]
[JsonSerializable(typeof(ushort?))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(uint?))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(ulong?))]
[JsonSerializable(typeof(float?))]
[JsonSerializable(typeof(double?))]
[JsonSerializable(typeof(decimal?))]
[JsonSerializable(typeof(Guid?))]
[JsonSerializable(typeof(DateTime?))]
[JsonSerializable(typeof(DateTimeOffset?))]
[JsonSerializable(typeof(DateOnly?))]
[JsonSerializable(typeof(TimeOnly?))]
[JsonSerializable(typeof(TimeSpan?))]
internal sealed partial class SdkJsonContext : JsonSerializerContext;
