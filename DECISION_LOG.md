# Design Decision Log

This document records key design decisions for the Restate .NET SDK, including context,
alternatives considered, and rationale.

## 1. Abstract Classes over Interfaces for Handler Parameters

**Decision:** Handlers accept abstract class parameters (`Context`, `ObjectContext`, etc.) rather than interfaces.

**Context:** The Java and Go SDKs use interfaces for their context types. We initially considered the same approach for .NET.

**Rationale:**
- Abstract classes allow adding new methods without breaking existing implementations (interfaces require default interface methods, which have limitations in .NET)
- The `HttpContext` pattern from ASP.NET Core uses abstract classes for the same reason
- Mock contexts can subclass the abstract types directly
- Interfaces are still extracted (`IContext`, `IObjectContext`, etc.) for utility methods, type constraints, and documentation

**Alternatives:**
- Pure interfaces: rejected because adding methods would break user implementations
- Default interface methods: considered, but limited tooling support and cannot hold state

## 2. Interface Hierarchy (Additive, Non-Breaking)

**Decision:** Extract interfaces mirroring the abstract class hierarchy: `IContext` > `ISharedObjectContext` > `IObjectContext` / `ISharedWorkflowContext` > `IWorkflowContext`.

**Context:** Interfaces are valuable for utility methods (`void DoWork(IContext ctx)`), generic constraints, and API documentation, even though handlers use abstract class parameters.

**Rationale:**
- Enables Moq/NSubstitute mocking for helper methods and utilities
- Provides clean API documentation surface
- `IWorkflowContext` extends both `IObjectContext` and `ISharedWorkflowContext` via multiple interface inheritance
- Interfaces expose only durable execution primitives; implementation details (DurableRandom, DurableConsole, typed client methods) stay on the abstract class

## 3. BaseContext Visibility: `internal` Instead of `protected`

**Decision:** Changed `SharedObjectContext.BaseContext` from `protected Context?` to `internal Context`.

**Context:** The keyed context classes (ObjectContext, WorkflowContext, etc.) delegate all base operations to an inner `Context` instance. This property was originally `protected`, leaking implementation detail to external subclassers.

**Rationale:**
- `internal` hides the delegation pattern from the public API
- Mock contexts in `Restate.Sdk.Testing` still access it via `InternalsVisibleTo`
- Eliminates the nullable reference pattern (`BaseContext!`) by using `= null!` initializer
- Simpler than a `ContextOperations` helper class, which wouldn't reduce override declarations

## 4. Composition for Mock Context Deduplication

**Decision:** Use `MockContextHelper` (composition) rather than a shared base class for mock context deduplication.

**Context:** Four keyed mock contexts (MockObjectContext, MockSharedObjectContext, MockWorkflowContext, MockSharedWorkflowContext) had ~320 lines of duplicated delegation code.

**Rationale:**
- Mock contexts already inherit from abstract context classes (e.g., `MockObjectContext : ObjectContext`), so C# single inheritance prevents a shared mock base class
- `MockContextHelper` is an internal composition class that holds the inner `MockContext` and exposes shared setup methods
- Each keyed mock delegates to `_helper` for calls/sends/sleeps and to specialized stores for state/promises
- Reduced ~320 lines of duplication while maintaining the same public API

## 5. HandlerAttributeBase Extraction

**Decision:** Extract common properties from `[Handler]` and `[SharedHandler]` into abstract `HandlerAttributeBase`.

**Context:** Both handler attributes had 6 identical properties (Name, InactivityTimeout, AbortTimeout, IdempotencyRetention, JournalRetention, IngressPrivate).

**Rationale:**
- Eliminates property duplication — new handler options only need to be added once
- Source generator is unaffected: it matches concrete type names (`HandlerAttribute`, `SharedHandlerAttribute`) and reads properties via `NamedArguments`, which works with inherited properties
- Named `HandlerAttributeBase` (not `HandlerAttributeAttribute`) because it's a base for attributes, not an attribute itself

## 6. RunOptions Removal

**Decision:** Delete the `RunOptions` struct and remove the parameter from `Run()` overloads.

**Context:** `RunOptions` was an empty `readonly record struct` with zero properties. Investigation confirmed that `DefaultContext.Run()` completely ignores the options parameter — `InvocationStateMachine.WriteRunCommand()` accepts only a name string.

**Rationale:**
- Dead code in a pre-1.0 alpha — removing is better than keeping a misleading empty type
- If retry/retention options are needed later, they can be re-added when protocol support is wired through
- Clean API is more important than speculative future compatibility

## 7. Source Generator Hardening

**Decision:** Add `#pragma warning disable` to generated files, null checks in deserializers, and compile-time TimeSpan validation (RESTATE009).

**Rationale:**
- `#pragma warning disable` prevents user analyzer configurations from producing spurious warnings on generated code
- Null checks in deserializer lambdas provide clear error messages instead of NullReferenceExceptions
- RESTATE009 catches invalid TimeSpan strings (e.g., `[Handler(InactivityTimeout = "invalid")]`) at compile time rather than runtime

## 8. Deterministic Time in Mock Contexts

**Decision:** `MockContext.Now()` returns a configurable `CurrentTime` property (default: 2024-01-01T00:00:00Z) instead of `DateTimeOffset.UtcNow`.

**Rationale:**
- Tests that depend on time should be deterministic
- Users can set `ctx.CurrentTime = ...` to simulate specific timestamps
- Default is a fixed date to make test output predictable

## 9. .NET 10.0 Target Framework

**Decision:** Target `net10.0` exclusively (no multi-targeting).

**Context:** The SDK uses C# 14 features and .NET 10 APIs. Multi-targeting older frameworks would require conditional compilation and feature polyfills.

**Rationale:**
- Restate is a modern infrastructure platform — users are expected to use current .NET versions
- Single target simplifies the build, eliminates `#if` directives, and allows using the latest APIs
- .NET 10 is the current LTS release

## 10. Typed Client Registration for Testing

**Decision:** Add `RegisterClient<TClient>()` to mock contexts instead of auto-generating mock clients.

**Rationale:**
- Source-generated typed clients depend on internal context wiring that doesn't exist in mocks
- `RegisterClient<TClient>()` lets users provide hand-crafted or Moq-based client instances
- Without registration, client methods throw `NotSupportedException` with a helpful message
- Simple and explicit — no magic or auto-generation needed

## Comparison with Official SDKs

| Feature | Java | TypeScript | Go | Rust | Python | **.NET (this)** |
|---------|------|------------|-----|------|--------|-----------------|
| Context types | Interfaces | Classes | Interfaces | Traits | Classes | **Abstract classes + interfaces** |
| Code generation | Annotation processor | None | codegen CLI | Proc macros | None | **Roslyn source generator** |
| Testing | TestRestateRuntime | Mock utilities | Minimal | Minimal | Minimal | **Mock context classes** |
| Handler registration | Annotation scan | Manual | Manual | Attribute macros | Decorators | **Source generator + attributes** |
| State typing | StateKey | String keys | String keys | String keys | String keys | **StateKey\<T\>** |
| Protocol version | v5-v6 | v5-v6 | v5-v6 | v5-v6 | v5-v6 | **v5-v6** |

## 11. Suspension via Poison-on-EOF

**Decision:** When the input stream reaches EOF, `CompletionManager.Poison()` fails every pending durable wait with an internal `SuspensionException`; the handler unwinds naturally at exactly the awaits it is blocked on, and the SDK emits a `SuspensionMessage` listing the pending completion/signal ids and the built-in CANCEL signal (legacy fields on v5/v6 streams, `awaiting_on` on v7) without an `End` frame. The runtime resumes only for what is listed, so CANCEL is what lets a suspended invocation be cancelled.

**Context:** After input EOF no completion can ever arrive, so every pending wait is unresolvable. The same mechanism covers abnormal disconnects (reader faults poison the waits too, so handlers never leak).

**Alternatives:**
- Dedicated quiescence tracking integrated with the scheduler: rejected as complex and invasive
- Suspending on SDK-side inactivity timers: rejected — the server owns that decision via stream close

The v7 `awaiting_on` future is emitted as a flat FIRST_COMPLETED leaf: a spurious resume replays and re-suspends, but a wake is never missed. Precise combinator trees are a possible follow-up.

## 12. Vendored Verify-Only Ed25519 for Request Identity

**Decision:** Request identity verification vendors the public-domain Chaos.NaCl Ed25519 verification path (~1.2k lines, CC0, attribution kept) instead of taking a dependency. Signing exists only in tests (BouncyCastle as a test-only dependency). Correctness is anchored by RFC 8032 §7.1 test vectors.

**Context:** .NET 10 ships no standalone Ed25519.

**Alternatives:**
- BouncyCastle: rejected — ~10 MB dependency for one primitive
- NSec/libsodium: rejected — native binaries complicate Lambda deployment and trimming

## 13. Protocol V7 with V5 Minimum, One Proto for All Versions

**Decision:** The endpoint negotiates v5–v7 from the request content-type and varies suspension encoding by version. One vendored proto file serves all three versions by keeping the legacy `SuspensionMessage` fields alongside `awaiting_on` (documented divergence from upstream, which reserves them). Scopes/limit keys and the pause/fail error behavior are wired at the protocol layer without new public API until the semantics settle upstream.

## 14. Separate Restate.Sdk.Testing.Containers Package

**Decision:** The testcontainers harness ships as its own package so `Restate.Sdk.Testing` (mock contexts) stays dependency-free. The harness exposes `IAsyncDisposable` and documents an xunit `IAsyncLifetime` fixture instead of referencing xunit.

**Context:** Testcontainers transitively pulls Docker.DotNet and friends; mock-only consumers should not inherit that. Mirrors the Java SDK's separate testing artifact.

## 15. Repository Process: Trunk-Based with Checks-Only Protection

**Decision:** GitHub Flow with checks-only branch protection (required: Build & Test, Format Check, Integration Test, CodeQL; linear history; squash-only; applies to admins; no required review count while there is a single maintainer). Releases flow through release-please; conventional-commit PR titles are linted.

**Alternatives:**
- Classic GitFlow: rejected — ceremony without benefit for a single-maintainer pre-1.0 library
- Required reviews: deferred until a second maintainer exists (would block the solo maintainer's own PRs)

## 16. NuGet Audit Scoped to Direct Dependencies

**Decision:** `NuGetAuditMode` is `direct`. Advisories against packages the repo references directly still fail the build under `TreatWarningsAsErrors`; advisories that arrive through transitive dependencies do not. Transitive advisories are surfaced by GitHub's Dependabot alerts and resolved by the weekly Dependabot bumps.

**Context:** With the default `all` mode, an advisory on a package nobody in the repo references (SSH.NET via Testcontainers, Microsoft.Build.Tasks.Git via SourceLink) turned every build red until the intermediate package shipped a fix, including CodeQL's scheduled runs and clean local checkouts.

**Alternatives:**
- Keep `all` and demote NU1901-NU1904 to warnings: rejected — direct-dependency advisories would stop failing the build too
- Keep `all` as errors and bump promptly: rejected — a fix may not exist upstream for days or weeks, and main is red meanwhile

## 17. Journal Mismatch Is a Retryable Protocol Error (570)

**Decision:** A journal mismatch is reported to the runtime as an `ErrorMessage` with code 570 (`JOURNAL_MISMATCH`) and `RETRY` behavior, carrying the journal index in `related_command_index`; no `OutputCommand` is written. It is raised as an internal exception outside the `TerminalException` hierarchy, so handler code cannot catch it as a terminal failure, and it is also recorded on the state machine, so an attempt whose handler swallows it in a bare `catch (Exception)` still ends with the 570 error. The message names the operation the current handler issues ("expects") and the command the journal holds ("recorded"), never the other way round.

**Context:** The mismatch used to be a `TerminalException`, which the invocation handler turned into an `OutputCommand` failure. That made the invocation fail permanently for the usual cause of a mismatch — a deploy that changed handler code under in-flight invocations — and a saga's `catch (TerminalException)` compensation block swallowed it and kept running against a journal it no longer matched.

**Alternatives:**
- Keep the terminal failure: rejected — redeploying the handler code the journal was written by could no longer recover the invocation
- `PAUSE` behavior: rejected for now — V5 and V6 cannot express it, and `RETRY` already gives an operator time to redeploy; revisit alongside a deeper mismatch check

**Which fields a mismatch is detected on (added with the per-command comparison):** replay compares
the identifying fields of each command — `name` for Run and Sleep; service, handler, key, scope and
limit key for Call and OneWayCall; the key for state reads and writes and for promise commands; the
awakeable id; the target invocation of Attach, GetInvocationOutput and SendSignal, plus the signal
id. The set is the shared core's (`CommandMessageHeaderDiff` in `sdk-shared-core`
`src/service_protocol/messages.rs`) minus three groups. Request parameters and state values are not
compared, matching the shared core's `ignore_payload_equality` mode, because a payload that
serializes differently between attempts (dictionary order, a nested timestamp) is a far more common
source of false positives than of real divergence. Fields this SDK derives from the clock — a
sleep's wake-up time, a delayed send's invoke time — are not compared, because a correct replay at
another wall-clock time records a different value; the shared core ignores the same two. Completion
ids and notification indexes are not compared either: they are allocated by the SDK from the journal
position, so the kind and field checks already cover the divergence that would change them. The
idempotency key is left out because the handler supplies it and the SDK cannot tell a stable one
from a per-attempt one; it does not change which operation the call targets.

## 18. Scope and Limit Key Are Public API (amends #13)

**Decision:** The flow-control options are part of the public API: `CallOptions.Scope` /
`CallOptions.LimitKey` and `SendOptions.Scope` / `SendOptions.LimitKey` shipped in 0.3.0, on the
handler contexts and on the ingress client alike. A limit key set without a scope, and a scope or
limit key on a stream that negotiated below service protocol V7, are usage errors: both throw
`ArgumentException` at the call site rather than silently dropping the flow control the caller
asked for.

**Context:** #13 wired scopes and limit keys at the protocol layer "without new public API until
the semantics settle upstream". They have settled: restate-server 1.8 makes flow control generally
available and negotiates service protocol V7 by default, so the `scope` and `limit_key` fields of
`CallCommand` and `OneWayCallCommand` reach a default deployment. Keeping the options internal
would have left the feature unreachable from handler code. #13 stands as written for the
negotiation range and the single vendored proto; this entry amends only its last sentence.

## 19. Handlers Receive Their Context as an Explicit Parameter

**Decision:** Handlers take `Context`, `ObjectContext`, `WorkflowContext` or `IRunContext` as a parameter. That style is the primary and only documented model and is never deprecated. No ambient accessor is provided today; if one is added it is an injected `IRestateContextAccessor` (the `IHttpContextAccessor` shape, backed by `AsyncLocal`) that returns null outside a handler and is documented as a secondary path, not a replacement.

**Context:** The Java SDK 2.9 deprecated its `Context` parameter in favour of static `Restate.*` methods backed by a thread-local, so readers coming from Java expect the .NET SDK to follow. TypeScript, Go, Python and Rust still pass a context.

**Rationale:**
- The typed parameter gives compile-time safety per service type: a shared handler cannot write state, a plain service cannot read a key
- `MockContext` and its keyed variants test a handler without any runtime
- The source generator can diagnose a handler that takes the wrong context type; an ambient model hides that until runtime

**Alternatives:**
- Ambient context as the primary model: rejected; it hides the dependency from tests and loses the per-type compile-time check
- A static `RestateContext.Current`: rejected for the same testability reason, even as a secondary path

## 20. Cancellation Goes Through the Admin API

**Decision:** `RestateClient.Cancel` sends `PATCH {admin}/invocations/{id}/cancel` and requires `RestateClientOptions.AdminAddress`; without an admin address it throws `InvalidOperationException` rather than guessing a port.

**Context:** The client used to send `DELETE /restate/invocation/{id}` to the ingress. The ingress has never served a cancel route in any supported server version; the request was rejected with 400 against both 1.7 and 1.8.

**Rationale:**
- Cancellation is an operator action on the admin port in every Restate release; the sibling SDK clients that offer it also target the admin API
- An explicit admin address keeps the ingress client usable where only the ingress is reachable, and makes the extra network dependency visible in configuration

**Alternatives:**
- Mark `Cancel` obsolete and remove it: rejected; cancelling from application code is a real need in workflow orchestration
- Derive the admin address from the ingress address by swapping the port: rejected; deployments routinely expose the two on different hosts

## 21. Canonical Ingress Routes, with the Awakeable Segment Passed Verbatim

**Decision:** The ingress client uses only the `/restate/...` route family (`call`, `send`, `scope/{scope}/call|send`, `attach`, `output`, `lookup`). Service, key, handler, scope and invocation id segments are escaped exactly once with `Uri.EscapeDataString` when the path is built. The awakeable id in signal resolve and reject is interpolated unescaped.

**Context:** Restate 1.8 deprecates the per-service and `/restate/invocation/...` routes. The server url-decodes the key and scope segments but takes the awakeable segment as written and then base64-decodes it. The Java SDK emits awakeable ids with base64 padding, so every Java-minted id ends in `=`.

**Rationale:**
- Escaping the segments the server decodes makes reserved characters in keys and scopes round-trip
- Escaping the awakeable segment would turn `=` into `%3D`, which the server does not decode, so ids resolved fine before and would be rejected after; a segment the server never decodes must be passed through

**Alternatives:**
- Escape every segment uniformly: rejected because of the padded Java ids
- Restore `=` after escaping: rejected as a special case that documents the wrong rule

## 22. The Restate Image Is Pulled from docker.restate.dev

**Decision:** `docker-compose.yml`, the Testcontainers default image, the CI integration script, the guide and the pin test name `docker.restate.dev/restatedev/restate:<major.minor>`. The pin test still accepts `docker.io/restatedev/restate`.

**Context:** Since 1.8.0 the docs quickstart, the GitHub release notes and the upstream README pull from `docker.restate.dev`, a front for `ghcr.io/restatedev/restate`. Docker Hub still mirrors the same tags with identical digests.

**Rationale:**
- Following the registry the documentation names means a user copying a docs command and a user copying this repo's compose file get the same image
- Accepting Docker Hub keeps a dependency bump or a user override from failing the pin test for the wrong reason

**Alternatives:**
- Stay on Docker Hub until it is deprecated: rejected; the docs already moved, and the pin test is where a silent divergence would surface last

## 23. Signal Ids Are Not Escaped in Ingress Paths (clarifies #21)

**Decision:** Covered by entry 21; recorded separately so a search for "signal id" lands here. `ResolveSignal` and `RejectSignal` send the awakeable id as given, after only a null-or-empty check.

## 24. The Ingress Client Refuses Ids and Names That Change the Route (amends #21 and #23)

**Decision:** `ResolveSignal` and `RejectSignal` still send the id as given, but throw `ArgumentException` for an id with a character other than a letter, a digit, `-`, `_` or `=`. A service, key, handler, scope or invocation id that is exactly `.` or `..` throws too.

**Context:** An id that comes from outside, for example through a webhook, went into the path unchecked. `ResolveSignal("../call/Payments/Refund?x=", ...)` called the `Refund` handler. Escaping does not help for `.` and `..`: `Uri` removes `%2E%2E` as well. With the scope `..` a call ran without its scope and limit.

**Rationale:**
- Signal and awakeable ids are URL-safe base64, so no real id is refused, and padded ids still arrive unescaped
- A clear error before the request is safer than a call to another handler

**Alternatives:**
- Send the raw path with `UriCreationOptions.DangerousDisablePathAndQueryCanonicalization`: rejected; it reaches the key `..`, but a gateway that normalizes paths would still send the request elsewhere
- Escape the signal id: rejected for the reason in #21

## 25. Value Tuples Are Stored as Objects with Their Element Fields

**Decision:** A value tuple is written as `{"item1":42,"item2":"order"}`, in state, in the journal, in payloads and by `RestateClient`. The names follow the naming policy of the JSON options. From the eighth element on, the values are in a nested `rest` object. A resolver adds the fields for value tuples only. This form is stored, so it must stay readable.

**Context:** System.Text.Json leaves out fields, and a value tuple has nothing else, so every tuple was stored as `{}`.

**Alternatives:**
- `IncludeFields = true` for every type: rejected; stored values of classes would grow by their public fields, and a class with a field `name` beside a property `Name` would throw
- JSON arrays: rejected; they need one converter per arity, created at run time, which NativeAOT does not allow

## 26. A Cancel Has a Place among the Results

**Decision:** The built-in CANCEL signal is numbered on the clock that numbers delivered results. A result delivered before the cancel still resolves its wait. A wait whose result was delivered after the cancel fails with the 409, on the first attempt and on every replay. The completion of a `Run` counts wherever it stands, and a `Run` without one executes again. Only the first cancel counts. A cancel still fails every wait the handler makes after it.

**Context:** A resumed attempt reads the whole journal, the cancel included, before the handler starts. Without a position the cancel failed waits it had not failed at first, and missed waits it had. A race won before the cancel got another winner, and a call that finished after the cancel succeeded on the next attempt although the undo steps had run. Both ended in a journal mismatch that no retry repairs.

**Rationale:**
- The order of the journal is the only order that every attempt sees
- Undo steps are runs, and their results are recorded after the cancel, so a run cannot follow the rule for the other waits

**Alternatives:**
- Use the cancel up on the first wait it fails, as the shared core does: this needs the order as well, and it changes which operations work in undo steps, so it is a decision of its own

## 27. Cleanup Code Cannot Change a Suspended Attempt (amends #11)

**Decision:** Once a wait that cannot end in this attempt has thrown into the handler, the attempt suspends, whatever the handler returns or throws afterwards. For the rest of the attempt every context operation throws the `SuspensionException` again: no closure runs and nothing is written. A poisoned future that nobody awaits does not count, so a handler that needs no more results still completes. After a journal mismatch operations throw as well, and the attempt reports the mismatch. A cancelled invocation is not suspended, so its undo steps run.

**Context:** The unwind of #11 runs the `catch` and `finally` blocks of the handler. A `finally` released a lock before the work, a `catch (Exception)` returned its fallback as the final result or refunded a payment that went through later, and a state change in a `finally` was journaled at a place where no replay could find it.

**Rationale:**
- Handler code cannot be expected to know a control-flow exception of the SDK
- The next attempt runs the same blocks again, once the work has really ended

**Alternatives:**
- Leave the handler parked and never unwind it: rejected, because each suspended invocation would keep its memory
- Suspend as soon as the input closes: rejected, because the handler may need no further result

## 28. A RunAsync Is Journaled at the Call and Writes Nothing after the Attempt

**Decision:** `RunAsync` takes its completion id and writes its `RunCommand` when the handler calls it. The result follows when the closure ends. All frames of an attempt go through one lock, which refuses every frame after the last one. The result of a run gets its place among the delivered results at the moment it is written, so `Race` and `Any` rank runs by it.

**Context:** The command used to be written when the closure ended. A replay asks for runs in call order, so runs that ended in another order did not replay, or swapped results when they had the same name. Two runs that ended together wrote over each other. A run that ended after its attempt wrote into the response of another invocation, because the host uses the response writer again.

**Rationale:**
- The call order is the only order that every attempt has in common
- The write and the place of a result must be one step, or two runs can be journaled in the order in which `Race` did not see them

**Alternatives:**
- Wait for open runs before the attempt ends: rejected for now, because a handler that returns would then wait for work it did not ask for

A plain `Run` is still journaled when its closure has ended, because the handler does nothing else meanwhile. Against a call or a signal, a run is ranked by when this process saw the two results, and the server can record them the other way around when they arrive together.

## 29. The First Delivery to an Awakeable Counts

**Decision:** An awakeable, or an unnamed signal, keeps the first result the runtime delivers. Later deliveries are ignored. Named signals are unchanged.

**Context:** The server records every delivery, also a second one for the same awakeable. The handler acted on the first, but a later attempt read all of them before the handler started and handed out the last. An approval turned into a rejection, or the other way around.

**Rationale:**
- A handler makes one wait for each awakeable, and the first delivery is the one it can have acted on

**Alternatives:**
- Refuse the second delivery at the sender: not possible, because the ingress accepts it before the SDK sees it
