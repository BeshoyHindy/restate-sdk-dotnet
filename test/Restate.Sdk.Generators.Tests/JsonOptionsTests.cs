using System.Reflection;
using System.Text.Json;

namespace Restate.Sdk.Generators.Tests;

/// <summary>
///     The JSON options of the process. This test project has no services of its own, so no
///     generated code runs until a test loads some.
/// </summary>
public class JsonOptionsTests
{
    private static readonly object Value = new { FirstName = "a", Note = (string?)null };

    [Fact]
    public void Default_IsCamelCaseWithNulls()
    {
        Assert.Equal("""{"firstName":"a","note":null}""", Serialize());
    }

    [Fact]
    public void LoadingAnAssemblyWithServices_KeepsTheOptionsOfTheApp()
    {
        var original = JsonSerde.SerializerOptions;
        try
        {
            JsonSerde.Configure(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper });

            UseServiceOfAnotherAssembly();

            Assert.Equal("""{"FIRST_NAME":"a","NOTE":null}""", Serialize());
        }
        finally
        {
            JsonSerde.Configure(original);
        }
    }

    private static string Serialize()
    {
        return JsonSerializer.Serialize(Value, JsonSerde.SerializerOptions);
    }

    private static void UseServiceOfAnotherAssembly()
    {
        var (_, output, _) = GeneratorTestHelper.RunGenerator("""
            using Restate.Sdk;
            using System.Threading.Tasks;

            namespace Library;

            [Service]
            public class LibraryService
            {
                [Handler]
                public Task<string> Echo(Context ctx, string text) => Task.FromResult(text);
            }
            """);

        using var image = new MemoryStream();
        var result = output.Emit(image);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));

        var service = Assembly.Load(image.ToArray()).GetType("Library.LibraryService", true)!;
        Assert.NotNull(Activator.CreateInstance(service));
    }
}
