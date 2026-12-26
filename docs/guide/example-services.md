# Services in the examples

The examples on the other pages use these types. To run one of them, put this code into a file of your project, such as `Services.cs`. Leave out a type that the example has itself.

```csharp
using Restate.Sdk;

public record EmailRequest(string To, string Subject, string Body);

public record QuoteRequest(string Tenant, string Sku, int Quantity);

public record QuoteReply(string Sku, int Quantity, int AmountCents);

public record SignupRequest(string Email, string Name);

[Service]
public class GreeterService
{
    [Handler]
    public Task<string> Greet(Context ctx, string name) => Task.FromResult($"Hello, {name}!");
}

[Service]
public class EmailService
{
    [Handler]
    public async Task SendEmail(Context ctx, EmailRequest request)
    {
        await ctx.Run("send email", () => Console.Out.WriteLineAsync($"To {request.To}: {request.Subject}"));
    }
}

[Service]
public class PricingService
{
    [Handler]
    public Task<QuoteReply> Quote(Context ctx, QuoteRequest request) =>
        Task.FromResult(new QuoteReply(request.Sku, request.Quantity, 500 * request.Quantity));
}

[VirtualObject]
public class CounterObject
{
    private static readonly StateKey<int> Count = new("count");

    [Handler]
    public async Task<int> Add(ObjectContext ctx, int delta)
    {
        var next = await ctx.Get(Count) + delta;
        ctx.Set(Count, next);
        return next;
    }
}

[Workflow]
public class SignupWorkflow
{
    [Handler]
    public async Task<bool> Run(WorkflowContext ctx, SignupRequest request)
    {
        await ctx.Run("send link", () => Console.Out.WriteLineAsync($"To {request.Email}: confirm your signup"));
        return true;
    }
}
```

Some examples call a service by its name only, such as `ReportService`. Put the name of one of your services there.
