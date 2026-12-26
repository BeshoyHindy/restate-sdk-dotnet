using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Restate.Sdk.Internal.Serde;

namespace Restate.Sdk.Tests.Serde;

internal sealed class TupleNode
{
    public (int Weight, TupleNode? Next)? Edge { get; set; }
}

internal sealed class FieldAndProperty
{
    public string name = "field";
    public string Name { get; set; } = "property";
}

[JsonSerializable(typeof((int, string)))]
[JsonSerializable(typeof((int, int, int, int, int, int, int, int, string)))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class TupleJsonContext : JsonSerializerContext;

public class RestateJsonTests
{
    private const string NineElements =
        """{"item1":1,"item2":2,"item3":3,"item4":4,"item5":5,"item6":6,"item7":7,"rest":{"item1":8,"item2":"nine"}}""";

    public static TheoryData<string, JsonSerializerOptions> Options => new()
    {
        { "no resolver", new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase } },
        {
            "reflection", new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                TypeInfoResolver = new DefaultJsonTypeInfoResolver()
            }
        },
        { "the read-only options of a context", TupleJsonContext.Default.Options }
    };

    [Theory]
    [MemberData(nameof(Options))]
    public void ValueTuple_RoundTrips(string source, JsonSerializerOptions options)
    {
        _ = source;
        options = RestateJson.Build(options);

        var json = JsonSerializer.Serialize((42, "order"), options);

        Assert.Equal("""{"item1":42,"item2":"order"}""", json);
        Assert.Equal((42, "order"), JsonSerializer.Deserialize<(int, string)>(json, options));
    }

    [Theory]
    [MemberData(nameof(Options))]
    public void ValueTupleOfNine_HasOneFormWithAndWithoutReflection(string source, JsonSerializerOptions options)
    {
        _ = source;
        options = RestateJson.Build(options);
        var value = (1, 2, 3, 4, 5, 6, 7, 8, "nine");

        var read = JsonSerializer.Deserialize<(int, int, int, int, int, int, int, int, string)>(NineElements, options);

        Assert.Equal(value, read);
        Assert.Equal(NineElements, JsonSerializer.Serialize(value, options));
    }

    [Fact]
    public void ElementNames_FollowTheNamingPolicy()
    {
        Assert.Equal("""{"Item1":42,"Item2":"order"}""",
            JsonSerializer.Serialize((42, "order"), RestateJson.Build(JsonSerializerOptions.Default)));
    }

    [Fact]
    public void NestedValueTuples_KeepTheirElements()
    {
        var options = RestateJson.Build(JsonSerializerOptions.Default);

        Assert.Equal("""[{"Item1":{"Item1":1,"Item2":2},"Item2":null},null]""",
            JsonSerializer.Serialize(new List<((int, int), (int, int)?)?> { ((1, 2), null), null }, options));
    }

    [Fact]
    public void ValueTupleInATypeCycle_RoundTrips()
    {
        var options = RestateJson.Build(JsonSerializerOptions.Default);

        var json = JsonSerializer.Serialize(new TupleNode { Edge = (1, new TupleNode()) }, options);

        Assert.Equal("""{"Edge":{"Item1":1,"Item2":{"Edge":null}}}""", json);
        Assert.Equal(1, JsonSerializer.Deserialize<TupleNode>(json, options)!.Edge!.Value.Weight);
    }

    [Fact]
    public void FieldsOfOtherTypes_StayOut()
    {
        var options = RestateJson.Build(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        Assert.Equal("""{"name":"property"}""", JsonSerializer.Serialize(new FieldAndProperty(), options));
    }

    /// <summary>A user's context has no metadata for what the SDK itself stores, such as the time of Now.</summary>
    [Theory]
    [InlineData(typeof(DateTimeOffset), "\"2026-12-25T10:00:00+01:00\"")]
    [InlineData(typeof(bool), "true")]
    [InlineData(typeof(int?), "7")]
    [InlineData(typeof(int?), "null")]
    [InlineData(typeof(Guid), "\"1efc47f3-ca02-424a-a6c5-a1f61e4b879c\"")]
    [InlineData(typeof(string[]), """["a","b"]""")]
    [InlineData(typeof(sbyte?), "-5")]
    [InlineData(typeof(ushort?), "65535")]
    [InlineData(typeof(uint?), "4294967295")]
    [InlineData(typeof(ulong), "18446744073709551615")]
    [InlineData(typeof(ulong?), "null")]
    [InlineData(typeof(char?), "\"c\"")]
    [InlineData(typeof(Uri), "\"https://example.com/a?b=c\"")]
    [InlineData(typeof(Version), "\"1.2.3\"")]
    public void SimpleTypes_NeedNoMetadataInTheUsersContext(Type type, string json)
    {
        var options = RestateJson.Build(TupleJsonContext.Default.Options);

        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize(json, type, options), type, options));
    }

    [Fact]
    public void SimpleTypes_FollowTheUsersConverters()
    {
        var options = RestateJson.Build(new JsonSerializerOptions(TupleJsonContext.Default.Options)
        {
            Converters = { new YesNoConverter() }
        });

        Assert.Equal("\"yes\"", JsonSerializer.Serialize(true, options));
    }

    private sealed class YesNoConverter : JsonConverter<bool>
    {
        public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return reader.GetString() == "yes";
        }

        public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value ? "yes" : "no");
        }
    }
}
