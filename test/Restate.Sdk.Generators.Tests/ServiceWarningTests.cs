using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Restate.Sdk.Generators.Tests;

/// <summary>Code that compiles and starts, but does something else than it seems to say.</summary>
public class ServiceWarningTests
{
    [Fact]
    public void HandlerThatIsNotPublic_IsReported()
    {
        Assert.Equal(
        [
            "RESTATE013: Restate does not know the handler 'Forgotten', because the method is not public. Make it public.",
            "RESTATE013: Restate does not know the handler 'Internal', because the method is not public. Make it public."
        ], Warnings("""
            [Service]
            public class Greeter
            {
                [Handler]
                public Task Greet(Context ctx) => Task.CompletedTask;

                [Handler]
                Task Forgotten(Context ctx) => Task.CompletedTask;

                [SharedHandler]
                internal Task Internal(Context ctx) => Task.CompletedTask;

                private Task Helper(Context ctx) => Task.CompletedTask;
            }
            """));
    }

    [Fact]
    public void HandlerOfABaseClass_IsReportedForEachService()
    {
        const string start = "RESTATE013: Restate does not know the handler ";
        Assert.Equal(
        [
            $"{start}'Health', because it is in 'HealthBase', a base class of 'Orders'. Add a method 'Health' with " +
            "[Handler] to 'Orders' that overrides or calls it.",
            $"{start}'Ping', because it is in 'PingBase', a base class of 'Orders'. Add a method 'Ping' with " +
            "[Handler] to 'Orders' that overrides or calls it."
        ], Warnings("""
            public abstract class PingBase
            {
                [Handler]
                public Task Ping(Context ctx) => Task.CompletedTask;
            }

            public abstract class HealthBase : PingBase
            {
                [Handler]
                public virtual Task Health(Context ctx) => Task.CompletedTask;

                public Task Helper(Context ctx) => Task.CompletedTask;
            }

            [Service]
            public class Orders : HealthBase
            {
                [Handler]
                public Task Place(Context ctx) => Task.CompletedTask;

                public override Task Health(Context ctx) => Task.CompletedTask;
            }

            [Service]
            public class Complete : HealthBase
            {
                [Handler]
                public override Task Health(Context ctx) => base.Health(ctx);

                [Handler(Name = "Ping")]
                public new Task Ping(Context ctx) => base.Ping(ctx);
            }
            """));
    }

    [Fact]
    public void HandlerOfABaseClassThatIsAService_IsNotReported()
    {
        Assert.Empty(Warnings("""
            [Service]
            public class Basic
            {
                [Handler]
                public Task Ping(Context ctx) => Task.CompletedTask;
            }

            [Service]
            public class Extended : Basic
            {
                [Handler]
                public Task Pong(Context ctx) => Task.CompletedTask;
            }
            """));
    }

    [Theory]
    [InlineData("24:00:00", "24 days", "24.00:00:00", "1.00:00:00", "hours")]
    [InlineData("48:12:30", "48 days", "48.12:30:00", "2.00:12:30", "hours")] // Days, hours and minutes.
    [InlineData(" 24:00:00 ", "24 days", "24.00:00:00", "1.00:00:00", "hours")]
    public void DurationThatIsReadAsDays_IsReported(
        string duration, string meaning, string days, string other, string unit)
    {
        string Expected(string owner, string option) =>
            $"RESTATE014: '{owner}' sets {option} to '{duration}', which is {meaning}. Write '{days}' for days, or " +
            $"'{other}' if you mean {unit}.";

        Assert.Equal([Expected("Run", "AbortTimeout"), Expected("Slow", "WorkflowRetention")], Warnings($$"""
            [Workflow(WorkflowRetention = "{{duration}}")]
            public class Slow
            {
                [Handler(AbortTimeout = "{{duration}}")]
                public Task Run(WorkflowContext ctx) => Task.CompletedTask;
            }
            """));
    }

    /// <summary>A timeout of days is unlikely, a retention of days is common.</summary>
    [Theory]
    [InlineData("30", "30 days", "30.00:00:00", "00:00:30")]
    [InlineData("1", "1 day", "1.00:00:00", "00:00:01")]
    public void NumberAlone_IsReportedForATimeoutOnly(string duration, string meaning, string days, string other)
    {
        Assert.Equal(
        [
            $"RESTATE014: 'Run' sets AbortTimeout to '{duration}', which is {meaning}. Write '{days}' for days, or " +
            $"'{other}' if you mean seconds."
        ], Warnings($$"""
            [Workflow(WorkflowRetention = "{{duration}}")]
            public class Slow
            {
                [Handler(AbortTimeout = "{{duration}}", JournalRetention = "{{duration}}")]
                public Task Run(WorkflowContext ctx) => Task.CompletedTask;
            }
            """));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("23:59:59")]
    [InlineData("1:30")]
    [InlineData("00:00:01.5")]
    [InlineData("7.00:00:00")]
    [InlineData("7.12:00")]
    [InlineData("7:00:00:00")]
    public void DurationThatIsClear_IsNotReported(string duration)
    {
        Assert.Empty(Warnings($$"""
            [Service]
            public class Slow
            {
                [Handler(InactivityTimeout = "{{duration}}", JournalRetention = "{{duration}}")]
                public Task Work(Context ctx) => Task.CompletedTask;
            }
            """));
    }

    [Fact]
    public void SecondHandlerOfAWorkflow_IsReported()
    {
        Assert.Equal(
        [
            "RESTATE015: Handler 'Status' of the workflow 'Signup' is a second [Handler]. Restate runs only one of them " +
            "per key, so a call after 'Run' gets error 409. Use [SharedHandler]."
        ], Warnings("""
            [Workflow]
            public class Signup
            {
                [Handler]
                public Task Run(WorkflowContext ctx) => Task.CompletedTask;

                [Handler]
                public Task Status(WorkflowContext ctx) => Task.CompletedTask;

                [SharedHandler]
                public Task Verify(SharedWorkflowContext ctx) => Task.CompletedTask;
            }

            [VirtualObject]
            public class Counter
            {
                [Handler]
                public Task Run(ObjectContext ctx) => Task.CompletedTask;

                [Handler]
                public Task Status(ObjectContext ctx) => Task.CompletedTask;
            }
            """));
    }

    [Fact]
    public void SharedRunOfAWorkflow_IsReported()
    {
        Assert.Equal(
        [
            "RESTATE015: Handler 'run' of the workflow 'Signup' is a [SharedHandler], so it can run more than once per " +
            "key. Use [Handler]."
        ], Warnings("""
            [Workflow]
            public class Signup
            {
                [SharedHandler(Name = "run")]
                public Task Start(SharedWorkflowContext ctx) => Task.CompletedTask;
            }
            """));
    }

    private static string[] Warnings(string source)
    {
        var (_, output, diagnostics) = GeneratorTestHelper.RunGenerator($"""
            using Restate.Sdk;
            using System.Threading.Tasks;

            namespace TestApp;

            {source}
            """);

        return output.GetDiagnostics().Concat(diagnostics)
            .Where(d => d.Severity >= DiagnosticSeverity.Warning)
            .Select(d => $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}")
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
