using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Restate.Sdk.Generators.Tests;

public class ClientGeneratorTests
{
    [Fact]
    public void Service_GeneratesClientInterface()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class GreeterService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "GreeterServiceClient.g.cs");

        Assert.NotNull(generated);
        Assert.Contains("public interface IGreeterServiceClient", generated);
        Assert.Contains("public interface IGreeterServiceSendClient", generated);
        Assert.Contains("GreetAsync(", generated);
        Assert.Contains("GreetSend(", generated);
    }

    [Fact]
    public void VirtualObject_KeyBoundClient()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [VirtualObject]
                     public class CounterObject
                     {
                         [Handler]
                         public Task<int> Add(ObjectContext ctx, int delta) => Task.FromResult(delta);

                         [SharedHandler]
                         public Task<int> Get(SharedObjectContext ctx) => Task.FromResult(0);
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "CounterObjectClient.g.cs");

        Assert.NotNull(generated);
        // Key is stored in constructor, not per-method
        Assert.Contains("private readonly string _key;", generated);
        Assert.Contains("ICounterObjectClient", generated);
        Assert.Contains("ICounterObjectSendClient", generated);
        // Methods should NOT have key parameter
        Assert.Contains("AddAsync(int request)", generated);
        Assert.Contains("GetAsync()", generated);
    }

    [Fact]
    public void Workflow_GeneratesKeyBoundClient()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Workflow]
                     public class OrderWorkflow
                     {
                         [Handler]
                         public Task<string> Run(WorkflowContext ctx) => Task.FromResult("done");

                         [SharedHandler]
                         public Task<string> GetStatus(SharedWorkflowContext ctx) => Task.FromResult("pending");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "OrderWorkflowClient.g.cs");

        Assert.NotNull(generated);
        Assert.Contains("private readonly string _key;", generated);
        Assert.Contains("IOrderWorkflowClient", generated);
        Assert.Contains("IOrderWorkflowSendClient", generated);
    }

    [Fact]
    public void CustomName_UsesOverride()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service(Name = "MyGreeter")]
                     public class GreeterService
                     {
                         [Handler(Name = "SayHi")]
                         public Task<string> Greet(Context ctx) => Task.FromResult("Hi");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "GreeterServiceClient.g.cs");

        Assert.NotNull(generated);
        Assert.Contains("\"MyGreeter\"", generated);
        Assert.Contains("\"SayHi\"", generated);
        Assert.Contains("SayHiAsync", generated);
    }

    [Fact]
    public void VoidHandler_GeneratesValueTaskReturn()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class MyService
                     {
                         [Handler]
                         public Task DoWork(Context ctx) => Task.CompletedTask;
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "MyServiceClient.g.cs");

        Assert.NotNull(generated);
        Assert.Contains("ValueTask DoWorkAsync()", generated);
    }

    [Fact]
    public void NoServiceAttribute_GeneratesNothing()
    {
        var source = """
                     namespace TestApp;

                     public class RegularClass
                     {
                         public void DoSomething() { }
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var result = driver.GetRunResult();

        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void NoDiagnosticErrors()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class GreeterService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (_, output, diagnostics) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);

        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.Empty(errors);
    }

    [Fact]
    public void Implementation_DelegatesToContextCall()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class GreeterService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "GreeterServiceClient.g.cs");

        Assert.NotNull(generated);
        Assert.Contains("_context.Call<", generated);
        Assert.Contains("\"GreeterService\"", generated);
        Assert.Contains("\"Greet\"", generated);
    }

    [Fact]
    public void SendClient_DelegatesToContextSend()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class GreeterService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "GreeterServiceClient.g.cs");

        Assert.NotNull(generated);
        Assert.Contains("_context.Send(", generated);
        Assert.Contains("_options", generated);
    }

    [Fact]
    public void Diagnostic_MultipleInputParameters()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class BadService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name, int count) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.Contains(diagnostics, d => d.Id == "RESTATE001");
    }

    [Fact]
    public void Diagnostic_MissingContextParameter()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class BadService
                     {
                         [Handler]
                         public Task<string> Greet(string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        // RESTATE002 stays a warning and keeps its own id, separate from the IRunContext error.
        var diagnostic = Assert.Single(diagnostics, d => d.Id == "RESTATE002");
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.DoesNotContain(diagnostics, d => d.Id == "RESTATE005");
    }

    [Fact]
    public void NestedServiceClass_EmitsRESTATE003()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     public class Outer
                     {
                         [Service]
                         public class NestedService
                         {
                             [Handler]
                             public Task<string> Greet(Context ctx) => Task.FromResult("Hello");
                         }
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        // Nested classes emit RESTATE003 and no code is generated
        Assert.Contains(diagnostics, d => d.Id == "RESTATE003");
        Assert.Single(diagnostics);
    }

    [Fact]
    public void NonPublicServiceClass_EmitsRESTATE008()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     internal class InternalService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        // Non-public classes emit RESTATE008 and no code is generated
        Assert.Contains(diagnostics, d => d.Id == "RESTATE008");
        Assert.Single(diagnostics);
    }

    [Fact]
    public void AbstractServiceClass_EmitsRESTATE008()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public abstract class AbstractService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        // Abstract classes emit RESTATE008 and no code is generated
        Assert.Contains(diagnostics, d => d.Id == "RESTATE008");
        Assert.Single(diagnostics);
    }

    [Fact]
    public void Diagnostic_ValidService_NoDiagnostics()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class GoodService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Service_InterfaceContextParameter_MatchesClassEquivalent()
    {
        var withInterface = """
                            using Restate.Sdk;
                            using System.Threading.Tasks;

                            namespace TestApp;

                            [Service]
                            public class GreeterService
                            {
                                [Handler]
                                public Task<string> Greet(IContext ctx, string name) => Task.FromResult("Hello");
                            }
                            """;

        var withClass = withInterface.Replace("IContext ctx", "Context ctx", StringComparison.Ordinal);

        var (interfaceDriver, interfaceOutput, _) = GeneratorTestHelper.RunGenerator(withInterface);
        var (classDriver, classOutput, _) = GeneratorTestHelper.RunGenerator(withClass);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(interfaceOutput);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(classOutput);

        Assert.Empty(GeneratorTestHelper.GetGeneratorDiagnostics(interfaceDriver));

        var interfaceClient = GeneratorTestHelper.GetGeneratedSource(interfaceDriver, "GreeterServiceClient.g.cs");
        var classClient = GeneratorTestHelper.GetGeneratedSource(classDriver, "GreeterServiceClient.g.cs");
        Assert.Equal(classClient, interfaceClient);

        // The invoker casts the context to the declared parameter type; everything else matches.
        var interfaceInvoker = GeneratorTestHelper.GetGeneratedSource(interfaceDriver, "GreeterServiceInvokers.g.cs");
        var classInvoker = GeneratorTestHelper.GetGeneratedSource(classDriver, "GreeterServiceInvokers.g.cs");
        Assert.NotNull(interfaceInvoker);
        Assert.Contains("(global::Restate.Sdk.IContext)context", interfaceInvoker);
        Assert.Equal(
            classInvoker,
            interfaceInvoker.Replace("global::Restate.Sdk.IContext", "global::Restate.Sdk.Context",
                StringComparison.Ordinal));
    }

    [Fact]
    public void VirtualObject_InterfaceContextParameters_MatchClassEquivalent()
    {
        var withInterfaces = """
                             using Restate.Sdk;
                             using System.Threading.Tasks;

                             namespace TestApp;

                             [VirtualObject]
                             public class CounterObject
                             {
                                 [Handler]
                                 public Task<int> Add(IObjectContext ctx, int delta) => Task.FromResult(delta);

                                 [SharedHandler]
                                 public Task<int> Get(ISharedObjectContext ctx) => Task.FromResult(0);
                             }
                             """;

        var withClasses = withInterfaces
            .Replace("IObjectContext ctx", "ObjectContext ctx", StringComparison.Ordinal)
            .Replace("ISharedObjectContext ctx", "SharedObjectContext ctx", StringComparison.Ordinal);

        var (interfaceDriver, interfaceOutput, _) = GeneratorTestHelper.RunGenerator(withInterfaces);
        var (classDriver, classOutput, _) = GeneratorTestHelper.RunGenerator(withClasses);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(interfaceOutput);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(classOutput);

        Assert.Empty(GeneratorTestHelper.GetGeneratorDiagnostics(interfaceDriver));

        Assert.Equal(
            GeneratorTestHelper.GetGeneratedSource(classDriver, "CounterObjectClient.g.cs"),
            GeneratorTestHelper.GetGeneratedSource(interfaceDriver, "CounterObjectClient.g.cs"));

        var interfaceInvoker = GeneratorTestHelper.GetGeneratedSource(interfaceDriver, "CounterObjectInvokers.g.cs");
        Assert.NotNull(interfaceInvoker);
        Assert.Contains("(global::Restate.Sdk.IObjectContext)context", interfaceInvoker);
        Assert.Contains("(global::Restate.Sdk.ISharedObjectContext)context", interfaceInvoker);
    }

    [Fact]
    public void Handler_UnrelatedInterfaceParameter_EmitsRESTATE002()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     public interface INotAContext;

                     [Service]
                     public class BadService
                     {
                         [Handler]
                         public Task<string> Greet(INotAContext ctx) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.Contains(diagnostics, d => d.Id == "RESTATE002");
    }

    [Fact]
    public void Handler_ClassImplementingContextInterface_EmitsRESTATE002()
    {
        // The stub declares IContext in its base list only; the generator matches on the declared
        // parameter type, and the invoker cannot cast the runtime Context to a user class.
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     public abstract class UserContext : IContext;

                     [Service]
                     public class BadService
                     {
                         [Handler]
                         public Task<string> Greet(UserContext ctx) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.Contains(diagnostics, d => d.Id == "RESTATE002");

        // A cast the generated code cannot compile must not be emitted either.
        var invoker = GeneratorTestHelper.GetGeneratedSource(driver, "BadServiceInvokers.g.cs");
        Assert.NotNull(invoker);
        Assert.DoesNotContain("(global::TestApp.UserContext)context", invoker);
    }

    [Fact]
    public void Handler_UserInterfaceExtendingContextInterface_EmitsRESTATE002()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     public interface IUserContext : IContext;

                     [Service]
                     public class BadService
                     {
                         [Handler]
                         public Task<string> Greet(IUserContext ctx) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        // The invoker is handed a Restate.Sdk.Context, which never implements a user interface.
        Assert.Contains(diagnostics, d => d.Id == "RESTATE002");
    }

    [Fact]
    public void Handler_RunContextParameter_EmitsRESTATE005()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class BadService
                     {
                         [Handler]
                         public Task<string> Greet(IRunContext ctx) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);

        // A service whose only handler is skipped still generates without throwing.
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        var diagnostic = Assert.Single(diagnostics, d => d.Id == "RESTATE005");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("only valid inside", diagnostic.GetMessage(CultureInfo.InvariantCulture));

        // The missing-context warning no longer doubles up on the same handler.
        Assert.DoesNotContain(diagnostics, d => d.Id == "RESTATE002");
    }

    [Fact]
    public void Handler_RunContextParameter_IsSkippedAndSiblingHandlersGenerate()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class MixedService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");

                         [Handler]
                         public Task<string> Audit(IRunContext ctx) => Task.FromResult("audited");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);

        // Nothing is emitted for the IRunContext handler, so the generated invoker compiles.
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);

        var invoker = GeneratorTestHelper.GetGeneratedSource(driver, "MixedServiceInvokers.g.cs");
        Assert.NotNull(invoker);
        Assert.Contains("Greet(", invoker);
        Assert.DoesNotContain("Audit", invoker);

        var client = GeneratorTestHelper.GetGeneratedSource(driver, "MixedServiceClient.g.cs");
        Assert.NotNull(client);
        Assert.Contains("GreetAsync", client);
        Assert.DoesNotContain("Audit", client);

        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);
        var error = Assert.Single(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("RESTATE005", error.Id);
    }

    [Fact]
    public void Workflow_LowercaseRunHandler_NoRESTATE004()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Workflow]
                     public class OrderWorkflow
                     {
                         [Handler(Name = "run")]
                         public Task<string> Execute(WorkflowContext ctx) => Task.FromResult("done");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.DoesNotContain(diagnostics, d => d.Id == "RESTATE004");

        // The declared casing is the wire name and must survive untouched.
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "OrderWorkflowClient.g.cs");
        Assert.NotNull(generated);
        Assert.Contains("\"run\"", generated);
    }

    [Fact]
    public void Workflow_RunHandler_NoRESTATE004()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Workflow]
                     public class OrderWorkflow
                     {
                         [Handler]
                         public Task<string> Run(WorkflowContext ctx) => Task.FromResult("done");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.DoesNotContain(diagnostics, d => d.Id == "RESTATE004");
    }

    [Fact]
    public void Workflow_NoRunHandler_EmitsRESTATE004()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Workflow]
                     public class OrderWorkflow
                     {
                         [SharedHandler]
                         public Task<string> GetStatus(SharedWorkflowContext ctx) => Task.FromResult("pending");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.Contains(diagnostics, d => d.Id == "RESTATE004");
    }

    [Fact]
    public void Service_GeneratesFutureMethods()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class GreeterService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "GreeterServiceClient.g.cs");

        Assert.NotNull(generated);
        // Future method on interface
        Assert.Contains("IDurableFuture<string>", generated);
        Assert.Contains("GreetFuture(", generated);
        // Future method delegates to CallFuture
        Assert.Contains("CallFuture<", generated);
    }

    [Fact]
    public void VoidHandler_NoFutureMethod()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class MyService
                     {
                         [Handler]
                         public Task DoWork(Context ctx) => Task.CompletedTask;
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "MyServiceClient.g.cs");

        Assert.NotNull(generated);
        // Void handlers should NOT get Future methods
        Assert.DoesNotContain("DoWorkFuture", generated);
    }

    [Fact]
    public void VirtualObject_FutureMethod_UsesKey()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [VirtualObject]
                     public class CounterObject
                     {
                         [Handler]
                         public Task<int> Add(ObjectContext ctx, int delta) => Task.FromResult(delta);
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "CounterObjectClient.g.cs");

        Assert.NotNull(generated);
        Assert.Contains("AddFuture(", generated);
        // Future call should include _key
        Assert.Contains("_context.CallFuture<int>", generated);
    }

    [Fact]
    public void Diagnostic_InvalidTimeSpanFormat_EmitsRESTATE009()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class TimerService
                     {
                         [Handler(InactivityTimeout = "invalid")]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.Contains(diagnostics, d => d.Id == "RESTATE009");
    }

    [Theory]
    [InlineData("7 days", true)]
    [InlineData("7.00:00:00", false)]
    public void Diagnostic_WorkflowRetention_EmitsRESTATE009WhenInvalid(string retention, bool reported)
    {
        var source = $$"""
                       using Restate.Sdk;
                       using System.Threading.Tasks;

                       namespace TestApp;

                       [Workflow(WorkflowRetention = "{{retention}}")]
                       public class SignupWorkflow
                       {
                           [Handler]
                           public Task Run(WorkflowContext ctx) => Task.CompletedTask;
                       }
                       """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        if (!reported)
        {
            Assert.Empty(diagnostics);
            return;
        }

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("RESTATE009", diagnostic.Id);
        Assert.StartsWith("'SignupWorkflow' has an invalid TimeSpan value '7 days' for property 'WorkflowRetention'",
            diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-00:05:00", "en-US")]
    [InlineData("0:00:01,5", "en-US")]
    [InlineData("0:00:01,5", "de-DE")]
    public void Diagnostic_Duration_IsReportedInEveryLanguage(string duration, string culture)
    {
        var (driver, _) = RunWithDurations(duration, culture);

        var messages = GeneratorTestHelper.GetGeneratorDiagnostics(driver)
            .Select(d => $"{d.Id} {d.GetMessage(CultureInfo.InvariantCulture)}")
            .ToArray();

        Assert.Equal(DurationProperties.Length, messages.Length);
        foreach (var property in DurationProperties)
            Assert.Single(messages, m => m.StartsWith("RESTATE009", StringComparison.Ordinal) &&
                                         m.Contains($"'{duration}' for property '{property}'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("00:05:00", 300_000)]
    [InlineData("0:00:01.5", 1_500)]
    [InlineData("7.00:00:00", 604_800_000)]
    [InlineData("7", 604_800_000)]
    [InlineData("24:00:00", 2_073_600_000)] // TimeSpan reads this as 24 days.
    [InlineData("0", 0)]
    public void Duration_IsGeneratedAsMilliseconds(string duration, long milliseconds)
    {
        var (driver, output) = RunWithDurations(duration, "de-DE");

        Assert.DoesNotContain(GeneratorTestHelper.GetGeneratorDiagnostics(driver), d => d.Severity == DiagnosticSeverity.Error);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "ServiceDefinitions.g.cs");
        Assert.NotNull(generated);
        foreach (var property in DurationProperties)
            Assert.Contains($" {property}Ms = {milliseconds}L,", generated);
    }

    private static readonly string[] DurationProperties =
        ["InactivityTimeout", "AbortTimeout", "IdempotencyRetention", "JournalRetention", "WorkflowRetention"];

    private static (GeneratorDriver Driver, Compilation Output) RunWithDurations(string duration, string culture)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var (driver, output, _) = GeneratorTestHelper.RunGenerator($$"""
                using Restate.Sdk;
                using System.Threading.Tasks;

                namespace TestApp;

                [Workflow(WorkflowRetention = "{{duration}}")]
                public class SignupWorkflow
                {
                    [Handler(InactivityTimeout = "{{duration}}", AbortTimeout = "{{duration}}",
                        IdempotencyRetention = "{{duration}}", JournalRetention = "{{duration}}")]
                    public Task Run(WorkflowContext ctx) => Task.CompletedTask;
                }
                """);
            return (driver, output);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Diagnostic_ValidTimeSpanFormat_NoDiagnostics()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class TimerService
                     {
                         [Handler(InactivityTimeout = "00:05:00")]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Diagnostic_InvalidAbortTimeout_EmitsRESTATE009()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class TimerService
                     {
                         [Handler(AbortTimeout = "xyz")]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, _, _) = GeneratorTestHelper.RunGenerator(source);
        var diagnostics = GeneratorTestHelper.GetGeneratorDiagnostics(driver);

        Assert.Contains(diagnostics, d => d.Id == "RESTATE009");
    }

    [Fact]
    public void GeneratesCallOptionsOverloadsForCallAndFuture()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [VirtualObject]
                     public class CounterObject
                     {
                         [Handler]
                         public Task<int> Add(ObjectContext ctx, int delta) => Task.FromResult(delta);
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "CounterObjectClient.g.cs");

        Assert.NotNull(generated);
        // The options overloads let a generated client set a scope and limit key without
        // dropping to the untyped context API.
        Assert.Contains("AddAsync(int request, global::Restate.Sdk.CallOptions options)", generated);
        Assert.Contains("AddFuture(int request, global::Restate.Sdk.CallOptions options)", generated);
        Assert.Contains("_context.Call<int>(\"CounterObject\", _key, \"Add\", (object?)request, options);", generated);
        Assert.Contains("_context.CallFuture<int>(\"CounterObject\", _key, \"Add\", (object?)request, options);",
            generated);
    }

    [Fact]
    public void SendClientForwardsWholeSendOptions()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class GreeterService
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name) => Task.FromResult("Hello");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);
        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var generated = GeneratorTestHelper.GetGeneratedSource(driver, "GreeterServiceClient.g.cs");

        Assert.NotNull(generated);
        // The whole SendOptions goes through, so the scope and limit key reach the wire rather
        // than only the delay and idempotency key.
        Assert.Contains("_context.Send(\"GreeterService\", \"Greet\", (object?)request, _options ?? default);",
            generated);
    }

    /// <summary>
    ///     A client accepts null for a nullable input. A class that implements its interface, such as a fake in a
    ///     test, gets no new warning, whether it declares the input as nullable or not.
    /// </summary>
    [Fact]
    public void Client_AcceptsNullForANullableInput_WithoutWarnings()
    {
        var source = """
                     #nullable enable
                     using Restate.Sdk;
                     using System.Collections.Generic;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class FinderService
                     {
                         [Handler]
                         public Task<string> Find(Context ctx, string? name) => Task.FromResult("a");

                         [Handler]
                         public Task Store(Context ctx, List<string?>? names) => Task.CompletedTask;

                         [Handler]
                         public Task<string> Count(Context ctx, int? number) => Task.FromResult("a");

                         [Handler]
                         public async Task Call(Context ctx, string? name)
                         {
                             var client = ctx.ServiceClient<IFinderServiceClient>();
                             await client.FindAsync(null);
                             await client.FindAsync(name, CallOptions.WithIdempotencyKey("a"));
                             await client.FindFuture(name).GetResult();
                             await client.StoreAsync(new List<string>());
                             await client.StoreAsync(new List<string?>());
                             await client.CountAsync(null);
                             await ctx.ServiceSendClient<IFinderServiceSendClient>().FindSend(name);
                         }
                     }

                     public class OldFake : IFinderServiceSendClient
                     {
                         public ValueTask<InvocationHandle> FindSend(string request) => default;
                         public ValueTask<InvocationHandle> StoreSend(List<string> request) => default;
                         public ValueTask<InvocationHandle> CountSend(int? request) => default;
                         public ValueTask<InvocationHandle> CallSend(string request) => default;
                     }

                     public class NewFake : IFinderServiceSendClient
                     {
                         public ValueTask<InvocationHandle> FindSend(string? request) => default;
                         public ValueTask<InvocationHandle> StoreSend(List<string?>? request) => default;
                         public ValueTask<InvocationHandle> CountSend(int? request) => default;
                         public ValueTask<InvocationHandle> CallSend(string? request) => default;
                     }
                     """;

        var (_, output, _) = GeneratorTestHelper.RunGenerator(source);

        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString()));
    }

    /// <summary>A call without the argument would run the other method, so such a handler needs a value.</summary>
    [Fact]
    public void DefaultValue_IsNotUsed_WhenAnotherMethodHasTheSameName()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     public class GreeterBase
                     {
                         public virtual Task<string> Wave(Context ctx, int times = 1) => Task.FromResult("a");
                     }

                     [Service]
                     public class GreeterService : GreeterBase
                     {
                         [Handler]
                         public Task<string> Greet(Context ctx, string name = "World") => Task.FromResult(name);

                         public void Greet(Context ctx) { }

                         [Handler]
                         public override Task<string> Wave(Context ctx, int times = 2) => Task.FromResult("b");
                     }
                     """;

        var (driver, output, _) = GeneratorTestHelper.RunGenerator(source);

        GeneratorTestHelper.AssertGeneratedCodeCompiles(output);
        var definitions = GeneratorTestHelper.GetGeneratedSource(driver, "ServiceDefinitions.g.cs");
        Assert.Contains("typeof(int).ReadOptional", definitions, StringComparison.Ordinal);
        Assert.DoesNotContain("typeof(string).ReadOptional", definitions, StringComparison.Ordinal);
    }

    [Fact]
    public void Client_StillWarnsAboutNullForAnInputThatIsNotNullable()
    {
        var source = """
                     #nullable enable
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace TestApp;

                     [Service]
                     public class FinderService
                     {
                         [Handler]
                         public Task<string> Optional(Context ctx, string? name) => Task.FromResult("a");

                         [Handler]
                         public async Task<string> Find(Context ctx, string name) =>
                             await ctx.ServiceClient<IFinderServiceClient>().FindAsync(null);
                     }
                     """;

        var (_, output, _) = GeneratorTestHelper.RunGenerator(source);

        Assert.Equal("CS8625", Assert.Single(output.GetDiagnostics(), d => d.Severity >= DiagnosticSeverity.Warning).Id);
    }

    /// <summary>An exception in the generator is only a warning, and no service of the project gets any code.</summary>
    [Fact]
    public void NamesThatMakeTheSameOrAnInvalidFileName_StillGenerateEveryService()
    {
        var source = """
                     using Restate.Sdk;
                     using System.Threading.Tasks;

                     namespace My.@event.Services
                     {
                         [Service]
                         public class Escaped
                         {
                             [Handler]
                             public Task<string> Greet(Context ctx) => ctx.ServiceClient<Shop.IGreeterClient>().GreetAsync().AsTask();
                         }
                     }

                     namespace Shop
                     {
                         [Service]
                         public class Greeter
                         {
                             [Handler]
                             public Task<string> Greet(Context ctx) => Task.FromResult("a");
                         }

                         [Service]
                         public class greeter
                         {
                             [Handler]
                             public Task<string> Greet(Context ctx) => Task.FromResult("a");
                         }

                         [Service]
                         public class GREETER
                         {
                             [Handler]
                             public Task<string> Greet(Context ctx) => Task.FromResult("a");
                         }
                     }
                     """;

        var (driver, output, diagnostics) = GeneratorTestHelper.RunGenerator(source);

        Assert.Empty(diagnostics);
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()));
        var definitions = GeneratorTestHelper.GetGeneratedSource(driver, "ServiceDefinitions.g.cs");
        Assert.NotNull(definitions);
        foreach (var service in new[] { "My.@event.Services.Escaped", "Shop.Greeter", "Shop.greeter", "Shop.GREETER" })
            Assert.Contains($"Register<global::{service}>", definitions, StringComparison.Ordinal);
        Assert.NotNull(GeneratorTestHelper.GetGeneratedSource(driver, "My.event.Services.EscapedClient.g.cs"));
        Assert.NotNull(GeneratorTestHelper.GetGeneratedSource(driver, "Shop.GreeterClient.g.cs"));
    }
}
