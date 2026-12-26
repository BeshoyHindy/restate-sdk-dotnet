# Contributing to Restate .NET SDK

Thank you for your interest in contributing! This is a community-driven project and all contributions are welcome.

## Prerequisites

- [.NET 10.0 SDK](https://dotnet.microsoft.com/download) or later
- [Docker](https://docs.docker.com/get-started/get-docker/) for the container tests, and for a local Restate server: `docker compose up -d`

## Building

```bash
dotnet build
```

## Running Tests

```bash
# All tests (the container tests need Docker)
dotnet test

# Specific test project
dotnet test test/Restate.Sdk.Tests
dotnet test test/Restate.Sdk.Generators.Tests
dotnet test test/Restate.Sdk.Docs.Tests

# Specific test
dotnet test --filter "FullyQualifiedName~ProtocolIntegrationTests"
```

## Code Formatting

The CI pipeline enforces consistent formatting. Check locally. The first command builds the source generator, whose types the tests use:

```bash
dotnet build src/Restate.Sdk.Generators
dotnet format --verify-no-changes
```

Fix formatting issues:

```bash
dotnet format
```

## Project Structure

```
src/
├── Restate.Sdk/              Core SDK (context hierarchy, protocol, hosting)
├── Restate.Sdk.Generators/   Roslyn source generator (netstandard2.0)
├── Restate.Sdk.Testing/      Mock contexts for unit testing
├── Restate.Sdk.Testing.Containers/  Restate server in Docker for integration tests
└── Restate.Sdk.Lambda/       AWS Lambda adapter
test/
├── Restate.Sdk.Tests/        Core SDK tests
├── Restate.Sdk.Generators.Tests/  Generator tests
├── Restate.Sdk.Testing.Containers.Tests/  Container harness tests (need Docker)
├── Restate.Sdk.Docs.Tests/   Compiles the C# blocks of the README and the guide
└── Restate.Sdk.Benchmarks/   BenchmarkDotNet microbenchmarks
test-services/                 Services for the Restate conformance suite
samples/                       Working sample applications
```

## Documentation

`README.md` takes a new user to a first call, and `docs/guide` answers one question per page.
A pull request that changes the public API also updates the guide.

The tests in `test/Restate.Sdk.Docs.Tests` read every fenced block of the README, the guide and
`samples/README.md`, so each one needs one of these marks:

| Mark | Use it for |
|---|---|
| `csharp` | a complete file, which must compile without warnings |
| `csharp fragment` | a part of a file. It compiles against the types in `Cast.cs`; if your block needs another type, add it there and to `docs/guide/example-services.md` |
| `bash` | commands that end. Each line is one command |
| `bash background` | a command that keeps running, such as `dotnet run` |
| `shell` | a command for the reader's own project. The `README` job skips it |
| `text` | output, or text that is not checked |
| `json`, `xml`, `yaml` | a file, or an answer that is not the same each time |

The `README` job in CI also follows `README.md` and `samples/README.md` with
`.github/scripts/run-doc.sh`. There a `csharp` block becomes `Program.cs`, and a `text` block must
equal the output of the command before it.

Commands on these pages must also work in PowerShell. Write each on one line,
without a trailing `\`, and do not write `'\''`.

Use these words the same way everywhere:

| Word | Meaning |
|---|---|
| invocation | one run of a handler that Restate manages. Use "call" only as a verb |
| attempt | one execution of the handler's code. An invocation can take several |
| step | the work inside `Run` |
| undo step | a step that reverses an earlier one |
| register | tell Restate the address of a service |
| Restate | the server |
| service | the program that the reader writes |

Build the site to check the links. The pages go to `docs/_site`. The API pages need the source generator in Release.

```bash
dotnet tool restore
dotnet build src/Restate.Sdk.Generators -c Release
dotnet docfx docs/docfx.json --warningsAsErrors
```

When you rename or remove a page, leave one with a `redirect_url` in its place, so that old links
still work. See `docs/guide/testcontainers.md`.

## Branching and Releases

The repository uses trunk-based development (GitHub Flow):

- `main` is protected; every change lands through a pull request that passes the
  required checks: `Build & Test`, `Format Check` and `Integration Test` (`ci.yml`),
  `analyze` (CodeQL, `codeql.yml`) and `Validate PR title` (`pr-title.yml`).
- PRs are squash-merged, so the PR title becomes the commit subject. Titles must
  follow [Conventional Commits](https://www.conventionalcommits.org/):
  `feat:`, `fix:`, `docs:`, `perf:`, `refactor:`, `test:`, `build:`, `ci:`, `chore:`.
  A lint check on the PR title enforces this.
- Dependabot pull requests for minor and patch updates of GitHub Actions, of NuGet
  packages and of the Restate server image in `docker-compose.yml` arm
  auto-merge and land on their own once the required checks pass; major updates are
  merged by hand, and so are updates of the actions that create a release or log in to
  NuGet. A new version is at least 7 days old when Dependabot proposes it, unless it fixes
  a known vulnerability. A Dependabot pull request that falls behind `main` is rebased by a
  scheduled workflow, so its armed auto-merge can complete. The auto-merge is performed
  with a dedicated credential rather than the default workflow token, so that the usual
  push checks run on `main` for the merge commit.
- Workflows pin every action to a full commit SHA, with the release as a trailing comment
  (`uses: actions/checkout@<sha> # v7.0.1`). Dependabot bumps the SHA and the comment
  together, and a test in `test/Restate.Sdk.Tests/Releasing` fails on a tag-only `uses:`.
- Releases are cut by release-please: it collects merged commits into a release PR
  that updates `CHANGELOG.md` and the version in `Directory.Build.props`; merging that
  PR tags the release and CI publishes the packages to NuGet. See `RELEASING.md`.

## Pull Request Process

1. Fork the repository and create a feature branch from `main`
2. Make your changes with tests
3. Run `dotnet build && dotnet test` to verify
4. Run `dotnet format` to fix formatting
5. Submit a PR with a conventional-commit title and a clear description of the change

## Coding Standards

- Follow existing code patterns and naming conventions
- Add XML doc comments for public API surface
- Use the `file` access modifier for test-only types, except service classes the source generator
  registers, which stay `public`
- Keep the public API minimal — use `internal` by default
- Source generator changes require `dotnet clean` + rebuild (stale artifacts)

## Reporting Issues

- Use [GitHub Issues](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues) for bugs and feature requests
- Include Restate server version, .NET SDK version, and reproduction steps for bugs
