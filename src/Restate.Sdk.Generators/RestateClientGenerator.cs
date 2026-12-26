using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Restate.Sdk.Generators.Emitters;
using Restate.Sdk.Generators.Models;

namespace Restate.Sdk.Generators;

[Generator]
public sealed class RestateClientGenerator : IIncrementalGenerator
{
    private static readonly SymbolDisplayFormat FullyQualifiedFormat =
        SymbolDisplayFormat.FullyQualifiedFormat;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var serviceDeclarations = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (s, _) => IsServiceCandidate(s),
                static (ctx, _) => ExtractServiceInfo(ctx))
            .Where(static info => info is not null)
            .Select(static (info, _) => info!);

        var collected = serviceDeclarations.Collect();

        context.RegisterSourceOutput(collected,
            static (spc, services) => Execute(services, spc));

        // Separate pipeline for diagnostics (uses Location which can't be cached)
        var diagnosticCandidates = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (s, _) => IsServiceCandidate(s),
                static (ctx, _) => ExtractDiagnostics(ctx))
            .Where(static diags => diags.Length > 0);

        context.RegisterSourceOutput(diagnosticCandidates,
            static (spc, diags) =>
            {
                foreach (var diag in diags)
                    spc.ReportDiagnostic(diag);
            });
    }

    private static bool IsServiceCandidate(SyntaxNode node)
    {
        return node is ClassDeclarationSyntax classDecl
               && classDecl.AttributeLists.Count > 0;
    }

    private static (string? ServiceKindAttr, string? ServiceName, ServiceKind Kind, string? WorkflowRetention) GetServiceInfo(
        INamedTypeSymbol symbol)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            var fullName = attr.AttributeClass?.ToDisplayString();

            if (fullName == "Restate.Sdk.ServiceAttribute")
                return (fullName, GetAttributeNameArg(attr) ?? symbol.Name, ServiceKind.Service, null);

            if (fullName == "Restate.Sdk.VirtualObjectAttribute")
                return (fullName, GetAttributeNameArg(attr) ?? symbol.Name, ServiceKind.VirtualObject, null);

            if (fullName == "Restate.Sdk.WorkflowAttribute")
                return (fullName, GetAttributeNameArg(attr) ?? symbol.Name, ServiceKind.Workflow, GetAttributeStringArg(attr, "WorkflowRetention"));
        }

        return (null, null, ServiceKind.Service, null);
    }

    private static ServiceInfo? ExtractServiceInfo(GeneratorSyntaxContext context)
    {
        var classDecl = (ClassDeclarationSyntax)context.Node;

        if (context.SemanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
            return null;

        var (_, serviceName, kind, workflowRetention) = GetServiceInfo(symbol);

        if (serviceName is null)
            return null;

        // Only generate code for top-level, public, non-abstract classes.
        // File-scoped, internal, nested, and abstract classes are not valid Restate service types.
        if (symbol.DeclaredAccessibility != Accessibility.Public || symbol.IsAbstract ||
            symbol.ContainingType is not null)
            return null;

        var handlers = ImmutableArray.CreateBuilder<HandlerInfo>();

        foreach (var member in symbol.GetMembers())
        {
            if (member is not IMethodSymbol method || method.DeclaredAccessibility != Accessibility.Public)
                continue;

            foreach (var attr in method.GetAttributes())
            {
                var fullName = attr.AttributeClass?.ToDisplayString();
                if (fullName != "Restate.Sdk.HandlerAttribute" && fullName != "Restate.Sdk.SharedHandlerAttribute")
                    continue;

                var handlerName = GetAttributeNameArg(attr) ?? method.Name;
                var isShared = fullName == "Restate.Sdk.SharedHandlerAttribute";

                string? inputType = null;
                var inputCanBeNull = false;
                var inputHasDefault = false;
                var inputIsValueType = false;
                string? cancellationTokenName = null;
                var contextParamType = "global::Restate.Sdk.Context";
                var hasCt = false;
                var hasRunContext = false;

                foreach (var param in method.Parameters)
                {
                    if (IsContextType(param.Type))
                    {
                        contextParamType = param.Type.ToDisplayString(FullyQualifiedFormat);
                        continue;
                    }

                    // The invoker cannot supply an IRunContext, so there is nothing to emit for
                    // this handler. RESTATE005 reports it from the diagnostic pass instead.
                    if (IsRunContextInterface(param.Type))
                    {
                        hasRunContext = true;
                        break;
                    }

                    if (param.Type.Name == "CancellationToken")
                    {
                        hasCt = true;
                        cancellationTokenName = param.Name;
                        continue;
                    }

                    if (inputType is null)
                    {
                        inputType = param.Type.ToDisplayString(FullyQualifiedFormat);
                        inputCanBeNull = param.NullableAnnotation == NullableAnnotation.Annotated;
                        inputHasDefault = param.HasExplicitDefaultValue && !HasOverload(symbol, method);
                        inputIsValueType = param.Type.IsValueType;
                    }
                }

                if (hasRunContext)
                    continue;

                var outputType = UnwrapReturnType(method.ReturnType);
                var returnType = method.ReturnType.ToDisplayString(FullyQualifiedFormat);

                var inactivityTimeoutMs = ParseDuration(GetAttributeStringArg(attr, "InactivityTimeout"));
                var abortTimeoutMs = ParseDuration(GetAttributeStringArg(attr, "AbortTimeout"));
                var idempotencyRetentionMs = ParseDuration(GetAttributeStringArg(attr, "IdempotencyRetention"));
                var journalRetentionMs = ParseDuration(GetAttributeStringArg(attr, "JournalRetention"));
                var ingressPrivate = GetAttributeBoolArg(attr, "IngressPrivate");

                handlers.Add(new HandlerInfo(
                    handlerName, method.Name, isShared, inputType, outputType,
                    returnType, contextParamType, hasCt,
                    inactivityTimeoutMs, abortTimeoutMs, idempotencyRetentionMs, journalRetentionMs, ingressPrivate,
                    inputCanBeNull, inputHasDefault, inputIsValueType, cancellationTokenName,
                    IsPolymorphic(ResultOf(method.ReturnType))));
            }
        }

        if (handlers.Count == 0)
            return null;

        var ns = symbol.ContainingNamespace.IsGlobalNamespace
            ? ""
            : symbol.ContainingNamespace.ToDisplayString();

        return new ServiceInfo(ns, symbol.Name, serviceName, kind, handlers.ToImmutable(), ParseDuration(workflowRetention));
    }

    private static ImmutableArray<Diagnostic> ExtractDiagnostics(GeneratorSyntaxContext context)
    {
        var classDecl = (ClassDeclarationSyntax)context.Node;

        if (context.SemanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
            return ImmutableArray<Diagnostic>.Empty;

        var (serviceKindAttr, serviceName, kind, workflowRetention) = GetServiceInfo(symbol);

        if (serviceKindAttr is null)
            return ImmutableArray<Diagnostic>.Empty;

        // Emit diagnostics for nested, non-public, or abstract classes and return early
        // since no code generation or further handler diagnostics apply.
        if (symbol.ContainingType is not null)
            return ImmutableArray.Create(Diagnostic.Create(
                Diagnostics.NestedServiceClass,
                classDecl.Identifier.GetLocation(),
                symbol.Name));

        if (symbol.DeclaredAccessibility != Accessibility.Public || symbol.IsAbstract)
            return ImmutableArray.Create(Diagnostic.Create(
                Diagnostics.ServiceNotPublicOrAbstract,
                classDecl.Identifier.GetLocation(),
                symbol.Name));

        var isPlainService = serviceKindAttr == "Restate.Sdk.ServiceAttribute";
        var isWorkflow = serviceKindAttr == "Restate.Sdk.WorkflowAttribute";

        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();

        // RESTATE012: Name that Restate refuses
        if (RestateName.CheckService(serviceName!) is { } serviceNameProblem)
            diagnostics.Add(Diagnostic.Create(
                Diagnostics.InvalidName,
                classDecl.Identifier.GetLocation(),
                serviceName, "service", serviceNameProblem));

        AddIgnoredHandlers(diagnostics, symbol, classDecl.Identifier.GetLocation());

        var hasRunHandler = false;
        var hasExclusiveRunHandler = false;
        var secondHandlers = new List<IMethodSymbol>();

        foreach (var member in symbol.GetMembers())
        {
            if (member is not IMethodSymbol method || method.DeclaredAccessibility != Accessibility.Public)
                continue;

            string? handlerAttrName = null;
            foreach (var attr in method.GetAttributes())
            {
                var fullName = attr.AttributeClass?.ToDisplayString();
                if (fullName == "Restate.Sdk.HandlerAttribute" || fullName == "Restate.Sdk.SharedHandlerAttribute")
                {
                    handlerAttrName = fullName;
                    break;
                }
            }

            if (handlerAttrName is null) continue;

            var handlerName = method.Name;
            foreach (var attr in method.GetAttributes())
                if (attr.AttributeClass?.ToDisplayString() == handlerAttrName)
                {
                    handlerName = GetAttributeNameArg(attr) ?? method.Name;
                    break;
                }

            // Case-insensitive: the Restate-conventional "run" satisfies the requirement too.
            // Only the check is relaxed — the declared name is what goes on the wire.
            if (string.Equals(handlerName, "Run", StringComparison.OrdinalIgnoreCase))
                hasRunHandler = true;

            var isShared = handlerAttrName == "Restate.Sdk.SharedHandlerAttribute";

            // RESTATE015: [SharedHandler] Run, or a second [Handler]
            if (isWorkflow && string.Equals(handlerName, "Run", StringComparison.OrdinalIgnoreCase))
            {
                if (isShared)
                    diagnostics.Add(Diagnostic.Create(
                        Diagnostics.WrongWorkflowHandler,
                        method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                        handlerName, symbol.Name,
                        "a [SharedHandler], so it can run more than once per key", "Use [Handler]"));
                else
                    hasExclusiveRunHandler = true;
            }
            else if (isWorkflow && !isShared)
            {
                secondHandlers.Add(method);
            }

            // RESTATE007: [SharedHandler] on [Service]
            if (isShared && isPlainService)
                diagnostics.Add(Diagnostic.Create(
                    Diagnostics.SharedHandlerOnService,
                    method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                    method.Name));

            if (RestateName.CheckHandler(handlerName) is { } handlerNameProblem)
                diagnostics.Add(Diagnostic.Create(
                    Diagnostics.InvalidName,
                    method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                    handlerName, "handler", handlerNameProblem));

            // RESTATE010: async void
            if (method is { IsAsync: true, ReturnsVoid: true })
                diagnostics.Add(Diagnostic.Create(
                    Diagnostics.AsyncVoidHandler,
                    method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                    method.Name));

            var givenContext = GivenContext(kind, isShared);
            var hasContext = false;
            var hasRunContext = false;
            var inputParamCount = 0;
            string? firstInputName = null;

            foreach (var param in method.Parameters)
            {
                if (IsContextType(param.Type))
                {
                    hasContext = true;

                    // RESTATE011: Context that the invoker cannot supply
                    if (!Fits(param.Type, givenContext, context.SemanticModel.Compilation))
                        diagnostics.Add(Diagnostic.Create(
                            Diagnostics.ContextDoesNotFit,
                            method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                            method.Name, param.Type.Name, isShared ? "SharedHandler" : "Handler", kind, givenContext));
                    continue;
                }

                // RESTATE005: IRunContext belongs to a Run block, so the invoker cannot supply it.
                if (IsRunContextInterface(param.Type))
                {
                    hasRunContext = true;
                    diagnostics.Add(Diagnostic.Create(
                        Diagnostics.RunContextParameter,
                        method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                        method.Name));
                    continue;
                }

                if (param.Type.Name == "CancellationToken") continue;
                inputParamCount++;
                firstInputName ??= param.Name;
            }

            // RESTATE002: Missing context parameter
            if (!hasContext && !hasRunContext)
                diagnostics.Add(Diagnostic.Create(
                    Diagnostics.MissingContextParameter,
                    method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                    method.Name));

            // RESTATE001: Multiple input parameters
            if (inputParamCount > 1)
                diagnostics.Add(Diagnostic.Create(
                    Diagnostics.MultipleInputParameters,
                    method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                    method.Name, firstInputName ?? "unknown"));

            // RESTATE009: Invalid or negative TimeSpan
            foreach (var attr2 in method.GetAttributes())
            {
                var attrFullName = attr2.AttributeClass?.ToDisplayString();
                if (attrFullName != "Restate.Sdk.HandlerAttribute" && attrFullName != "Restate.Sdk.SharedHandlerAttribute")
                    continue;

                var timeSpanProps = new[] { "InactivityTimeout", "AbortTimeout", "IdempotencyRetention", "JournalRetention" };
                foreach (var prop in timeSpanProps)
                {
                    var value = GetAttributeStringArg(attr2, prop);
                    if (value is not null && ParseDuration(value) is null)
                        diagnostics.Add(Diagnostic.Create(
                            Diagnostics.InvalidTimeSpanFormat,
                            method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                            method.Name, value, prop));
                    AddDurationInDays(diagnostics, method.Name, prop, value,
                        method.Locations.FirstOrDefault() ?? classDecl.GetLocation());
                }

                break;
            }
        }

        // RESTATE009: Invalid or negative TimeSpan
        if (workflowRetention is not null && ParseDuration(workflowRetention) is null)
            diagnostics.Add(Diagnostic.Create(
                Diagnostics.InvalidTimeSpanFormat,
                classDecl.Identifier.GetLocation(),
                symbol.Name, workflowRetention, "WorkflowRetention"));
        AddDurationInDays(diagnostics, symbol.Name, "WorkflowRetention", workflowRetention,
            classDecl.Identifier.GetLocation());

        if (hasExclusiveRunHandler)
            foreach (var method in secondHandlers)
                diagnostics.Add(Diagnostic.Create(
                    Diagnostics.WrongWorkflowHandler,
                    method.Locations.FirstOrDefault() ?? classDecl.GetLocation(),
                    method.Name, symbol.Name,
                    "a second [Handler]. Restate runs only one of them per key, so a call after 'Run' gets error 409",
                    "Use [SharedHandler]"));

        // RESTATE004: Workflow missing Run handler
        if (isWorkflow && !hasRunHandler)
            diagnostics.Add(Diagnostic.Create(
                Diagnostics.WorkflowMissingRunHandler,
                classDecl.Identifier.GetLocation(),
                symbol.Name));

        return diagnostics.ToImmutable();
    }

    /// <summary>RESTATE013: a handler that is not public or belongs to a base class. It gets no code.</summary>
    private static void AddIgnoredHandlers(
        ImmutableArray<Diagnostic>.Builder diagnostics, INamedTypeSymbol service, Location serviceLocation)
    {
        var handlers = service.GetMembers().OfType<IMethodSymbol>().Where(IsHandler).ToArray();
        foreach (var method in handlers)
            if (method.DeclaredAccessibility != Accessibility.Public)
                diagnostics.Add(Diagnostic.Create(
                    Diagnostics.IgnoredHandler,
                    method.Locations.FirstOrDefault() ?? serviceLocation,
                    method.Name, "the method is not public", "Make it public"));

        var known = new HashSet<string>(handlers.Select(static method => method.Name));
        for (var baseType = service.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            // A base class that is a service itself has these handlers under its own name.
            if (IsGeneratedService(baseType))
                continue;

            foreach (var method in baseType.GetMembers().OfType<IMethodSymbol>().Where(IsHandler))
                if (known.Add(method.Name))
                    diagnostics.Add(Diagnostic.Create(
                        Diagnostics.IgnoredHandler,
                        serviceLocation,
                        method.Name,
                        $"it is in '{baseType.Name}', a base class of '{service.Name}'",
                        $"Add a method '{method.Name}' with [Handler] to '{service.Name}' that overrides or calls it"));
        }
    }

    private static bool IsGeneratedService(INamedTypeSymbol type)
    {
        return GetServiceInfo(type).ServiceKindAttr is not null &&
               type is { DeclaredAccessibility: Accessibility.Public, IsAbstract: false, ContainingType: null };
    }

    private static bool IsHandler(IMethodSymbol method)
    {
        return method.GetAttributes().Any(static attribute => attribute.AttributeClass?.ToDisplayString()
            is "Restate.Sdk.HandlerAttribute" or "Restate.Sdk.SharedHandlerAttribute");
    }

    /// <summary>
    ///     RESTATE014: "24:00:00" is 24 days, because .NET reads a first number above 23 as days, and "30" is 30 days.
    ///     Days with a point, such as "7.00:00:00", and four numbers, such as "7:00:00:00", are clear. So is a
    ///     number alone for a retention, such as "7".
    /// </summary>
    private static void AddDurationInDays(
        ImmutableArray<Diagnostic>.Builder diagnostics, string owner, string option, string? value, Location location)
    {
        if (value is null || ParseDuration(value) is not { } milliseconds)
            return;

        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var colons = value.Count(static c => c == ':');
        if (duration.Days == 0 || value.Contains('.') || colons > 2)
            return;

        // A retention is often meant in days, so a number alone is not a mistake there.
        if (colons == 0 && option.EndsWith("Retention", StringComparison.Ordinal))
            return;

        // Three numbers are days, hours and minutes then. Read as hours, minutes and seconds, the rest is a 60th.
        var days = duration.Days;
        var other = colons == 0
            ? TimeSpan.FromSeconds(days)
            : TimeSpan.FromHours(days) + TimeSpan.FromTicks((duration.Ticks - TimeSpan.FromDays(days).Ticks) / 60);
        diagnostics.Add(Diagnostic.Create(
            Diagnostics.DurationInDays,
            location,
            owner, option, value, days == 1 ? "1 day" : $"{days.ToString(CultureInfo.InvariantCulture)} days",
            duration.ToString("c", CultureInfo.InvariantCulture), other.ToString("c", CultureInfo.InvariantCulture),
            colons == 0 ? "seconds" : "hours"));
    }

    private static string? GetAttributeNameArg(AttributeData attr)
    {
        foreach (var namedArg in attr.NamedArguments)
            if (namedArg.Key == "Name" && namedArg.Value.Value is string n)
                return n;
        return null;
    }

    private static string? GetAttributeStringArg(AttributeData attr, string key)
    {
        foreach (var namedArg in attr.NamedArguments)
            if (namedArg.Key == key && namedArg.Value.Value is string s)
                return s;
        return null;
    }

    /// <summary>The milliseconds of a duration, or null when it is missing, negative or not a TimeSpan.</summary>
    private static long? ParseDuration(string? value)
    {
        // Invariant, so that the result does not depend on the language of the machine.
        return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var duration) && duration >= TimeSpan.Zero
            ? (long)duration.TotalMilliseconds
            : null;
    }

    private static bool GetAttributeBoolArg(AttributeData attr, string key)
    {
        foreach (var namedArg in attr.NamedArguments)
            if (namedArg.Key == key && namedArg.Value.Value is bool b)
                return b;
        return false;
    }

    /// <summary>The Restate context interfaces a handler may declare instead of a context class.</summary>
    private static readonly string[] ContextInterfaceNames =
    {
        "IContext", "ISharedObjectContext", "IObjectContext",
        "ISharedWorkflowContext", "IWorkflowContext"
    };

    private static bool IsContextType(ITypeSymbol type)
    {
        // Walk the base class chain looking for Context
        var current = type;
        while (current is not null)
        {
            if (current.Name == "Context" && IsRestateSdkType(current))
                return true;
            current = current.BaseType;
        }

        // A handler may take one of the SDK context interfaces instead of a context class.
        // Nothing else qualifies: the invoker casts the runtime Context to the declared type, so a
        // type that merely implements or extends a context interface can never be supplied.
        return IsContextInterface(type);
    }

    /// <summary>The context that the SDK creates for a handler: see CreateContext in InvocationHandler.</summary>
    private static string GivenContext(ServiceKind kind, bool isShared)
    {
        return kind switch
        {
            ServiceKind.VirtualObject => isShared ? "SharedObjectContext" : "ObjectContext",
            ServiceKind.Workflow => isShared ? "SharedWorkflowContext" : "WorkflowContext",
            _ => "Context"
        };
    }

    private static bool Fits(ITypeSymbol declared, string givenContext, Compilation compilation)
    {
        var given = compilation.GetTypeByMetadataName($"Restate.Sdk.{givenContext}");
        return given is null || compilation.ClassifyCommonConversion(given, declared).IsImplicit;
    }

    private static bool IsContextInterface(ITypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Interface || !IsRestateSdkType(type))
            return false;

        foreach (var name in ContextInterfaceNames)
            if (type.Name == name)
                return true;

        return false;
    }

    /// <summary>IRunContext is handed out by Run, never by the invoker, so it is not a handler context.</summary>
    private static bool IsRunContextInterface(ITypeSymbol type)
    {
        return type.TypeKind == TypeKind.Interface && type.Name == "IRunContext" && IsRestateSdkType(type);
    }

    private static bool IsRestateSdkType(ITypeSymbol type)
    {
        return type.ContainingNamespace?.ToDisplayString() == "Restate.Sdk";
    }

    /// <summary>Whether a call that leaves out the input could mean another method.</summary>
    private static bool HasOverload(INamedTypeSymbol service, IMethodSymbol handler)
    {
        for (var type = service; type is not null; type = type.BaseType)
            foreach (var method in type.GetMembers(handler.Name).OfType<IMethodSymbol>())
                if (!method.Parameters.Select(static parameter => parameter.Type)
                        .SequenceEqual(handler.Parameters.Select(static parameter => parameter.Type), SymbolEqualityComparer.Default))
                    return true;

        return false;
    }

    private static string? UnwrapReturnType(ITypeSymbol type)
    {
        return ResultOf(type)?.ToDisplayString(FullyQualifiedFormat);
    }

    /// <summary>The type inside a task, or null when the handler has no result.</summary>
    private static ITypeSymbol? ResultOf(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named)
        {
            var typeName = named.Name;

            if ((typeName == "Task" || typeName == "ValueTask") && named.TypeArguments.Length == 1)
                return named.TypeArguments[0];

            if (typeName == "Task" || typeName == "ValueTask" || typeName == "Void")
                return null;
        }

        return type;
    }

    private static bool IsPolymorphic(ITypeSymbol? type)
    {
        return type?.GetAttributes().Any(static attribute =>
            attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonDerivedTypeAttribute") == true;
    }

    /// <summary>
    ///     The start of the names of the generated files. Roslyn throws for an "@" and for two names that differ
    ///     only in case, and then no service gets any code.
    /// </summary>
    private static string HintPrefix(ServiceInfo service, HashSet<string> used)
    {
        var name = (string.IsNullOrEmpty(service.Namespace)
            ? service.ClassName
            : $"{service.Namespace}.{service.ClassName}").Replace("@", "");

        var unique = name;
        for (var i = 2; !used.Add(unique); i++)
            unique = $"{name}_{i}";
        return unique;
    }

    private static void Execute(ImmutableArray<ServiceInfo> services, SourceProductionContext spc)
    {
        if (services.IsDefaultOrEmpty)
            return;

        var distinct = services.Distinct().ToImmutableArray();

        var hintPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var service in distinct)
        {
            var prefix = HintPrefix(service, hintPrefixes);

            var clientSource = ClientEmitter.Generate(service);
            spc.AddSource($"{prefix}Client.g.cs",
                SourceText.From(clientSource, Encoding.UTF8));

            var invokerSource = InvokerEmitter.Generate(service);
            spc.AddSource($"{prefix}Invokers.g.cs",
                SourceText.From(invokerSource, Encoding.UTF8));
        }

        var serializationSource = SerializationContextEmitter.Generate(distinct);
        if (serializationSource is not null)
            spc.AddSource("RestateSerializationContext.g.cs",
                SourceText.From(serializationSource, Encoding.UTF8));

        var factorySource = ClientFactoryEmitter.Generate(distinct);
        spc.AddSource("RestateClientFactory.g.cs",
            SourceText.From(factorySource, Encoding.UTF8));

        var serviceDefSource = ServiceDefinitionEmitter.Generate(distinct);
        spc.AddSource("ServiceDefinitions.g.cs",
            SourceText.From(serviceDefSource, Encoding.UTF8));

        var registrationSource = RegistrationEmitter.Generate(distinct);
        spc.AddSource("RestateRegistration.g.cs",
            SourceText.From(registrationSource, Encoding.UTF8));
    }
}
