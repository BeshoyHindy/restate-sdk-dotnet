# Errors

Restate retries every invocation until it succeeds or fails for good. Your exception decides which.

| The handler throws | What happens |
|---|---|
| `TerminalException` | The invocation fails for good, and the caller gets the error |
| Any other exception | The attempt ends, and Restate starts another one after a pause |

By default Restate makes 70 attempts, with pauses that grow to a minute, and then pauses the invocation until you resume it. This SDK cannot set other rules for one service or handler. You can [change the defaults of the server](https://docs.restate.dev/guides/error-handling), or [limit the retries of a step](#limit-the-retries-of-a-step).

## Fail for good

Throw a `TerminalException` when another attempt cannot help: bad input, or a rule of your business. The code is an HTTP status, 500 if you leave it out.

```csharp
using Restate.Sdk;

[Service]
public class OrderService
{
    [Handler]
    public async Task<string> Place(Context ctx, int quantity)
    {
        if (quantity <= 0)
            throw new TerminalException("The quantity must be positive.", 400);

        return await ctx.Run("place order", () => $"{quantity} ordered");
    }
}
```

A handler that calls this one gets the same `TerminalException`. A program that calls it with the client gets a [`RestateIngressException`](client.md#errors).

When you catch errors in a handler, catch `TerminalException` only. Let the others pass, so that Restate can retry.

To go on when a step fails, give the step a [`RetryPolicy`](#limit-the-retries-of-a-step). It then ends with a `TerminalException`, and every later attempt gets the same one.

```csharp fragment
var http = new HttpClient();

string rates;
try
{
    rates = await ctx.Run("load rates", () => http.GetStringAsync("https://example.com/rates"), RetryPolicy.FixedAttempts(3));
}
catch (TerminalException)
{
    rates = await ctx.Run("read old rates", () => File.ReadAllTextAsync("rates.json"));
}
```

Do not catch the `HttpRequestException` of a step without a policy instead. The next attempt runs that step again. If it works then, the handler takes another path, and the invocation fails on every attempt with error 570, a journal mismatch.

## Input that cannot be read

When the SDK cannot turn the input into the parameter of the handler, the invocation fails with code 400, and your handler does not run. The caller learns what is wrong, for example:

```text
Failed to deserialize input: required properties are missing: 'name', 'age'
```

These inputs cannot be read:

- A body that is not JSON, has text after the JSON value, or does not fit the type.
- An empty body or `null`, unless the parameter is [nullable or has a default value](service-types.md#input-that-can-be-left-out).
- A value that a converter or constructor of yours refuses with a `JsonException`, a `FormatException`, an `ArgumentException` or an `OverflowException`. Throw a `TerminalException` there to choose the message and the code yourself.

The message has nothing that the caller sent. The exception with all details is in your log, as a warning with event id 16.

Everything else is retried, so that a new version of your service repairs it: a `NotSupportedException` or an `InvalidOperationException`, for example for a type that is missing in your `JsonSerializerContext`, and any other exception of a converter or constructor, such as a `NullReferenceException`. The SDK also retries when an earlier attempt stored something in the journal, such as a step or a sleep, because that attempt could read the same input.

A mistake that makes the JSON not fit the type is not retried, because the SDK cannot tell it from a wrong request. Examples are a new `required` member, and an enum that callers send as text while your options expect a number. The invocations that wait at that moment fail, and that cannot be undone. So keep a type readable for older requests when you change it.

A caller can still block a key when the input type has a member that JSON cannot create, such as an interface without `[JsonDerivedType]`. Such a member throws a `NotSupportedException` only when the caller sends it. Put `[JsonIgnore]` on it.

## Limit the retries of a step

Without a policy, a step that throws ends the attempt, and Restate retries the handler. That includes a `RunAsync` in `AllSettled`, `Any` or `WaitAll`: they report only a `TerminalException`. With a `RetryPolicy`, the SDK repeats the step inside the attempt. When the policy is used up, `Run` throws a `TerminalException` with code 500, and later attempts get the same error from the journal.

```csharp fragment
var http = new HttpClient();

var page = await ctx.Run("load page", () => http.GetStringAsync("https://example.com"),
    new RetryPolicy
    {
        InitialDelay = TimeSpan.FromSeconds(1),
        ExponentiationFactor = 2,
        MaxDelay = TimeSpan.FromSeconds(30),
        MaxAttempts = 5,
        MaxDuration = TimeSpan.FromMinutes(5),
    });
```

`MaxAttempts` counts the first try. Without `MaxAttempts` and `MaxDuration` the step is repeated for ever. If you set no delays, the first pause is 100 milliseconds, and each one is twice as long as the one before, up to 5 seconds. `RetryPolicy.FixedAttempts(5)` sets the number only, and `RetryPolicy.None` allows one try.

**The policy starts from zero in each attempt.** Restate cuts an attempt off when a step takes longer than the [`InactivityTimeout` and the `AbortTimeout`](service-types.md#options-of-a-handler) together, 11 minutes by default. AWS Lambda does so when the function times out. A policy that needs more time than that never ends, so set a `MaxDuration` well below it.

A step that throws a `TerminalException` is never repeated.

## Undo steps

When a later step fails for good, undo the earlier ones. This pattern is also called compensation, or a saga.

```csharp
using Restate.Sdk;

[Service]
public class TripService(IBookingApi api)
{
    [Handler]
    public async Task Book(Context ctx, string trip)
    {
        var undo = new Stack<Func<ValueTask>>();
        try
        {
            var flight = ctx.Random.NextGuid();
            undo.Push(() => ctx.Run("cancel flight", () => api.CancelFlight(flight)));
            await ctx.Run("book flight", () => api.BookFlight(flight, trip));

            var hotel = ctx.Random.NextGuid();
            undo.Push(() => ctx.Run("cancel hotel", () => api.CancelHotel(hotel)));
            await ctx.Run("book hotel", () => api.BookHotel(hotel, trip), RetryPolicy.FixedAttempts(3));
        }
        catch (TerminalException)
        {
            while (undo.TryPop(out var step))
                await step();

            throw;
        }
    }
}

public interface IBookingApi
{
    Task BookFlight(Guid key, string trip);
    Task CancelFlight(Guid key);
    Task BookHotel(Guid key, string trip);
    Task CancelHotel(Guid key);
}
```

- **Make the key before the step.** A step can run twice, and the booking system then sees the same key and books once.
- **Add the undo step before the step.** A booking can succeed although its answer was lost. So cancelling a key that was never booked must do nothing.
- **Throw again** at the end, so that the caller hears of the failure.

## Cancel

You can cancel an invocation in the Restate UI, from another handler with `ctx.CancelInvocation(id)`, or with the [client](client.md#cancel). The next wait in the handler then throws a `TerminalException` with code 409, so the `catch` block above undoes the steps. `Any`, `AllSettled` and `WaitAll` throw it too, after their `RunAsync` futures have ended. Only `Any` still returns when one of those succeeds. Every later wait throws the same error. So does `Send`, although the message goes out, and so does a read of state that is not loaded yet. Use `Run` for the undo steps: it still works. A result that arrived before the cancellation still counts. A call, a sleep or a signal that ends after it throws the 409 on every attempt.

A step that is running is not interrupted: the handler learns of the cancellation when the step is done and it waits again.

`Run` is not a wait. So a cancelled handler that has only steps left ends as a success. To stop between two steps, put `await ctx.Sleep(TimeSpan.Zero)` there: after a cancellation it throws the 409. On AWS Lambda it costs an attempt.

If another handler undoes a step, start it with `_ = ctx.Send(...)`. The message goes out, and this form does not throw.

The handlers that yours has called are not cancelled: they go on. To cancel one too, start it with `Send` and pass the cancellation on.

```csharp fragment
var sent = await ctx.Send("PricingService", "Quote", new QuoteRequest("tenant-a", "widget", 2));
try
{
    var quote = await ctx.Attach<QuoteReply>(sent.InvocationId);
}
catch (TerminalException error) when (error.Code == 409)
{
    await ctx.CancelInvocation(sent.InvocationId);
    throw;
}
```

## Cleanup code

When Restate [suspends](durable-building-blocks.md#wait) an invocation, the wait throws, and the `catch` and `finally` blocks of your handler run although the work is not done. They cannot change the invocation: every operation of the context throws, `Run` does not call your code, and Restate ignores what the handler returns or throws. The blocks take effect in the attempt in which the work really ends.

```csharp fragment
await ctx.Run("take lock", () => Console.Out.WriteLineAsync("locked"));
try
{
    await ctx.Sleep(TimeSpan.FromHours(1));
    await ctx.Run("work", () => Console.Out.WriteLineAsync("done"), RetryPolicy.Default);
}
finally
{
    // Runs once, after the work.
    await ctx.Run("release lock", () => Console.Out.WriteLineAsync("released"));
}
```

Give every step in the `try` block a [`RetryPolicy`](#limit-the-retries-of-a-step), as above. A step without one that throws anything but a `TerminalException` ends the attempt, and these blocks take effect before the next attempt repeats the step. Here, the lock would be released before the work is done. If other operations follow the step in the `try` block, the invocation can then fail on every attempt with error 570, a journal mismatch.

Code in these blocks that is not in `Run` executes each time. So put everything that changes the outside world into `Run` there too, and catch `TerminalException`, not `Exception`.
