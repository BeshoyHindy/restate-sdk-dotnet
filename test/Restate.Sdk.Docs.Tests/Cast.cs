// The types that several examples of the guide use without declaring them.

using Restate.Sdk;

namespace Cast;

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
    public Task SendEmail(Context ctx, EmailRequest request) => Task.CompletedTask;
}

[Service]
public class PricingService
{
    [Handler]
    public Task<QuoteReply> Quote(Context ctx, QuoteRequest request) =>
        Task.FromResult(new QuoteReply(request.Sku, request.Quantity, 500));
}

[VirtualObject]
public class CounterObject
{
    [Handler]
    public Task<int> Add(ObjectContext ctx, int delta) => Task.FromResult(delta);
}

[Workflow]
public class SignupWorkflow
{
    [Handler]
    public Task<bool> Run(WorkflowContext ctx, SignupRequest request) => Task.FromResult(true);
}
