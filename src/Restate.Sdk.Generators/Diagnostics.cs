using Microsoft.CodeAnalysis;

namespace Restate.Sdk.Generators;

internal static class Diagnostics
{
    public static readonly DiagnosticDescriptor MultipleInputParameters = new(
        "RESTATE001",
        "Multiple input parameters",
        "Handler '{0}' has multiple non-context parameters. Only the first ({1}) will be used as the handler input.",
        "Restate",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor MissingContextParameter = new(
        "RESTATE002",
        "Missing context parameter",
        "Handler '{0}' has no Context parameter. Add a Context (or derived) parameter.",
        "Restate",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor NestedServiceClass = new(
        "RESTATE003",
        "Nested service class",
        "Service class '{0}' is nested inside another type, which is not supported",
        "Restate",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor WorkflowMissingRunHandler = new(
        "RESTATE004",
        "Workflow missing Run handler",
        "Workflow '{0}' has no handler named 'Run'. Workflows should define a Run handler as the main entry point.",
        "Restate",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor RunContextParameter = new(
        "RESTATE005",
        "Invalid context parameter",
        "Handler '{0}' takes an IRunContext parameter. IRunContext is only valid inside Run; take a Context (or derived) parameter instead.",
        "Restate",
        DiagnosticSeverity.Error,
        true);

    // RESTATE006: Reserved for future use.

    public static readonly DiagnosticDescriptor SharedHandlerOnService = new(
        "RESTATE007",
        "[SharedHandler] on [Service]",
        "[SharedHandler] on handler '{0}' has no effect on a [Service]. All service handlers are concurrent by default.",
        "Restate",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor ServiceNotPublicOrAbstract = new(
        "RESTATE008",
        "Service class is not public or is abstract",
        "Service class '{0}' must be public and non-abstract",
        "Restate",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor InvalidTimeSpanFormat = new(
        "RESTATE009",
        "Invalid TimeSpan format",
        "'{0}' has an invalid TimeSpan value '{1}' for property '{2}'. Use a valid TimeSpan format that is not negative (e.g. \"00:05:00\" for 5 minutes).",
        "Restate",
        DiagnosticSeverity.Error,
        true);

    public static readonly DiagnosticDescriptor AsyncVoidHandler = new(
        "RESTATE010",
        "Handler is async void",
        "Handler '{0}' is 'async void', so Restate cannot wait for it, and an exception in it ends the process. Return a 'Task'.",
        "Restate",
        DiagnosticSeverity.Error,
        true);

    public static readonly DiagnosticDescriptor ContextDoesNotFit = new(
        "RESTATE011",
        "Context does not fit the handler",
        "Handler '{0}' takes the context '{1}', but a [{2}] of a [{3}] gets '{4}'. Change the parameter to '{4}'.",
        "Restate",
        DiagnosticSeverity.Error,
        true);

    public static readonly DiagnosticDescriptor InvalidName = new(
        "RESTATE012",
        "Name that Restate refuses",
        "Restate refuses the name '{0}' of a {1}. {2}.",
        "Restate",
        DiagnosticSeverity.Error,
        true);

    public static readonly DiagnosticDescriptor IgnoredHandler = new(
        "RESTATE013",
        "Handler is ignored",
        "Restate does not know the handler '{0}', because {1}. {2}.",
        "Restate",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor DurationInDays = new(
        "RESTATE014",
        "Duration is in days",
        "'{0}' sets {1} to '{2}', which is {3}. Write '{4}' for days, or '{5}' if you mean {6}.",
        "Restate",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor WrongWorkflowHandler = new(
        "RESTATE015",
        "Wrong attribute on a workflow handler",
        "Handler '{0}' of the workflow '{1}' is {2}. {3}.",
        "Restate",
        DiagnosticSeverity.Warning,
        true);
}
