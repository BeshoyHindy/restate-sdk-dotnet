# Getting started

This page starts where the [README](https://github.com/BeshoyHindy/restate-sdk-dotnet#run-your-first-service) ends: Restate runs in Docker, and your `Greeter` service is registered.

## See a retry

1. Replace the content of `Program.cs`. The handler draws a number in a step, and then fails.

   ```csharp
   using Restate.Sdk;
   using Restate.Sdk.Hosting;

   await RestateHost.CreateBuilder()
       .AddService<Greeter>()
       .Build()
       .RunAsync();

   [Service]
   public class Greeter
   {
       [Handler]
       public async Task<string> Greet(Context ctx, string name)
       {
           var number = await ctx.Run("draw number", () => Random.Shared.Next(1, 1000));
           Console.WriteLine($"The number is {number}");

           throw new InvalidOperationException("The printer is on fire.");
       }
   }
   ```

2. Press Ctrl+C in the terminal of the service and run `dotnet run` again.

3. Call the handler in the second terminal. `curl` waits, because Restate runs the handler again and again, with growing pauses.

   ```bash
   curl localhost:8080/restate/call/Greeter/Greet -H 'content-type: application/json' -d '"World"'
   ```

4. Look at the first terminal. Each attempt prints the same number. An attempt is one execution of the handler's code, and from the second attempt on `Run` returns the stored number. <http://localhost:9070> shows the invocation, its step and the error.

5. Repair the handler: replace the line with `throw` by this one, and restart the service.

   ```text
   return $"Hello, {name}! Your number is {number}.";
   ```

   `curl` gets its answer, with the number from the first attempt.

This gives you one rule. Code outside `Run` can run more than once, and it must take the same path each time. So put everything that reads the outside world or changes it into `Run`: HTTP calls, database queries, the current time.

A step can also run twice, if the process stops before Restate has stored its result. So give the systems you call an idempotency key. Take keys and new ids from `ctx.Random`, outside of `Run`: it returns the same values on each attempt. Do not create them in a step: see [Run a step](durable-building-blocks.md#run-a-step).

By default Restate pauses an invocation after 70 failed attempts, and you can resume it in the UI. To give the caller an error at once, throw a `TerminalException`. See [Errors](errors.md).

## Register again after a change

A new body for a handler needs a restart only. A new service, a new handler or another parameter type must also be registered again. `force` replaces what Restate knows about this address.

```bash
curl localhost:9070/deployments -H 'content-type: application/json' -d '{"uri": "http://host.docker.internal:9080", "force": true}'
```

Use `force` on your own computer only. In production, give each version its own address, so that invocations that have started can finish on the old code. On changed code, such an invocation can fail on every attempt with error 570, a journal mismatch. If the new code ends earlier, the invocation succeeds without the rest of the old work, and nothing reports it. Read [Versioning](https://docs.restate.dev/services/versioning) in the Restate documentation.

## Stop

Press Ctrl+C in the terminal of the service and run `docker stop restate`, which also deletes Restate's data.

## Next

- [Service types](service-types.md): choose between a service, a virtual object and a workflow.
- [Durable building blocks](durable-building-blocks.md): everything a handler can do through its context.
- [Hosting](hosting.md): add Restate to an ASP.NET Core app.
