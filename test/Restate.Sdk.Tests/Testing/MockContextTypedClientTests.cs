using Restate.Sdk.Testing;
using Restate.Sdk.Tests.Wire;

namespace Restate.Sdk.Tests.Testing;

/// <summary>The generated clients work on a mock, with the same setup and records as a call by name.</summary>
public class MockContextTypedClientTests
{
    [Fact]
    public async Task ServiceClient_ReturnsThePreparedResultAndRecordsTheCall()
    {
        var ctx = new MockContext();
        ctx.SetupCall("ScriptedService", "Run", "prepared");

        var result = await ctx.ServiceClient<IScriptedServiceClient>()
            .RunAsync("in", CallOptions.WithIdempotencyKey("order-1"));

        Assert.Equal("prepared", result);
        var call = Assert.Single(ctx.Calls);
        Assert.Equal(("ScriptedService", null, "Run", "in", "order-1"),
            (call.Service, call.Key, call.Handler, call.Request, call.IdempotencyKey));
    }

    [Fact]
    public async Task ServiceClient_FailsAsPrepared()
    {
        var ctx = new MockContext();
        ctx.SetupCallFailure("ScriptedService", "Run", new TerminalException("closed", 503));

        var results = await ctx.AllSettled(ctx.ServiceClient<IScriptedServiceClient>().RunFuture("in"));

        Assert.Equal("closed", results[0].Error?.Message);
    }

    [Fact]
    public async Task ObjectClient_AndWorkflowClient_CallTheirKey()
    {
        var ctx = new MockContext();
        ctx.SetupCall("ScriptedObject", "a", "Run", "first");
        ctx.SetupCall("ScriptedObject", "b", "Run", "second");

        // Both methods create the client the same way, so one generated client serves for the test.
        Assert.Equal("first", await ctx.ObjectClient<IScriptedObjectClient>("a").RunAsync("in"));
        Assert.Equal("second", await ctx.WorkflowClient<IScriptedObjectClient>("b").RunAsync("in"));
        Assert.Equal(["a", "b"], ctx.Calls.Select(call => call.Key));
    }

    [Fact]
    public async Task SendClients_RecordTheSendWithItsOptions()
    {
        var ctx = new MockContext();
        var delay = SendOptions.AfterDelay(TimeSpan.FromMinutes(5));

        await ctx.ServiceSendClient<IScriptedServiceSendClient>().RunSend("one");
        await ctx.ObjectSendClient<IScriptedObjectSendClient>("a", delay).RunSend("two");
        await ctx.WorkflowSendClient<IScriptedObjectSendClient>("b", delay).RunSend("three");

        Assert.Equal(
            [
                ("ScriptedService", null, "one", null),
                ("ScriptedObject", "a", "two", TimeSpan.FromMinutes(5)),
                ("ScriptedObject", "b", "three", (TimeSpan?)TimeSpan.FromMinutes(5))
            ],
            ctx.Sends.Select(send => (send.Service, send.Key, send.Request, send.Delay)));
    }

    [Fact]
    public async Task RegisterClient_WinsOverTheGeneratedClient()
    {
        var ctx = new MockContext();
        ctx.RegisterClient<IScriptedServiceSendClient>(new OwnClient());

        var handle = await ctx.ServiceSendClient<IScriptedServiceSendClient>().RunSend("in");

        Assert.Equal("own", handle.InvocationId);
        Assert.Empty(ctx.Sends);
    }

    [Fact]
    public void WithoutAGeneratedClient_TheErrorNamesTheClientAndRegisterClient()
    {
        var ctx = new MockContext();

        Action[] requests =
        [
            () => ctx.ServiceClient<IOtherClient>(),
            () => ctx.ObjectClient<IOtherClient>("key"),
            () => ctx.WorkflowClient<IOtherClient>("key"),
            () => ctx.ServiceSendClient<IOtherClient>(),
            () => ctx.ObjectSendClient<IOtherClient>("key"),
            () => ctx.WorkflowSendClient<IOtherClient>("key")
        ];

        Assert.All(requests, request =>
        {
            var error = Assert.Throws<NotSupportedException>(request);
            Assert.Contains(nameof(IOtherClient), error.Message, StringComparison.Ordinal);
            Assert.Contains("RegisterClient", error.Message, StringComparison.Ordinal);
        });
    }

    private interface IOtherClient;

    private sealed class OwnClient : IScriptedServiceSendClient
    {
        public ValueTask<InvocationHandle> RunSend(string request)
        {
            return new ValueTask<InvocationHandle>(new InvocationHandle("own"));
        }
    }
}
