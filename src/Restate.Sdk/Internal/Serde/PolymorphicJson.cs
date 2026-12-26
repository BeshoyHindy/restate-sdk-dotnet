using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Restate.Sdk.Internal.Serde;

/// <summary>
///     Decides whether to write the result of a handler as its declared type, so that the JSON has the
///     discriminator of <see cref="JsonDerivedTypeAttribute" />. System.Text.Json leaves it out for the type of
///     the value itself. Null means: write the value as its own type.
/// </summary>
internal static class PolymorphicJson
{
    /// <summary>The metadata of <paramref name="baseType" />, when it has a discriminator for the type.</summary>
    public static JsonTypeInfo? UseBase(Type baseType, Type type, JsonSerializerOptions options)
    {
        // An object, because a converter cannot write a discriminator, and a collection would change its form.
        return Resolve(type, options) is { Kind: JsonTypeInfoKind.Object } &&
               Resolve(baseType, options) is { } info && HasDiscriminator(info, type)
            ? info
            : null;
    }

    private static bool HasDiscriminator(JsonTypeInfo baseType, Type type)
    {
        var derivedTypes = baseType.PolymorphismOptions?.DerivedTypes;
        for (var i = 0; i < derivedTypes?.Count; i++)
            if (derivedTypes[i].DerivedType == type)
                return derivedTypes[i].TypeDiscriminator is not null;

        return false;
    }

    private static JsonTypeInfo? Resolve(Type type, JsonSerializerOptions options)
    {
        try
        {
            return options.TryGetTypeInfo(type, out var info) ? info : null;
        }
        // Attributes that contradict each other. The value can still be written as its own type.
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
