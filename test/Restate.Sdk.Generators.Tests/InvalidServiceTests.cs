using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Restate.Sdk.Generators.Tests;

/// <summary>What can never work is one error at the line of the user, and nothing in a generated file.</summary>
public class InvalidServiceTests
{
    [Fact]
    public void AsyncVoidHandler_IsAnError()
    {
        var error = Assert.Single(Errors("""
            [Service]
            public class Mailer
            {
                [Handler]
                public async void Fire(Context ctx) => await Task.Yield();

                [Handler]
                public void Log(Context ctx) { }

                [Handler]
                public async Task Wait(Context ctx) => await Task.Yield();
            }
            """));

        Assert.Equal(
            "RESTATE010: Handler 'Fire' is 'async void', so Restate cannot wait for it, and an exception in it ends the " +
            "process. Return a 'Task'.", error);
    }

    [Theory]
    [InlineData("Service", "Handler", "Context", "Context, IContext")]
    [InlineData("Service", "SharedHandler", "Context", "Context, IContext")]
    [InlineData("VirtualObject", "Handler", "ObjectContext",
        "Context, SharedObjectContext, ObjectContext, IContext, ISharedObjectContext, IObjectContext")]
    [InlineData("VirtualObject", "SharedHandler", "SharedObjectContext",
        "Context, SharedObjectContext, IContext, ISharedObjectContext")]
    [InlineData("Workflow", "Handler", "WorkflowContext",
        "Context, SharedObjectContext, ObjectContext, WorkflowContext, IContext, ISharedObjectContext, IObjectContext, " +
        "ISharedWorkflowContext, IWorkflowContext")]
    [InlineData("Workflow", "SharedHandler", "SharedWorkflowContext",
        "Context, SharedObjectContext, SharedWorkflowContext, IContext, ISharedObjectContext, ISharedWorkflowContext")]
    public void Context_HasToFitTheHandler(string service, string handler, string given, string fitting)
    {
        string[] contexts =
        [
            "Context", "SharedObjectContext", "ObjectContext", "SharedWorkflowContext", "WorkflowContext", "OwnContext",
            "IContext", "ISharedObjectContext", "IObjectContext", "ISharedWorkflowContext", "IWorkflowContext"
        ];
        foreach (var context in contexts)
        {
            var errors = Errors($$"""
                public abstract class OwnContext : Context;

                [{{service}}]
                public class Thing
                {
                    [{{handler}}]
                    public Task Run({{context}} ctx) => Task.CompletedTask;
                }
                """);

            if (fitting.Split(", ").Contains(context))
                Assert.Empty(errors);
            else
                Assert.Equal(
                    $"RESTATE011: Handler 'Run' takes the context '{context}', but a [{handler}] of a [{service}] gets " +
                    $"'{given}'. Change the parameter to '{given}'.",
                    Assert.Single(errors));
        }
    }

    // The patterns and the reserved names of Restate 1.8.2.
    [Theory]
    [InlineData("greeter", true, true)]
    [InlineData("_1", true, true)]
    [InlineData("a_B9", true, true)]
    [InlineData("a-b", true, false)]
    [InlineData("a.b", true, false)]
    [InlineData("a", true, true)]
    [InlineData("", false, false)]
    [InlineData("_", false, false)]
    [InlineData("__a", false, false)]
    [InlineData("1a", false, false)]
    [InlineData("-a", false, false)]
    [InlineData("my service", false, false)]
    [InlineData("a/b", false, false)]
    [InlineData("a\"b", false, false)]
    [InlineData("a\\", false, false)]
    [InlineData("a\nb", false, false)]
    [InlineData("a\n", false, false)]
    [InlineData("Größe", false, false)]
    [InlineData("restate", false, true)]
    [InlineData("RestateGreeter", false, true)]
    [InlineData("OpenApi", false, true)]
    [InlineData("openapi2", true, true)]
    [InlineData("arestate", true, true)]
    public void Name_FollowsTheRulesOfRestate(string name, bool validForService, bool validForHandler)
    {
        var literal = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(name, true);

        var service = Errors($$"""
            [Service(Name = {{literal}})]
            public class Thing
            {
                [Handler]
                public Task Work(Context ctx) => Task.CompletedTask;
            }
            """);
        var handler = Errors($$"""
            [VirtualObject]
            public class Thing
            {
                [Handler(Name = {{literal}})]
                public Task<string> Work(ObjectContext ctx, string text) => Task.FromResult(text);
            }
            """);

        Assert.Equal(validForService ? [] : ["RESTATE012"], service.Select(Id));
        Assert.Equal(validForHandler ? [] : ["RESTATE012"], handler.Select(Id));
    }

    [Fact]
    public void Name_ThatComesFromTheClassOrMethod_IsCheckedToo()
    {
        var errors = Errors("""
            [Service]
            public class Überweisung
            {
                [Handler]
                public Task Größe(Context ctx) => Task.CompletedTask;
            }

            [Service]
            public class RestateGreeter
            {
                [Handler(Name = "create-order")]
                public Task CreateOrder(Context ctx) => Task.CompletedTask;
            }
            """);

        Assert.Equal(
        [
            "RESTATE012: Restate refuses the name 'Größe' of a handler. Use the letters A to Z and a to z, digits and " +
            "'_', and start with a letter. Set it with 'Name' on the attribute.",
            "RESTATE012: Restate refuses the name 'RestateGreeter' of a service. It keeps 'openapi' and every name that " +
            "starts with 'restate' for itself. Set another one with 'Name' on the attribute.",
            "RESTATE012: Restate refuses the name 'create-order' of a handler. Use the letters A to Z and a to z, digits " +
            "and '_', and start with a letter. Set it with 'Name' on the attribute.",
            "RESTATE012: Restate refuses the name 'Überweisung' of a service. Use the letters A to Z and a to z, digits, " +
            "'.', '_' and '-', and start with a letter. Set it with 'Name' on the attribute."
        ], errors.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Error_CanBeTurnedOff_AndTheNameIsKept()
    {
        var (driver, output, _) = GeneratorTestHelper.RunGenerator("""
            using Restate.Sdk;
            using System.Threading.Tasks;

            #pragma warning disable RESTATE012
            [Service(Name = "restate_\"refused\"")]
            public class Refused
            {
                [Handler(Name = "create-order")]
                public Task CreateOrder(Context ctx) => Task.CompletedTask;
            }
            """);

        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var definitions = GeneratorTestHelper.GetGeneratedSource(driver, "ServiceDefinitions.g.cs");
        Assert.Contains("""Name = "restate_\"refused\"",""", definitions, StringComparison.Ordinal);
        Assert.Contains("""Name = "create-order",""", definitions, StringComparison.Ordinal);
        Assert.Contains("CreateOrderAsync()", GeneratorTestHelper.GetGeneratedSource(driver, "RefusedClient.g.cs"),
            StringComparison.Ordinal);
    }

    private static string Id(string error) => error[..error.IndexOf(':', StringComparison.Ordinal)];

    /// <summary>The errors of the build, those in generated files included.</summary>
    private static string[] Errors(string source)
    {
        var (_, output, diagnostics) = GeneratorTestHelper.RunGenerator($"""
            using Restate.Sdk;
            using System.Threading.Tasks;

            namespace TestApp;

            {source}
            """);

        return output.GetDiagnostics().Concat(diagnostics)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}")
            .ToArray();
    }
}
