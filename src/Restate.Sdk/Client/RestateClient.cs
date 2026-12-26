using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Serde;

namespace Restate.Sdk.Client;

/// <summary>
///     HTTP client for the Restate ingress API.
///     Use this to invoke Restate services from outside the Restate runtime.
///     <para>
///         Overloads without <see cref="JsonTypeInfo{T}" /> parameters use reflection-based JSON serialization
///         and are not compatible with Native AOT or trimming. For AOT applications, use the overloads that
///         accept <see cref="JsonTypeInfo{T}" /> from a source-generated <c>JsonSerializerContext</c>.
///     </para>
///     <para>
///         A handler that returns nothing, or null, has an empty result. Calls, <c>Attach</c> and
///         <c>GetOutput</c> return <see langword="null" /> for it. When the result type cannot be null,
///         such as <c>int</c>, they throw a <see cref="JsonException" />.
///     </para>
/// </summary>
public sealed class RestateClient : IDisposable
{
    private const string ReflectionJsonMessage =
        "This overload uses reflection-based JSON serialization. Use the JsonTypeInfo overload for Native AOT.";

    /// <summary>Response header carrying the Restate error source (restate-server 1.7.4 and newer).</summary>
    private const string ErrorSourceHeader = "x-restate-error-source";

    /// <summary>
    ///     Request header carrying the flow-control limit key. Matches sdk-go's ingress client,
    ///     which sends it as a header rather than the equivalent "limit-key" query parameter.
    /// </summary>
    private const string LimitKeyHeader = "x-restate-limit-key";

    /// <summary>
    ///     The ingress route that resolves an invocation target — a workflow, or an idempotent
    ///     invocation — to its invocation id (restate-server 1.7 and newer).
    /// </summary>
    private const string LookupPath = "/restate/lookup";

    /// <summary>The characters of an awakeable or signal id: URL-safe base64, with or without padding.</summary>
    private static readonly SearchValues<char> s_signalIdCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_=");

    /// <summary>
    ///     The options each set of user options turns into. Clients that share options share the
    ///     type metadata cached with them, so a client per request does not build it again.
    /// </summary>
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> s_preparedOptions = [];

    private static JsonSerializerOptions? s_reflectionJsonOptions;
    private readonly Uri? _adminAddress;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly RestateClientOptions? _options;
    private readonly JsonSerializerOptions? _reflectionJsonOptions;
    private readonly string? _scope;

    /// <summary>
    ///     Creates a new Restate ingress client pointing at the given base URL. It has no time limit:
    ///     a call or attach waits until the invocation ends or the caller's token is cancelled.
    /// </summary>
    /// <param name="baseUrl">
    ///     The Restate ingress URL (e.g., "http://localhost:8080"). A path on it is kept as a prefix.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="baseUrl" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="baseUrl" /> is not an http or https address.</exception>
    /// <exception cref="UriFormatException"><paramref name="baseUrl" /> is not a valid URI.</exception>
    public RestateClient(string baseUrl) : this(CreateBaseUri(baseUrl))
    {
    }

    /// <summary>
    ///     Creates a new Restate ingress client pointing at the given base URL. It has no time limit:
    ///     a call or attach waits until the invocation ends or the caller's token is cancelled.
    /// </summary>
    /// <param name="baseUrl">
    ///     The Restate ingress URL (e.g., "http://localhost:8080"). A path on it is kept as a prefix.
    /// </param>
    /// <param name="options">Options controlling reflection-based JSON serialization.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="baseUrl" /> or <paramref name="options" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="baseUrl" />, or the admin address in <paramref name="options" />, is not an http
    ///     or https address.
    /// </exception>
    /// <exception cref="UriFormatException"><paramref name="baseUrl" /> is not a valid URI.</exception>
    public RestateClient(string baseUrl, RestateClientOptions options) : this(CreateBaseUri(baseUrl), options)
    {
    }

    /// <summary>
    ///     Creates a new Restate ingress client pointing at the given base URL. It has no time limit:
    ///     a call or attach waits until the invocation ends or the caller's token is cancelled.
    /// </summary>
    /// <param name="baseUrl">
    ///     The Restate ingress URI (e.g., <c>http://localhost:8080</c>). A path on it is kept as a prefix.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="baseUrl" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="baseUrl" /> is not an http or https address.</exception>
    public RestateClient(Uri baseUrl)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        RequireHttp(baseUrl, "ingress", nameof(baseUrl));
        _http = IngressHttpClient.Create(baseUrl);
        _ownsClient = true;
    }

    /// <summary>
    ///     Creates a new Restate ingress client pointing at the given base URL. It has no time limit:
    ///     a call or attach waits until the invocation ends or the caller's token is cancelled.
    /// </summary>
    /// <param name="baseUrl">
    ///     The Restate ingress URI (e.g., <c>http://localhost:8080</c>). A path on it is kept as a prefix.
    /// </param>
    /// <param name="options">Options controlling reflection-based JSON serialization.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="baseUrl" /> or <paramref name="options" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="baseUrl" />, or the admin address in <paramref name="options" />, is not an http
    ///     or https address.
    /// </exception>
    public RestateClient(Uri baseUrl, RestateClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(options);
        RequireHttp(baseUrl, "ingress", nameof(baseUrl));
        if (options.AdminAddress is { } adminAddress)
            RequireHttp(adminAddress, "admin API", nameof(options));
        _http = IngressHttpClient.Create(baseUrl);
        _ownsClient = true;
        _options = options;
        _reflectionJsonOptions = options.CurrentJsonOptions;
        _adminAddress = options.AdminAddress;
    }

    /// <summary>
    ///     Creates a new Restate ingress client using an existing <see cref="HttpClient" />.
    ///     The caller retains ownership of the HttpClient, whose own settings apply. Its
    ///     <see cref="HttpClient.Timeout" />, 100 seconds by default, also ends a call or attach that
    ///     waits for a longer invocation.
    /// </summary>
    /// <param name="httpClient">
    ///     The HTTP client to use; its <see cref="HttpClient.BaseAddress" /> must point at the ingress. A
    ///     path on it is kept as a prefix.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="httpClient" /> is <see langword="null" />.</exception>
    [ActivatorUtilitiesConstructor] // AddHttpClient<RestateClient>() cannot choose between two that take an HttpClient.
    public RestateClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _http = httpClient;
        _ownsClient = false;
    }

    /// <summary>
    ///     Creates a new Restate ingress client using an existing <see cref="HttpClient" />.
    ///     The caller retains ownership of the HttpClient, whose own settings apply. Its
    ///     <see cref="HttpClient.Timeout" />, 100 seconds by default, also ends a call or attach that
    ///     waits for a longer invocation.
    /// </summary>
    /// <param name="httpClient">
    ///     The HTTP client to use; its <see cref="HttpClient.BaseAddress" /> must point at the ingress. A
    ///     path on it is kept as a prefix.
    /// </param>
    /// <param name="options">Options controlling reflection-based JSON serialization.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="httpClient" /> or <paramref name="options" /> is <see langword="null" />.
    /// </exception>
    public RestateClient(HttpClient httpClient, RestateClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        _http = httpClient;
        _ownsClient = false;
        _options = options;
        _reflectionJsonOptions = options.CurrentJsonOptions;
        _adminAddress = options.AdminAddress;
    }

    /// <summary>
    ///     Creates the derived client <see cref="WithScope" /> hands out: the same ingress, the
    ///     same admin API and the same JSON configuration, with one concurrency scope bound. It
    ///     shares the <see cref="HttpClient" /> of the client it came from without owning it, so
    ///     disposing the derived client leaves the original — and the connections it pools —
    ///     usable.
    /// </summary>
    private RestateClient(RestateClient source, string scope)
    {
        _http = source._http;
        _ownsClient = false;
        _options = source._options;
        _reflectionJsonOptions = source._reflectionJsonOptions;
        _adminAddress = source._adminAddress;
        _scope = scope;
    }

    /// <summary>
    ///     The concurrency scope bound by <see cref="WithScope" />, which every call, send and
    ///     lookup made through this client falls back to. Null on an unbound client.
    /// </summary>
    internal string? BoundScope => _scope;

    /// <summary>
    ///     Throws a <see cref="RestateIngressException" /> when the ingress returned a non-success
    ///     status or an error source, carrying everything the server reported about it: the
    ///     <c>x-restate-error-source</c> header and the <c>source</c>, <c>code</c> and
    ///     <c>message</c> fields of the JSON error body (restate-server 1.7.4 and newer).
    ///     Servers that report none of it still produce the exception, with nulls.
    ///     A handler can fail with a success code, such as <c>new TerminalException("...", 200)</c>, and
    ///     then only the header tells its failure from a result.
    ///     Nothing on this path throws on its own — a body that cannot be read or parsed must
    ///     never mask the failure it describes.
    /// </summary>
    private static async Task EnsureIngressSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var headerSource = response.Headers.TryGetValues(ErrorSourceHeader, out var values)
            ? values.FirstOrDefault()
            : null;
        if (response.IsSuccessStatusCode && headerSource is null)
            return;

        string? body = null;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Unreadable body (transport failure, bad encoding): report the status alone.
        }

        var (bodyMessage, bodySource, code) = ParseErrorBody(body);

        var message = bodyMessage
                      ?? (string.IsNullOrWhiteSpace(body)
                          ? $"The Restate ingress request failed with status {(int)response.StatusCode} ({response.StatusCode})."
                          : Shorten(body));

        throw new RestateIngressException(message, response.StatusCode, headerSource ?? bodySource, code);
    }

    /// <summary>
    ///     The start of a text that is not from Restate, such as the error page of a gateway. Programs log
    ///     the message of an exception, so its size must have a limit.
    /// </summary>
    private static string Shorten(string body)
    {
        const int limit = 2000;
        if (body.Length <= limit)
            return body;

        var end = char.IsHighSurrogate(body[limit - 1]) ? limit - 1 : limit;
        return $"{body.AsSpan(0, end)}... (the text has {body.Length} characters)";
    }

    /// <summary>
    ///     Reads <c>message</c>, <c>source</c> and <c>code</c> out of a JSON error body. Returns
    ///     nulls for anything absent, and for a body that is not JSON at all or is truncated.
    ///     Uses <see cref="JsonDocument" /> rather than a deserialized shape: it needs no
    ///     reflection (AOT-safe), and it reads <c>code</c> whether the server sends it as a JSON
    ///     string or a number instead of failing the whole parse.
    /// </summary>
    private static (string? Message, string? Source, string? Code) ParseErrorBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (null, null, null);

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (null, null, null);

            return (ReadText(document.RootElement, "message"),
                ReadText(document.RootElement, "source"),
                ReadText(document.RootElement, "code"));
        }
        catch (JsonException)
        {
            return (null, null, null);
        }

        static string? ReadText(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out var value))
                return null;

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null
            };
        }
    }

    /// <summary>
    ///     Refuses an address without <c>http://</c> or <c>https://</c>: .NET reads <c>localhost:8080</c> as
    ///     an address with the scheme <c>localhost</c>. Not for the <see cref="HttpClient" /> of the
    ///     caller, whose handlers can give another scheme a meaning, as service discovery does.
    /// </summary>
    private static void RequireHttp(Uri address, string name, string paramName)
    {
        if (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException(
                $"The address of the Restate {name} must start with http:// or https://.", paramName);
    }

    private static Uri CreateBaseUri(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrEmpty(baseUrl);
        return new Uri(baseUrl);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }

    /// <summary>
    ///     Lazily creates the reflection-based serializer options so that AOT applications
    ///     using only the <see cref="JsonTypeInfo{T}" /> overloads never touch the reflection resolver.
    ///     The benign race on first use produces equivalent instances.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    internal JsonSerializerOptions GetReflectionJsonOptions()
    {
        if (_reflectionJsonOptions is not null)
        {
            if (!_options!.AreUntouched(_reflectionJsonOptions))
                return s_preparedOptions.GetValue(_reflectionJsonOptions, PrepareUserOptions);

            // All clients with untouched defaults share the options below. A later change must fail here too.
            _reflectionJsonOptions.MakeReadOnly(populateMissingResolver: true);
        }

        return s_reflectionJsonOptions ??= CreateReflectionJsonOptions();

        [RequiresUnreferencedCode(ReflectionJsonMessage)]
        [RequiresDynamicCode(ReflectionJsonMessage)]
        static JsonSerializerOptions PrepareUserOptions(JsonSerializerOptions options)
        {
            // The client works on a copy, so a later change must fail instead of being ignored.
            options.MakeReadOnly(populateMissingResolver: true);
            return RestateJson.Build(options);
        }

        [RequiresUnreferencedCode(ReflectionJsonMessage)]
        [RequiresDynamicCode(ReflectionJsonMessage)]
        static JsonSerializerOptions CreateReflectionJsonOptions()
        {
            var options = RestateJson.Build(new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                TypeInfoResolver = new DefaultJsonTypeInfoResolver()
            });
            options.MakeReadOnly();
            return options;
        }
    }

    /// <summary>
    ///     Returns a client bound to the server-side concurrency scope <paramref name="scope" />:
    ///     every call, send and lookup it makes runs in that scope, instead of the scope being
    ///     passed on each one through <see cref="CallOptions.Scope" /> or
    ///     <see cref="SendOptions.Scope" />. A per-call scope still wins over the bound one, and a
    ///     per-call limit key narrows the bound scope — on a bound client it no longer needs a
    ///     per-call scope beside it.
    ///     <para>
    ///         The derived client shares this client's <see cref="HttpClient" /> but never owns it:
    ///         disposing the derived client leaves this one usable, and disposing this one still
    ///         releases the HttpClient when this client owns it.
    ///     </para>
    ///     <para>
    ///         Requires restate-server 1.7 or later, which serves the scoped ingress routes.
    ///     </para>
    /// </summary>
    /// <param name="scope">The name of the concurrency scope to bind.</param>
    /// <exception cref="ArgumentNullException"><paramref name="scope" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="scope" /> is empty.</exception>
    public RestateClient WithScope(string scope)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        return new RestateClient(this, scope);
    }

    /// <summary>Gets a service handle for invoking handlers on a stateless service.</summary>
    /// <param name="serviceName">The name of the service.</param>
    /// <exception cref="ArgumentNullException"><paramref name="serviceName" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="serviceName" /> is empty.</exception>
    public ServiceHandle Service(string serviceName)
    {
        return new ServiceHandle(this, serviceName, null);
    }

    /// <summary>Gets an object handle for invoking handlers on a virtual object with the given key.</summary>
    /// <param name="serviceName">The name of the virtual object.</param>
    /// <param name="key">The virtual-object key — the object instance the handlers run on.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="serviceName" /> or <paramref name="key" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="serviceName" /> or <paramref name="key" /> is empty.
    /// </exception>
    public ServiceHandle VirtualObject(string serviceName, string key)
    {
        // The constructor reads a null key as "unkeyed", so a missing key is the factory's own error.
        ArgumentNullException.ThrowIfNull(key);
        return new ServiceHandle(this, serviceName, key);
    }

    /// <summary>Gets a workflow handle for invoking handlers on a workflow with the given key.</summary>
    /// <param name="serviceName">The name of the workflow service.</param>
    /// <param name="key">The workflow key — its id, one invocation per key.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="serviceName" /> or <paramref name="key" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="serviceName" /> or <paramref name="key" /> is empty.
    /// </exception>
    public ServiceHandle Workflow(string serviceName, string key)
    {
        // The constructor reads a null key as "unkeyed", so a missing key is the factory's own error.
        ArgumentNullException.ThrowIfNull(key);
        return new ServiceHandle(this, serviceName, key);
    }

    /// <summary>
    ///     Looks up the invocation of a workflow by its name and key, for a caller that did not
    ///     keep the invocation id: pass the returned invocation handle's
    ///     <see cref="InvocationHandle.InvocationId" /> to <see cref="Attach{TResponse}(string,CancellationToken)" />
    ///     or <see cref="GetOutput{TResponse}(string,CancellationToken)" />.
    ///     <para>
    ///         The ingress derives the id from the target rather than reading it from storage, so
    ///         the lookup answers whether or not that workflow key has ever been invoked: a handle
    ///         for a key with no invocation reports its absence on attach, as a
    ///         <see cref="RestateIngressException" /> with status 404, not here.
    ///     </para>
    ///     <para>
    ///         Requires restate-server 1.7 or later, which introduced the lookup route.
    ///     </para>
    /// </summary>
    /// <param name="workflowName">The name of the workflow service.</param>
    /// <param name="workflowKey">The workflow key — its id, one invocation per key.</param>
    /// <param name="scope">
    ///     The concurrency scope the workflow was invoked in, or null to use the scope bound by
    ///     <see cref="WithScope" /> — and no scope at all on an unbound client. A client bound with
    ///     <see cref="WithScope" /> therefore looks up only invocations made in that scope; use the
    ///     unbound client to look up an unscoped invocation.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="workflowName" /> or <paramref name="workflowKey" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="workflowName" /> or <paramref name="workflowKey" /> is empty.
    /// </exception>
    /// <exception cref="RestateIngressException">The ingress rejected the lookup.</exception>
    public async Task<InvocationHandle> LookupWorkflow(string workflowName, string workflowKey,
        string? scope = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(workflowName);
        ArgumentException.ThrowIfNullOrEmpty(workflowKey);

        var request = new WorkflowLookupRequest(workflowName, workflowKey, scope ?? _scope);
        using var content = JsonContent.Create(request, RestateClientJsonContext.Default.WorkflowLookupRequest);
        return await LookupAsync(content, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Looks up the invocation an idempotency key addresses on a handler, for a caller that did
    ///     not keep the invocation id: pass the returned invocation handle's
    ///     <see cref="InvocationHandle.InvocationId" /> to <see cref="Attach{TResponse}(string,CancellationToken)" />
    ///     or <see cref="GetOutput{TResponse}(string,CancellationToken)" />.
    ///     <para>
    ///         The ingress derives the id from the target rather than reading it from storage, so
    ///         the lookup answers whether or not that idempotency key has ever been used: a handle
    ///         for a key with no invocation reports its absence on attach, as a
    ///         <see cref="RestateIngressException" /> with status 404, not here.
    ///     </para>
    ///     <para>
    ///         Requires restate-server 1.7 or later, which introduced the lookup route.
    ///     </para>
    /// </summary>
    /// <param name="service">The name of the invoked service.</param>
    /// <param name="handler">The name of the invoked handler.</param>
    /// <param name="idempotencyKey">The idempotency key the invocation was submitted with.</param>
    /// <param name="key">The virtual-object or workflow key, or null for a stateless service.</param>
    /// <param name="scope">
    ///     The concurrency scope the invocation was made in, or null to use the scope bound by
    ///     <see cref="WithScope" /> — and no scope at all on an unbound client. A client bound with
    ///     <see cref="WithScope" /> therefore looks up only invocations made in that scope; use the
    ///     unbound client to look up an unscoped invocation.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="service" />, <paramref name="handler" /> or
    ///     <paramref name="idempotencyKey" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="service" />, <paramref name="handler" /> or
    ///     <paramref name="idempotencyKey" /> is empty, or <paramref name="idempotencyKey" /> has
    ///     spaces around it or is not printable ASCII.
    /// </exception>
    /// <exception cref="RestateIngressException">The ingress rejected the lookup.</exception>
    public async Task<InvocationHandle> LookupIdempotentInvocation(string service, string handler,
        string idempotencyKey, string? key = null, string? scope = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        ArgumentException.ThrowIfNullOrEmpty(handler);
        ArgumentNullException.ThrowIfNull(idempotencyKey);
        ValidateIdempotencyKey(idempotencyKey);

        var request = new IdempotentInvocationLookupRequest(service, handler, idempotencyKey, key, scope ?? _scope);
        using var content = JsonContent.Create(request,
            RestateClientJsonContext.Default.IdempotentInvocationLookupRequest);
        return await LookupAsync(content, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Posts a lookup body and reads the invocation id out of the response. Both the request
    ///     and the response are the client's own wire records, serialized through
    ///     <see cref="RestateClientJsonContext" />, so a lookup needs no
    ///     <see cref="JsonTypeInfo{T}" /> overload to stay Native AOT safe.
    /// </summary>
    private async Task<InvocationHandle> LookupAsync(HttpContent content, CancellationToken ct)
    {
        using var response = await _http.PostAsync(IngressUri(LookupPath), content, ct).ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);

        var body = await response.Content
            .ReadFromJsonAsync(RestateClientJsonContext.Default.LookupResponse, ct).ConfigureAwait(false);
        var invocationId = body?.InvocationId;
        if (string.IsNullOrWhiteSpace(invocationId))
            throw new JsonException("Restate ingress lookup response did not contain a non-empty invocationId.");

        return new InvocationHandle(invocationId);
    }

    /// <summary>
    ///     Attaches to a running invocation by ID and awaits its result.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="invocationId" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="invocationId" /> is empty.</exception>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    public async Task<TResponse> Attach<TResponse>(string invocationId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        using var response = await _http.GetAsync(AttachUri(invocationId), ct)
            .ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
        return await ReadResultAsync<TResponse>(response, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Attaches to a running invocation by ID and awaits its result.
    ///     AOT-safe: deserializes the response using the provided <see cref="JsonTypeInfo{T}" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="invocationId" /> or <paramref name="responseTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="invocationId" /> is empty.</exception>
    public async Task<TResponse> Attach<TResponse>(string invocationId, JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        ArgumentNullException.ThrowIfNull(responseTypeInfo);
        using var response = await _http.GetAsync(AttachUri(invocationId), ct)
            .ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
        return await ReadResultAsync(response, responseTypeInfo, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Gets the output of a completed invocation, or throws if not yet available.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="invocationId" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="invocationId" /> is empty.</exception>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    public async Task<TResponse> GetOutput<TResponse>(string invocationId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        using var response = await _http.GetAsync(OutputUri(invocationId), ct)
            .ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
        return await ReadResultAsync<TResponse>(response, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Gets the output of a completed invocation, or throws if not yet available.
    ///     AOT-safe: deserializes the response using the provided <see cref="JsonTypeInfo{T}" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="invocationId" /> or <paramref name="responseTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="invocationId" /> is empty.</exception>
    public async Task<TResponse> GetOutput<TResponse>(string invocationId, JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        ArgumentNullException.ThrowIfNull(responseTypeInfo);
        using var response = await _http.GetAsync(OutputUri(invocationId), ct)
            .ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
        return await ReadResultAsync(response, responseTypeInfo, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Cancels a running invocation by ID: the handler's pending operation fails with a
    ///     terminal error, so the invocation ends in failure rather than returning a result.
    ///     <para>
    ///         Cancellation is an admin API operation — the ingress has never served a cancel
    ///         route — so this requires <see cref="RestateClientOptions.AdminAddress" /> to be
    ///         configured, and sends <c>PATCH {admin}/invocations/{id}/cancel</c>, served by
    ///         restate-server 1.7 and later. The request goes through the same
    ///         <see cref="HttpClient" /> as the ingress requests, so any handler or default
    ///         header configured on it applies to it too.
    ///     </para>
    ///     <para>
    ///         The server accepts the request before the invocation has finished unwinding, and
    ///         rejects it for an invocation that has already completed. A non-success response
    ///         throws a <see cref="RestateIngressException" />, as for every other operation here.
    ///     </para>
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="invocationId" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="invocationId" /> is empty.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No <see cref="RestateClientOptions.AdminAddress" /> was configured.
    /// </exception>
    public async Task Cancel(string invocationId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        using var request = CreateRequest(HttpMethod.Patch, CancelUri(invocationId));
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Resolves a signal on a running invocation with a value.
    ///     <para>
    ///         <paramref name="signalId" /> is an awakeable id — the id an invocation hands out
    ///         for an unnamed signal, <c>ctx.Awakeable&lt;T&gt;().Id</c> — not an invocation id.
    ///         The ingress addresses signals by id only: a signal awaited by name can be resolved
    ///         from a handler (<c>InvocationHandle.ResolveSignal</c>) but has no ingress route.
    ///     </para>
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="signalId" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="signalId" /> is empty, or has a character other than a letter, a digit,
    ///     <c>-</c>, <c>_</c> or <c>=</c>, or <paramref name="value" /> is options or a token.
    /// </exception>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    public async Task ResolveSignal<T>(string signalId, T value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(signalId);
        MisplacedArgument.ValidateSignalValue(value);
        using var content = JsonContent.Create(value, options: GetReflectionJsonOptions());
        using var response = await _http.PostAsync(SignalUri(signalId, "resolve"), content, ct)
            .ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Resolves a signal on a running invocation with a value.
    ///     AOT-safe: serializes the value using the provided <see cref="JsonTypeInfo{T}" />.
    ///     <paramref name="signalId" /> is an awakeable id, as it is for the overload above.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="signalId" /> or <paramref name="valueTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="signalId" /> is empty, or has a character other than a letter, a digit,
    ///     <c>-</c>, <c>_</c> or <c>=</c>.
    /// </exception>
    public async Task ResolveSignal<T>(string signalId, T value, JsonTypeInfo<T> valueTypeInfo,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(signalId);
        ArgumentNullException.ThrowIfNull(valueTypeInfo);
        using var content = JsonContent.Create(value, valueTypeInfo);
        using var response = await _http.PostAsync(SignalUri(signalId, "resolve"), content, ct)
            .ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Rejects a signal on a running invocation: the handler awaiting it fails with a terminal
    ///     error carrying <paramref name="reason" />.
    ///     <para>
    ///         <paramref name="signalId" /> is an awakeable id — <c>ctx.Awakeable&lt;T&gt;().Id</c>
    ///         — not an invocation id. The ingress addresses signals by id only: a signal awaited
    ///         by name can be rejected from a handler (<c>InvocationHandle.RejectSignal</c>) but
    ///         has no ingress route.
    ///     </para>
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="signalId" /> or <paramref name="reason" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="signalId" /> is empty, or has a character other than a letter, a digit,
    ///     <c>-</c>, <c>_</c> or <c>=</c>.
    /// </exception>
    public async Task RejectSignal(string signalId, string reason, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(signalId);
        ArgumentNullException.ThrowIfNull(reason);

        // The reject endpoint takes the reason as the raw body, not JSON.
        using var content = new StringContent(reason, Encoding.UTF8, "text/plain");
        using var response = await _http.PostAsync(SignalUri(signalId, "reject"), content, ct)
            .ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
    }

    /// <summary>Reads a handler's result; <see langword="null" /> when the handler returned nothing.</summary>
    /// <exception cref="JsonException">
    ///     The body is not JSON for <typeparamref name="T" />, or it is empty and
    ///     <typeparamref name="T" /> cannot be null.
    /// </exception>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    private async Task<T> ReadResultAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        return IsEmpty(response)
            ? EmptyResult<T>()
            : (await response.Content.ReadFromJsonAsync<T>(GetReflectionJsonOptions(), ct).ConfigureAwait(false))!;
    }

    /// <inheritdoc cref="ReadResultAsync{T}(HttpResponseMessage,CancellationToken)" />
    private static async Task<T> ReadResultAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        return IsEmpty(response)
            ? EmptyResult<T>()
            : (await response.Content.ReadFromJsonAsync(typeInfo, ct).ConfigureAwait(false))!;
    }

    private static T EmptyResult<T>()
    {
        return default(T) is null
            ? default!
            : throw new JsonException($"The answer is empty, and {typeof(T).Name} cannot be null.");
    }

    /// <summary>
    ///     Whether the body is empty. The <see cref="HttpClient" /> has buffered it by now, so its
    ///     length is known even when the response does not state one.
    /// </summary>
    private static bool IsEmpty(HttpResponseMessage response)
    {
        return response.Content.Headers.ContentLength == 0;
    }

    /// <summary>
    ///     The ingress route for completing a signal by id, which the server serves under
    ///     <c>/restate/awakeables</c> for both signal ids and legacy awakeable ids. The id is put in
    ///     the path verbatim: the ingress never url-decodes this segment, and ids minted by other
    ///     SDKs end in base64 padding, which escaping would turn into <c>%3D</c>. An id with any
    ///     character that real ids do not have is refused, because it could address another route.
    /// </summary>
    private Uri SignalUri(string signalId, string verb)
    {
        if (signalId.AsSpan().ContainsAnyExcept(s_signalIdCharacters))
            throw new ArgumentException(
                "A signal id contains only letters, digits, '-', '_' and '='.", nameof(signalId));

        return IngressUri($"/restate/awakeables/{signalId}/{verb}");
    }

    /// <summary>The canonical route for attaching to an invocation by id.</summary>
    private Uri AttachUri(string invocationId)
    {
        return IngressUri($"/restate/attach/{EscapeSegment(invocationId, nameof(invocationId))}");
    }

    /// <summary>The canonical route for reading the output of an invocation by id.</summary>
    private Uri OutputUri(string invocationId)
    {
        return IngressUri($"/restate/output/{EscapeSegment(invocationId, nameof(invocationId))}");
    }

    /// <summary>
    ///     Escapes one segment of a path. Refuses <c>.</c> and <c>..</c>, which <see cref="Uri" />
    ///     removes from a path even when they are escaped, so that the request would reach another route.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="value" /> is a dot segment.</exception>
    internal static string EscapeSegment(string value, string paramName)
    {
        if (value is "." or "..")
            throw new ArgumentException($"'{value}' cannot be part of a request path.", paramName);

        return Uri.EscapeDataString(value);
    }

    /// <summary>
    ///     The admin API route for cancelling an invocation by id. restate-server 1.7 and later
    ///     serve it as <c>PATCH /invocations/{id}/cancel</c>; the older
    ///     <c>DELETE /invocations/{id}?mode=cancel</c> is deprecated there.
    /// </summary>
    /// <exception cref="InvalidOperationException">No admin address was configured.</exception>
    private Uri CancelUri(string invocationId)
    {
        if (_adminAddress is null)
            throw new InvalidOperationException(
                "Cancelling an invocation is an admin API operation, and this client has no admin address. " +
                $"Set {nameof(RestateClientOptions)}.{nameof(RestateClientOptions.AdminAddress)} " +
                "(the Restate admin API listens on port 9070 by default) and pass the options to the client.");

        return Append(_adminAddress, $"/invocations/{EscapeSegment(invocationId, nameof(invocationId))}/cancel");
    }

    /// <summary>The address of an ingress route.</summary>
    /// <exception cref="InvalidOperationException">The <see cref="HttpClient" /> has no base address.</exception>
    private Uri IngressUri(string route)
    {
        return Append(_http.BaseAddress ?? throw new InvalidOperationException(
            $"The {nameof(HttpClient)} has no {nameof(HttpClient.BaseAddress)}. Set it to the address of the Restate ingress."),
            route);
    }

    /// <summary>
    ///     Appends a route to an address, whose path is kept with or without a trailing slash.
    ///     <c>new Uri(address, route)</c> would replace that path, and so address the wrong route
    ///     behind a proxy that serves Restate under a path.
    /// </summary>
    private static Uri Append(Uri address, string route)
    {
        return new Uri(address.GetLeftPart(UriPartial.Path).TrimEnd('/') + route, UriKind.Absolute);
    }

    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    internal async Task<TResponse> CallAsync<TResponse>(string path, object? request, string? idempotencyKey,
        string? limitKey, CancellationToken ct)
    {
        using var httpRequest = CreateInvocationRequest(path, null, idempotencyKey, limitKey);
        if (request is not null)
            httpRequest.Content = JsonContent.Create(request, options: GetReflectionJsonOptions());

        using var response = await _http.SendAsync(httpRequest, ct).ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
        return await ReadResultAsync<TResponse>(response, ct).ConfigureAwait(false);
    }

    internal async Task<TResponse> CallAsync<TRequest, TResponse>(string path, TRequest? request,
        JsonTypeInfo<TRequest> requestTypeInfo, JsonTypeInfo<TResponse> responseTypeInfo, string? idempotencyKey,
        string? limitKey, CancellationToken ct)
    {
        using var httpRequest = CreateInvocationRequest(path, null, idempotencyKey, limitKey);
        if (request is not null)
            httpRequest.Content = JsonContent.Create(request, requestTypeInfo);

        using var response = await _http.SendAsync(httpRequest, ct).ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
        return await ReadResultAsync(response, responseTypeInfo, ct).ConfigureAwait(false);
    }

    internal async Task<TResponse> CallAsync<TResponse>(string path, JsonTypeInfo<TResponse> responseTypeInfo,
        string? idempotencyKey, string? limitKey, CancellationToken ct)
    {
        using var httpRequest = CreateInvocationRequest(path, null, idempotencyKey, limitKey);
        using var response = await _http.SendAsync(httpRequest, ct).ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);
        return await ReadResultAsync(response, responseTypeInfo, ct).ConfigureAwait(false);
    }

    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    internal async Task<string> SendAsync(string sendPath, object? request, TimeSpan? delay, string? idempotencyKey,
        string? limitKey, CancellationToken ct)
    {
        using var httpRequest = CreateInvocationRequest(sendPath, delay, idempotencyKey, limitKey);
        if (request is not null)
            httpRequest.Content = JsonContent.Create(request, options: GetReflectionJsonOptions());

        return await SendCoreAsync(httpRequest, ct).ConfigureAwait(false);
    }

    internal async Task<string> SendAsync<TRequest>(string sendPath, TRequest? request,
        JsonTypeInfo<TRequest> requestTypeInfo, TimeSpan? delay, string? idempotencyKey, string? limitKey,
        CancellationToken ct)
    {
        using var httpRequest = CreateInvocationRequest(sendPath, delay, idempotencyKey, limitKey);
        if (request is not null)
            httpRequest.Content = JsonContent.Create(request, requestTypeInfo);

        return await SendCoreAsync(httpRequest, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Builds the POST for a call or send. <paramref name="path" /> is already complete and
    ///     already escaped — the "call" or "send" verb, and the scope, are part of it (see
    ///     <see cref="ServiceHandle" />), so nothing here escapes it again.
    /// </summary>
    private HttpRequestMessage CreateInvocationRequest(string path, TimeSpan? delay, string? idempotencyKey,
        string? limitKey)
    {
        var url = path;
        if (delay is { } wait)
        {
            DelayEnd.ValidateClientDelay(wait);
            url = $"{path}?delay={wait.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)}ms";
        }

        var httpRequest = CreateRequest(HttpMethod.Post, IngressUri(url));
        if (idempotencyKey is not null)
        {
            ValidateIdempotencyKey(idempotencyKey);
            httpRequest.Headers.Add("idempotency-key", idempotencyKey);
        }

        if (limitKey is not null)
        {
            // HttpClient would report this as an HttpRequestException, which callers take for a lost connection.
            if (limitKey.AsSpan().ContainsAnyExceptInRange(' ', '~'))
                throw new ArgumentException("A limit key must be printable ASCII.", nameof(limitKey));
            httpRequest.Headers.Add(LimitKeyHeader, limitKey);
        }

        return httpRequest;
    }

    /// <summary>
    ///     Refuses a key that does not reach the server as given: a header loses the spaces around its
    ///     value and holds only ASCII. An empty key arrives, but makes unrelated calls share one result.
    ///     A lookup with such a key is refused too, because no call or send of this client can have used it.
    /// </summary>
    private static void ValidateIdempotencyKey(string idempotencyKey)
    {
        if (idempotencyKey.Length == 0 || idempotencyKey[0] == ' ' || idempotencyKey[^1] == ' ' ||
            idempotencyKey.AsSpan().ContainsAnyExceptInRange(' ', '~'))
            throw new ArgumentException(
                "An idempotency key must be printable ASCII, not empty, and without spaces around it.",
                nameof(idempotencyKey));
    }

    /// <summary>
    ///     Builds a request with empty content. When a connection closes before the answer,
    ///     <see cref="HttpClient" /> sends a request without content again, up to three times, and
    ///     each one would start another invocation or cancel once more. The HTTP version is set here,
    ///     because <c>SendAsync</c> does not apply the one of the <see cref="HttpClient" />.
    /// </summary>
    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        return new HttpRequestMessage(method, uri)
        {
            Content = new ByteArrayContent([]),
            Version = _http.DefaultRequestVersion,
            VersionPolicy = _http.DefaultVersionPolicy
        };
    }

    private async Task<string> SendCoreAsync(HttpRequestMessage httpRequest, CancellationToken ct)
    {
        using var response = await _http.SendAsync(httpRequest, ct).ConfigureAwait(false);
        await EnsureIngressSuccessAsync(response, ct).ConfigureAwait(false);

        // The ingress returns the invocation ID in the response body
        var body = await response.Content
            .ReadFromJsonAsync(RestateClientJsonContext.Default.SendResponse, ct).ConfigureAwait(false);
        var invocationId = body?.InvocationId;
        if (string.IsNullOrWhiteSpace(invocationId))
            throw new JsonException("Restate ingress send response did not contain a non-empty invocationId.");

        return invocationId;
    }
}

/// <summary>
///     Handle for invoking handlers on a specific service (optionally with a key).
/// </summary>
public readonly record struct ServiceHandle
{
    private const string ReflectionJsonMessage =
        "This overload uses reflection-based JSON serialization. Use the JsonTypeInfo overload for Native AOT.";

    private readonly RestateClient _client;
    private readonly string? _key;
    private readonly string _service;

    /// <summary>
    ///     Builds a handle for <paramref name="serviceName" />, addressing the instance named by
    ///     <paramref name="key" /> — <see langword="null" /> for a stateless service, which has no key.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="serviceName" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="serviceName" /> is empty, or <paramref name="key" /> is empty.
    /// </exception>
    internal ServiceHandle(RestateClient client, string serviceName, string? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(serviceName);
        // Null means unkeyed, which only the keyed factories can tell apart from a missing key;
        // empty is never addressable, so it is rejected wherever the handle is built.
        if (key is not null)
            ArgumentException.ThrowIfNullOrEmpty(key);

        _client = client;
        _service = serviceName;
        _key = key;
    }

    /// <summary>Calls a handler and returns the response.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="handler" /> is empty, or <paramref name="request" /> is options or a token.
    /// </exception>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    public Task<TResponse> Call<TResponse>(string handler, object? request = null, CancellationToken ct = default)
    {
        return Call<TResponse>(handler, request, default(CallOptions), ct);
    }

    /// <summary>
    ///     Calls a handler with call options (idempotency key, scope, limit key) and returns the
    ///     response.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="handler" /> is empty, <paramref name="request" /> is options or a token, or
    ///     <paramref name="options" /> carries a limit key without a scope.
    /// </exception>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    public Task<TResponse> Call<TResponse>(string handler, object? request, CallOptions options,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(handler);
        MisplacedArgument.ValidateClientRequest(request, "Call<T>");
        FlowControl.Validate(options.Scope ?? _client.BoundScope, options.LimitKey, nameof(options));
        return _client.CallAsync<TResponse>(BuildPath(handler, options.Scope, false), request,
            options.IdempotencyKey, options.LimitKey, ct);
    }

    /// <summary>
    ///     Calls a handler and returns the response.
    ///     AOT-safe: serializes the request and deserializes the response using the provided
    ///     <see cref="JsonTypeInfo{T}" /> instances.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="handler" />, <paramref name="requestTypeInfo" /> or
    ///     <paramref name="responseTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="handler" /> is empty.</exception>
    public Task<TResponse> Call<TRequest, TResponse>(string handler, TRequest? request,
        JsonTypeInfo<TRequest> requestTypeInfo, JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct = default)
    {
        return Call(handler, request, requestTypeInfo, responseTypeInfo, default(CallOptions), ct);
    }

    /// <summary>
    ///     Calls a handler with call options (idempotency key, scope, limit key) and returns the
    ///     response. AOT-safe: serializes the request and deserializes the response using the
    ///     provided <see cref="JsonTypeInfo{T}" /> instances.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="handler" />, <paramref name="requestTypeInfo" /> or
    ///     <paramref name="responseTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="handler" /> is empty, or <paramref name="options" /> carries a limit key
    ///     without a scope.
    /// </exception>
    public Task<TResponse> Call<TRequest, TResponse>(string handler, TRequest? request,
        JsonTypeInfo<TRequest> requestTypeInfo, JsonTypeInfo<TResponse> responseTypeInfo, CallOptions options,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(handler);
        ArgumentNullException.ThrowIfNull(requestTypeInfo);
        ArgumentNullException.ThrowIfNull(responseTypeInfo);
        FlowControl.Validate(options.Scope ?? _client.BoundScope, options.LimitKey, nameof(options));
        return _client.CallAsync(BuildPath(handler, options.Scope, false), request, requestTypeInfo,
            responseTypeInfo, options.IdempotencyKey, options.LimitKey, ct);
    }

    /// <summary>
    ///     Calls a handler that takes no request payload and returns the response.
    ///     AOT-safe: deserializes the response using the provided <see cref="JsonTypeInfo{T}" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="handler" /> or <paramref name="responseTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="handler" /> is empty.</exception>
    public Task<TResponse> Call<TResponse>(string handler, JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct = default)
    {
        return Call(handler, responseTypeInfo, default(CallOptions), ct);
    }

    /// <summary>
    ///     Calls a handler that takes no request payload, with call options (idempotency key,
    ///     scope, limit key). AOT-safe: deserializes the response using the provided
    ///     <see cref="JsonTypeInfo{T}" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="handler" /> or <paramref name="responseTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="handler" /> is empty, or <paramref name="options" /> carries a limit key
    ///     without a scope.
    /// </exception>
    public Task<TResponse> Call<TResponse>(string handler, JsonTypeInfo<TResponse> responseTypeInfo,
        CallOptions options, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(handler);
        // C# reads a null in the place of the request as this parameter.
        if (responseTypeInfo is null)
            throw new ArgumentNullException(nameof(responseTypeInfo),
                "To call a handler without an input, name the request: " +
                "Call<T>(handler, request: null, callOptions).");
        FlowControl.Validate(options.Scope ?? _client.BoundScope, options.LimitKey, nameof(options));
        return _client.CallAsync(BuildPath(handler, options.Scope, false), responseTypeInfo,
            options.IdempotencyKey, options.LimitKey, ct);
    }

    /// <summary>Sends a one-way invocation and returns the invocation ID.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="handler" /> is empty, or <paramref name="request" /> is options or a token.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The delay is negative, or ends after the year 9999.
    /// </exception>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    public Task<string> Send(string handler, object? request = null, TimeSpan? delay = null,
        string? idempotencyKey = null, CancellationToken ct = default)
    {
        return Send(handler, request, new SendOptions { Delay = delay, IdempotencyKey = idempotencyKey }, ct);
    }

    /// <summary>
    ///     Sends a one-way invocation with send options (delay, idempotency key, scope, limit key)
    ///     and returns the invocation ID.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="handler" /> is empty, <paramref name="request" /> is options or a token, or
    ///     <paramref name="options" /> carries a limit key without a scope.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The delay is negative, or ends after the year 9999.
    /// </exception>
    [RequiresUnreferencedCode(ReflectionJsonMessage)]
    [RequiresDynamicCode(ReflectionJsonMessage)]
    public Task<string> Send(string handler, object? request, SendOptions options, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(handler);
        MisplacedArgument.ValidateClientRequest(request, "Send");
        FlowControl.Validate(options.Scope ?? _client.BoundScope, options.LimitKey, nameof(options));
        return _client.SendAsync(BuildPath(handler, options.Scope, true), request, options.Delay,
            options.IdempotencyKey, options.LimitKey, ct);
    }

    /// <summary>
    ///     Sends a one-way invocation and returns the invocation ID.
    ///     AOT-safe: serializes the request using the provided <see cref="JsonTypeInfo{T}" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="handler" /> or <paramref name="requestTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="handler" /> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The delay is negative, or ends after the year 9999.
    /// </exception>
    public Task<string> Send<TRequest>(string handler, TRequest? request, JsonTypeInfo<TRequest> requestTypeInfo,
        TimeSpan? delay = null, string? idempotencyKey = null, CancellationToken ct = default)
    {
        return Send(handler, request, requestTypeInfo,
            new SendOptions { Delay = delay, IdempotencyKey = idempotencyKey }, ct);
    }

    /// <summary>
    ///     Sends a one-way invocation with send options (delay, idempotency key, scope, limit key)
    ///     and returns the invocation ID. AOT-safe: serializes the request using the provided
    ///     <see cref="JsonTypeInfo{T}" />.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="handler" /> or <paramref name="requestTypeInfo" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="handler" /> is empty, or <paramref name="options" /> carries a limit key
    ///     without a scope.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The delay is negative, or ends after the year 9999.
    /// </exception>
    public Task<string> Send<TRequest>(string handler, TRequest? request, JsonTypeInfo<TRequest> requestTypeInfo,
        SendOptions options, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(handler);
        ArgumentNullException.ThrowIfNull(requestTypeInfo);
        FlowControl.Validate(options.Scope ?? _client.BoundScope, options.LimitKey, nameof(options));
        return _client.SendAsync(BuildPath(handler, options.Scope, true), request, requestTypeInfo, options.Delay,
            options.IdempotencyKey, options.LimitKey, ct);
    }

    /// <summary>
    ///     Builds the ingress path using the versioned ingress API, which carries the verb — and
    ///     for a scoped invocation the scope — in the path:
    ///     <c>/restate/{call|send}/{service}[/{key}]/{handler}</c> and
    ///     <c>/restate/scope/{scope}/{call|send}/{service}[/{key}]/{handler}</c>. The unversioned
    ///     <c>/{service}[/{key}]/{handler}[/send]</c> shape still routes on restate-server 1.8 but
    ///     is deprecated and slated for removal.
    ///     <para>
    ///         Every dynamic segment is escaped here, exactly once, so that a service, key,
    ///         handler or scope containing <c>/</c>, <c>?</c>, <c>#</c>, <c>%</c> or a space
    ///         cannot address a different route. A segment that is <c>.</c> or <c>..</c> is refused.
    ///     </para>
    ///     <para>
    ///         A null <paramref name="scope" /> falls back to the scope bound on the client by
    ///         <see cref="RestateClient.WithScope" />, so a bound client scopes every invocation it
    ///         makes while a per-call scope still wins.
    ///     </para>
    /// </summary>
    private string BuildPath(string handler, string? scope, bool send)
    {
        scope ??= _client.BoundScope;
        var verb = send ? "send" : "call";
        var service = RestateClient.EscapeSegment(_service, "serviceName");
        var escapedHandler = RestateClient.EscapeSegment(handler, nameof(handler));
        var target = _key is not null
            ? $"{service}/{RestateClient.EscapeSegment(_key, "key")}/{escapedHandler}"
            : $"{service}/{escapedHandler}";

        return scope is not null
            ? $"/restate/scope/{RestateClient.EscapeSegment(scope, nameof(scope))}/{verb}/{target}"
            : $"/restate/{verb}/{target}";
    }
}

/// <summary>Response body returned by the ingress for fire-and-forget sends.</summary>
internal sealed record SendResponse(string InvocationId);

/// <summary>
///     Request body that asks the ingress for the invocation of a workflow key. The ingress reads
///     the <c>target</c> discriminator first and the rest of the body according to it; an absent
///     <c>scope</c> means the workflow was invoked outside any concurrency scope.
/// </summary>
internal sealed record WorkflowLookupRequest(
    string WorkflowName,
    string WorkflowKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Scope)
{
    /// <summary>The target discriminator for a workflow lookup.</summary>
    public string Target => "workflow";
}

/// <summary>
///     Request body that asks the ingress for the invocation an idempotency key addresses on a
///     handler. An absent <c>key</c> addresses a stateless service, and an absent <c>scope</c>
///     means the invocation was made outside any concurrency scope.
/// </summary>
internal sealed record IdempotentInvocationLookupRequest(
    string Service,
    string Handler,
    string IdempotencyKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Key,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Scope)
{
    /// <summary>The target discriminator for an idempotent-invocation lookup.</summary>
    public string Target => "idempotentInvocation";
}

/// <summary>Response body returned by the ingress lookup route.</summary>
internal sealed record LookupResponse(string InvocationId);

/// <summary>
///     Source-generated JSON context for the ingress client's own wire types.
///     Keeps invocation-ID parsing reflection-free so the AOT-safe overloads work under Native AOT.
/// </summary>
[JsonSerializable(typeof(SendResponse))]
[JsonSerializable(typeof(WorkflowLookupRequest))]
[JsonSerializable(typeof(IdempotentInvocationLookupRequest))]
[JsonSerializable(typeof(LookupResponse))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class RestateClientJsonContext : JsonSerializerContext;
