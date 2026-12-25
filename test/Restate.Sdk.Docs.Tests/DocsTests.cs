using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Restate.Sdk.Generators;
using Xunit;

namespace Restate.Sdk.Docs.Tests;

/// <summary>
///     Compiles every C# block of the README, the guide and the samples page, with the generators and analyzers a reader gets.
///     A <c>csharp</c> block is a whole file. A <c>csharp fragment</c> block is the body of a method with the
///     parameters in <see cref="FragmentStart" />. Both can use the types in <c>Cast.cs</c>.
/// </summary>
public sealed partial class DocsTests
{
    private const string Site = "https://beshoyhindy.github.io/restate-sdk-dotnet/";

    /// <summary>The usings that <c>dotnet new web</c> adds by itself, and the namespace of <c>Cast.cs</c>.</summary>
    private const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Net.Http.Json;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Hosting;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.Configuration;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        global using Cast;
        """;

    private const string FragmentStart = """
        using Restate.Sdk;
        using Restate.Sdk.Client;
        internal static class Fragment
        {
            internal static async Task Body(WorkflowContext ctx, RestateClient client, CancellationToken cancellationToken)
            {

        """;

    private static readonly string[] Fences =
        ["csharp", "csharp fragment", "bash", "bash background", "shell", "text", "json", "xml", "yaml"];

    // Harmless in an example: a method without an await, a value or a local function that nobody uses.
    private static readonly string[] Allowed = ["CS1998", "CS0168", "CS0219", "CS8321"];

    private static readonly string Root = RepoRoot();

    private static readonly Assembly SdkGenerators = typeof(RestateClientGenerator).Assembly;

    private static readonly Assembly JsonGenerator = Assembly.LoadFrom(
        typeof(DocsTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "JsonGenerator").Value!);

    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .ToArray();

    public static TheoryData<string, int, string, string> CSharpBlocks()
    {
        var data = new TheoryData<string, int, string, string>();
        foreach (var block in Pages().SelectMany(ReadBlocks).Where(b => b.Info is "csharp" or "csharp fragment"))
            data.Add(block.File, block.Line, block.Info, block.Text);

        return data;
    }

    [Theory]
    [MemberData(nameof(CSharpBlocks), DisableDiscoveryEnumeration = true)]
    public async Task Block_compiles(string file, int line, string info, string text)
    {
        var stop = TestContext.Current.CancellationToken;
        var source = $"#line {line} \"{file}\"\n{text}";
        if (info == "csharp fragment")
            source = $"{FragmentStart}{source}\n#line default\n}} }}";

        var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var tree = CSharpSyntaxTree.ParseText(source, options, cancellationToken: stop);
        var isProgram = (await tree.GetRootAsync(stop)).ChildNodes().Any(node => node.IsKind(SyntaxKind.GlobalStatement));
        var compilation = CSharpCompilation.Create(
            "Block",
            [tree, CSharpSyntaxTree.ParseText(GlobalUsings, options, cancellationToken: stop)],
            References,
            new CSharpCompilationOptions(
                isProgram ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

        CSharpGeneratorDriver.Create([.. InstancesOf<IIncrementalGenerator>(SdkGenerators), .. InstancesOf<IIncrementalGenerator>(JsonGenerator)])
            .WithUpdatedParseOptions(options)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var fromGenerators, stop);

        var diagnostics = output.GetDiagnostics(stop).Concat(fromGenerators);
        var analyzers = InstancesOf<DiagnosticAnalyzer>(SdkGenerators).ToImmutableArray();
        if (!analyzers.IsEmpty)
            diagnostics = diagnostics.Concat(await output.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync(stop));

        Fail(diagnostics
            .Where(d => d.Severity >= DiagnosticSeverity.Warning && !Allowed.Contains(d.Id))
            .Select(d => (Position: d.Location.GetMappedLineSpan(), Diagnostic: d))
            .Select(d => $"{d.Position.Path}:{d.Position.StartLinePosition.Line + 1}: {d.Diagnostic.Id} " +
                         d.Diagnostic.GetMessage(CultureInfo.InvariantCulture))
            .Distinct());
    }

    /// <summary>A fence with another mark would hide its block from <see cref="Block_compiles" />.</summary>
    [Fact]
    public void Every_block_has_a_known_mark()
    {
        Fail(Pages().SelectMany(ReadBlocks)
            .Where(block => !Fences.Contains(block.Info))
            .Select(block => $"{block.File}:{block.Line - 1}: `{block.Info}` is not one of: {string.Join(", ", Fences)}"));
    }

    /// <summary>PowerShell does not know either form, and the README says that its commands work there.</summary>
    [Fact]
    public void Bash_blocks_work_in_PowerShell()
    {
        Fail(Pages().SelectMany(ReadBlocks)
            .Where(block => block.Info.StartsWith("bash", StringComparison.Ordinal))
            .SelectMany(block => block.Text.Split('\n').Select((text, index) => (block.File, Line: block.Line + index, text)))
            .Where(line => line.text.EndsWith('\\') || line.text.Contains(@"'\''", StringComparison.Ordinal))
            .Select(line => $"{line.File}:{line.Line}: write the command on one line and without '\\''"));
    }

    [Fact]
    public void Guide_lists_every_diagnostic_with_its_severity()
    {
        var descriptors = SdkGenerators.GetTypes()
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(field => field.FieldType == typeof(DiagnosticDescriptor))
            .Select(field => (DiagnosticDescriptor)field.GetValue(null)!)
            .OrderBy(descriptor => descriptor.Id, StringComparer.Ordinal)
            .Select(descriptor => $"## {descriptor.Id}\n\nSeverity: {descriptor.DefaultSeverity}\n");

        var headings = DiagnosticHeading().Matches(ReadText("docs/guide/diagnostics.md")).Select(match => match.Value);

        Assert.Equal(descriptors, headings);
    }

    /// <summary>nuget.org shows the README too, and a relative link leads nowhere there.</summary>
    [Fact]
    public void Readme_has_absolute_links_and_those_to_the_guide_lead_to_a_page()
    {
        var links = Link().Matches(ReadText("README.md")).Select(match => match.Groups["target"].Value).ToArray();

        Fail(links.Where(link => !link.StartsWith("https://", StringComparison.Ordinal))
            .Concat(links
                .Where(link => link.StartsWith(Site, StringComparison.Ordinal) && link.EndsWith(".html", StringComparison.Ordinal))
                .Where(link => !File.Exists(Path.Combine(Root, "docs", Path.ChangeExtension(link[Site.Length..], ".md"))))));
    }

    [Fact]
    public void Samples_page_links_to_every_sample()
    {
        var links = Link().Matches(ReadText("samples/README.md")).Select(match => match.Groups["target"].Value)
            .Where(link => !link.StartsWith("https://", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

        var samples = Directory.GetDirectories(Path.Combine(Root, "samples"))
            .Where(folder => Directory.GetFiles(folder, "*.csproj").Length > 0)
            .Select(folder => Path.GetFileName(folder)!)
            .Order(StringComparer.Ordinal);

        Assert.Equal(samples, links);
    }

    private static string[] Pages()
    {
        return
        [
            "README.md",
            "samples/README.md",
            "docs/index.md",
            .. Directory.GetFiles(Path.Combine(Root, "docs", "guide"), "*.md")
                .Order(StringComparer.Ordinal)
                .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/')),
        ];
    }

    /// <summary>
    ///     Reads the fenced blocks of a page. <c>Line</c> is the line after the opening fence. For anything but three
    ///     backticks at the start of a line or of a list item's text, <c>Info</c> is the whole opening line.
    /// </summary>
    private static IEnumerable<(string File, int Line, string Info, string Text)> ReadBlocks(string file)
    {
        var lines = ReadText(file).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var fence = Fence().Match(lines[i]);
            if (!fence.Success)
                continue;

            var start = i + 1;
            var indent = fence.Groups["indent"].Value;
            var end = Array.FindIndex(lines, start, line => line.Trim() == fence.Groups["ticks"].Value);
            if (end < 0)
                Assert.Fail($"{file}:{start}: this block has no end.");

            var info = fence.Groups["info"].Value;
            if (fence.Groups["ticks"].Value != "```" || indent.Trim().Length > 0)
                info = lines[i];

            var text = lines[start..end].Select(line => line.StartsWith(indent, StringComparison.Ordinal) ? line[indent.Length..] : line);
            yield return (file, start + 1, info, string.Join('\n', text));
            i = end;
        }
    }

    private static T[] InstancesOf<T>(Assembly assembly)
    {
        return assembly.GetTypes()
            .Where(type => type.IsAssignableTo(typeof(T)) && !type.IsAbstract)
            .Select(type => (T)Activator.CreateInstance(type)!)
            .ToArray();
    }

    private static void Fail(IEnumerable<string> problems)
    {
        var lines = problems.ToArray();
        if (lines.Length > 0)
            Assert.Fail(string.Join('\n', lines));
    }

    private static string ReadText(string file)
    {
        return File.ReadAllText(Path.Combine(Root, file)).ReplaceLineEndings("\n");
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Restate.Sdk.slnx")))
            directory = directory.Parent;

        return directory!.FullName;
    }

    [GeneratedRegex(@"^(?<indent>[\s>]*)(?<ticks>`{3,}|~{3,})(?<info>.*)$")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^## RESTATE\d+\n\nSeverity: \w+\n", RegexOptions.Multiline)]
    private static partial Regex DiagnosticHeading();

    [GeneratedRegex(@"\]\((?<target>[^)\s]+)\)")]
    private static partial Regex Link();
}
