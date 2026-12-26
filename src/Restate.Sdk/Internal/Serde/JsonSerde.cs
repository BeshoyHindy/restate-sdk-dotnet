using System.Buffers;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Restate.Sdk.Internal.Serde;

// ReSharper disable once CheckNamespace — public API referenced by source-generated code as global::Restate.Sdk.JsonSerde
namespace Restate.Sdk
{
    /// <summary>
    ///     The <see cref="JsonSerializerOptions" /> for the values that every service in the process sends and stores.
    ///     Property names are camel case until the app calls <see cref="Configure" />, or passes a
    ///     <c>JsonSerializerContext</c> to <c>AddRestateGenerated</c>, which calls it.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
        Justification = "Default used only as fallback; source-generated context replaces it in AOT scenarios.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Default used only as fallback; source-generated context replaces it in AOT scenarios.")]
    public static class JsonSerde
    {
        private static JsonSerializerOptions _options =
            RestateJson.Build(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        /// <summary>Returns the configured <see cref="JsonSerializerOptions" /> used by the SDK.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static JsonSerializerOptions SerializerOptions => Volatile.Read(ref _options);

        /// <summary>
        ///     Replaces the options for every service in the process. The last call counts.
        ///     The SDK works on a copy, so later changes to <paramref name="options" /> have no effect.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static void Configure(JsonSerializerOptions options)
        {
            Volatile.Write(ref _options, RestateJson.Build(options));
        }
    }
}

namespace Restate.Sdk.Internal.Serde
{
    /// <summary>
    ///     Strongly-typed JSON serde using <see cref="System.Text.Json" />.
    ///     Supports both <see cref="JsonSerializerOptions" /> and <see cref="JsonTypeInfo{T}" /> for AOT.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
        Justification = "Reflection path is fallback only; AOT users provide JsonTypeInfo<T>.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Reflection path is fallback only; AOT users provide JsonTypeInfo<T>.")]
    internal sealed class JsonSerde<T> : ISerde<T>
    {
        public static readonly JsonSerde<T> Default = new(JsonSerializerOptions.Default);

        private static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true };

        private readonly JsonSerializerOptions? _options;
        private readonly JsonTypeInfo<T>? _typeInfo;

        public JsonSerde(JsonSerializerOptions options)
        {
            _options = options;
        }

        public JsonSerde(JsonTypeInfo<T> typeInfo)
        {
            _typeInfo = typeInfo;
        }

        public string ContentType => "application/json";

        public void Serialize(IBufferWriter<byte> writer, T value)
        {
            using var jsonWriter = new Utf8JsonWriter(writer, WriterOptions);
            if (_typeInfo is not null)
                JsonSerializer.Serialize(jsonWriter, value, _typeInfo);
            else
                JsonSerializer.Serialize(jsonWriter, value, _options ?? JsonSerializerOptions.Default);
        }

        public T Deserialize(ReadOnlySequence<byte> data)
        {
            if (data.IsEmpty)
                return default!;
            var reader = new Utf8JsonReader(data);
            if (_typeInfo is not null)
                return JsonSerializer.Deserialize(ref reader, _typeInfo)!;
            return JsonSerializer.Deserialize<T>(ref reader, _options ?? JsonSerializerOptions.Default)!;
        }
    }
}
