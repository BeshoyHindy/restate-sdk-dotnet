# Samples

Each folder is a complete program.

| Sample | Port | What it teaches |
|---|---|---|
| [Greeter](Greeter) | 9080 | A service: run a step and wait |
| [Counter](Counter) | 9081 | A virtual object: keep state for each key |
| [TicketReservation](TicketReservation) | 9082 | State for each key, a message with a delay, and a refund when a later step fails |
| [SignupWorkflow](SignupWorkflow) | 9084 | A workflow that waits for a person and shows its status meanwhile |
| [NativeAotGreeter](NativeAotGreeter) | 9085 | A service as a native program |
| [Saga](Saga) | 9086 | Undo the finished steps when a later step fails |
| [FanOut](FanOut) | 9087 | Run steps in parallel, take the first result, set a timeout |
| [NativeAotCounter](NativeAotCounter) | 9088 | A virtual object as a native program |
| [NativeAotSaga](NativeAotSaga) | 9089 | Undo steps in a native program |
| [ScopedClient](ScopedClient) | 9090 | Call from another program, and limit the calls of each tenant |

To run a sample, start Restate as step 1 of the [README](https://github.com/BeshoyHindy/restate-sdk-dotnet#run-your-first-service) says. Then start the sample in the root of the repository with `dotnet run --project samples/<name>`, and register its port. The samples below show the commands, and the answers you get from a new Restate server. `dotnet run` keeps its terminal busy, so use another terminal for `curl`.

## TicketReservation

```bash background
dotnet run --project samples/TicketReservation
```

```bash
curl localhost:9070/deployments -H 'content-type: application/json' -d '{"uri": "http://host.docker.internal:9082"}'
```

Reserve a ticket. A second reservation fails.

```bash
curl localhost:8080/restate/call/TicketObject/ticket-1/Reserve -H 'content-type: application/json' -d '{"userId": "alice"}'
```

```text
{"state":1,"reservedBy":"alice"}
```

```bash
curl localhost:8080/restate/call/TicketObject/ticket-1/Reserve -H 'content-type: application/json' -d '{"userId": "bob"}'
```

```text
{"code":409,"message":"Ticket is already reserved","source":"invocation"}
```

Pay for the ticket.

```bash
curl localhost:8080/restate/call/CheckoutService/Checkout -H 'content-type: application/json' -d '{"ticketId": "ticket-1", "userId": "alice", "price": 99.99}'
```

```text
{"orderId":"order-ticket-1","success":true}
```

## SignupWorkflow

```bash background
dotnet run --project samples/SignupWorkflow
```

```bash
curl localhost:9070/deployments -H 'content-type: application/json' -d '{"uri": "http://host.docker.internal:9084"}'
```

Start the workflow without waiting for its result, and ask for its status.

```bash
curl localhost:8080/restate/send/SignupWorkflow/alice/Run -H 'content-type: application/json' -d '{"email": "alice@example.com", "name": "Alice"}'
sleep 2
curl -X POST localhost:8080/restate/call/SignupWorkflow/alice/GetStatus
```

```text
"awaiting-verification"
```

Confirm the email address. The workflow goes on and finishes.

```bash
curl -X POST localhost:8080/restate/call/SignupWorkflow/alice/Verify
```

```text
"verified"
```

```bash
sleep 2
curl -X POST localhost:8080/restate/call/SignupWorkflow/alice/GetStatus
```

```text
"completed"
```

## ScopedClient

```bash background
dotnet run --project samples/ScopedClient
```

```bash
curl localhost:9070/deployments -H 'content-type: application/json' -d '{"uri": "http://host.docker.internal:9090"}'
```

The same program is also the client. It makes two calls that work and two that fail.

```bash
dotnet run --no-build --project samples/ScopedClient -- client
```

```text
scoped call: widget x2 = 500c
limited call: widget x4 = 1000c
unknown handler: status=404, source=ingress, code=404
  message: the service 'PricingService' exists, but the handler 'NoSuchHandler' was not found, check that the handler exists in the latest registered service version.
terminal failure in the handler: status=400, source=invocation, code=400
  message: Quantity must be positive.
```

## NativeAotGreeter

Publishing a native program needs the [tools for your system](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites).

```bash
dotnet publish samples/NativeAotGreeter -c Release -o artifacts/NativeAotGreeter
```

```bash background
./artifacts/NativeAotGreeter/NativeAotGreeter
```

```bash
curl localhost:9070/deployments -H 'content-type: application/json' -d '{"uri": "http://host.docker.internal:9085"}'
curl localhost:8080/restate/call/GreeterService/Greet -H 'content-type: application/json' -d '{"name": "Alice"}'
```

```text
{"message":"Hello, Alice! (served from NativeAOT)"}
```
