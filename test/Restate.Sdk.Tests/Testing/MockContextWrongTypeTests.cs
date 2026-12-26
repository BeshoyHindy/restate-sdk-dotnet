using Restate.Sdk.Testing;

namespace Restate.Sdk.Tests.Testing;

/// <summary>A value prepared with another type than the handler reads. The message says which one it is.</summary>
public class MockContextWrongTypeTests
{
    [Fact]
    public async Task State_NamesTheKeyAndBothTypes()
    {
        var ctx = new MockObjectContext();
        ctx.SetupState("count", 2);

        var error = await Assert.ThrowsAsync<InvalidCastException>(
            async () => await ctx.Get(new StateKey<long>("count")));

        Assert.Equal("The state 'count' was prepared or set as System.Int32, but is read as System.Int64. Use the same type.",
            error.Message);
        Assert.Equal(error.Message,
            Assert.Throws<InvalidCastException>(() => ctx.GetStateValue<long>("count")).Message);
    }

    [Fact]
    public async Task State_NamesTheTypesOfAList()
    {
        var ctx = new MockObjectContext();
        ctx.SetupState("items", "a".Split(','));

        var error = await Assert.ThrowsAsync<InvalidCastException>(
            async () => await ctx.Get(new StateKey<List<string>>("items")));

        Assert.Contains("as System.String[], but is read as System.Collections.Generic.List`1[System.String]", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task State_WithNullForAValueType_SaysSo()
    {
        var ctx = new MockObjectContext();
        ctx.SetupState<string?>("count", null);

        var error = await Assert.ThrowsAsync<InvalidCastException>(
            async () => await ctx.Get(new StateKey<int>("count")));

        Assert.Contains("as null, but is read as System.Int32", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task State_WithATypeThatFits_IsRead()
    {
        var ctx = new MockObjectContext();
        ctx.SetupState("count", 2);
        ctx.SetupState<string?>("name", null);

        Assert.Equal(2, await ctx.Get(new StateKey<int?>("count")));
        Assert.Null(await ctx.Get(new StateKey<string>("name")));
        Assert.Equal((DayOfWeek)2, await ctx.Get(new StateKey<DayOfWeek>("count")));
    }

    [Fact]
    public void Call_NamesTheHandlerAndBothTypes()
    {
        var ctx = new MockContext();
        ctx.SetupCall("Stock", "Count", 5);
        ctx.SetupCall("Shelf", "a", "Count", 5);

        var call = Assert.Throws<InvalidCastException>(() => { _ = ctx.Call<long>("Stock", "Count"); });
        var future = Assert.Throws<InvalidCastException>(() => { _ = ctx.CallFuture<long>("Shelf", "a", "Count"); });

        Assert.Equal("The result of 'Stock/Count' was prepared as System.Int32, but is read as System.Int64. Use the same type.",
            call.Message);
        Assert.Contains("'Shelf/a/Count'", future.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AwakeableAndSignals_NameThemselvesAndBothTypes()
    {
        var ctx = new MockContext();
        ctx.SetupAwakeable(5);
        ctx.SetupSignal("go", 5);
        ctx.SetupSignal(5);

        var awakeable = Assert.Throws<InvalidCastException>(() => { _ = ctx.Awakeable<long>(); });
        var named = Assert.Throws<InvalidCastException>(() => { _ = ctx.Signal<long>("go"); });
        var unnamed = Assert.Throws<InvalidCastException>(() => { _ = ctx.Signal<long>(); });

        Assert.Equal("The awakeable was prepared as System.Int32, but is read as System.Int64. Use the same type.",
            awakeable.Message);
        Assert.Contains("The signal 'go' was prepared as System.Int32", named.Message, StringComparison.Ordinal);
        Assert.Contains("The unnamed signal was prepared as System.Int32", unnamed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Promise_NamesItselfAndBothTypes()
    {
        var ctx = new MockWorkflowContext();
        var pending = ctx.Promise<long>("approved later").AsTask();
        ctx.ResolvePromise("approved later", 5);
        ctx.SetupPromise("approved", 5);

        InvalidCastException[] errors =
        [
            await Assert.ThrowsAsync<InvalidCastException>(async () => await ctx.Promise<long>("approved")),
            await Assert.ThrowsAsync<InvalidCastException>(async () => await ctx.PeekPromise<long>("approved")),
            Assert.Throws<InvalidCastException>(() => ctx.GetPromiseValue<long>("approved")),
            await Assert.ThrowsAsync<InvalidCastException>(() => pending)
        ];

        Assert.All(errors, error => Assert.Contains(
            "' was prepared or resolved as System.Int32, but is read as System.Int64. Use the same type.", error.Message,
            StringComparison.Ordinal));
        Assert.StartsWith("The promise 'approved'", errors[0].Message, StringComparison.Ordinal);
        Assert.StartsWith("The promise 'approved later'", errors[3].Message, StringComparison.Ordinal);
    }
}
