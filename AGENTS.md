# Kernel Repository AGENTS.md

## Context

This is the **open-source Shinboku Polochon kernel library** repository.

- **Repository Type**: Open source (public)
- **Purpose**: Shared .NET technical kernel for domain, application, and infrastructure contracts
- **Hosting**: Planned for `https://github.com/Shinboku-io/polochon.git`
- **Package Publishing**: `Shinboku.Polochon.*` NuGet packages

## Repository Structure

```
kernel/
├── src/
│   ├── Polochon.Abstractions/    # Shared interfaces and DTOs
│   └── Polochon/                 # Core kernel library
├── tests/
│   ├── Polochon.Tests/UnitTests/                      # Unit tests for kernel components
│   ├── Polochon.Tests/IntegrationTests/              # Integration tests
│   └── Polochon.ContractTests/                  # Contract validation tests
├── samples/
│   ├── Shop/                           # The modules every sample runs, and their shared declarations
│   ├── Monolith/                       # Every module in one process, in memory
│   ├── Microservices/                  # Web hosts running modules as Hosts and an event bus host (SQL Server, Azurite)
│   └── Worker/                         # A job running a module as a Worker, draining its worker inbox once
├── docs/
│   ├── api/                           # Public API documentation
│   ├── architecture/                  # Architecture overview
│   ├── getting-started/               # Onboarding guides
│   └── patterns/                      # Design patterns used
└── .github/
    ├── workflows/                     # CI/CD pipelines
    └── ISSUE_TEMPLATE/                # Issue templates
```

## Purpose & Design Principles

### What This Library Provides

- **Domain contracts**: Shared domain primitives, base entities, value objects
- **Application contracts**: CQRS patterns, command/query interfaces, result types
- **Infrastructure contracts**: Repository interfaces, persistence abstractions, service registrations
- **Cross-cutting concerns**: Logging, validation, error handling patterns

### Design Philosophy

- **Framework-agnostic**: Works with any .NET application
- **Minimal dependencies**: Only essential dependencies
- **Clear boundaries**: Each package has a single responsibility
- **Backward compatible**: Semantic versioning, careful breaking changes
- **Well-documented**: Comprehensive XML docs and public documentation

## Dependencies

### External Dependencies

- **.NET**: 10.0+
- **NuGet**: Standard package manager
- **Testing**: xUnit/NUnit for tests

### Internal Dependencies

- **Package hierarchy**: 
  - `Polochon.Abstractions` (no dependencies)
  - `Polochon` (meta-package referencing all above)

## Build & Test Directives

### Solution Files

- **Primary solution**: `Shinboku.Polochon.slnx`

### Commands

- **Restore**: `dotnet restore Shinboku.Polochon.slnx`
- **Build**: `dotnet build Shinboku.Polochon.slnx --no-restore`
- **Test**: `dotnet test Shinboku.Polochon.slnx --no-build`
- **Pack**: `dotnet pack Shinboku.Polochon.slnx --no-build --output nupkgs`

### Versioning & Packaging

- **Version scheme**: Semantic Versioning 2.0.0
- **Package ID pattern**: `Polochon[.Submodule]`
- **CI/CD**: Automated package publishing on release tags
- **Tag pattern**: `v<major>.<minor>.<patch>` (e.g., `v1.0.0`) for full releases,
  `<PackageId>/v<major>.<minor>.<patch>` for dependency releases (see Dependency Releases)

## Development Environment

### SQL Server Tests

- **Connection**: the SQL Server integration tests connect to the server in `POLOCHON_TEST_SQLSERVER` (a connection string without a database: the tests create a throwaway one and drop it) and are skipped when it is not set
- **Required**: set `POLOCHON_REQUIRE_SQLSERVER_TESTS=true` to make them fail instead of skipping, as CI does

### Tools

- **.NET SDK**: the .NET 11 SDK (see `global.json`) builds every target framework; the .NET 10 runtime is also needed to run the `net10.0` tests (both are in the dev container and installed by CI)
- **NuGet CLI**: For package management
- **Signing**: Strong-named assemblies for production

## Agent Behavior Directives

### Code Style

- **Language**: C# 12+
- **Framework**: every package targets `net10.0` and `net11.0` (`TargetFrameworks` in `Directory.Build.props`); tests run on both. Code must compile on both: use `#if NET11_0_OR_GREATER` only for a real API difference
- **Package versions**: packages released with each .NET major (`Microsoft.Extensions.*`, `Microsoft.EntityFrameworkCore*`, `Serilog.Extensions.Hosting`) get one version per framework, in the framework's `ItemGroup` of `Directory.Packages.props` with `FrameworkBound="true"` (published as a range up to the next major); other packages get one version for all frameworks
- **Formatting**: Follow the repository's .editorconfig rules
- **Naming**: 
  - PascalCase for public types and members
  - camelCase for parameters and local variables
  - camelCase for private fields, **never prefixed with an underscore** (StyleCop SA1309, enforced as a build warning in `.editorconfig`). Assign same-named constructor parameters with `this.field = field;` and use the bare name elsewhere
  - PascalCase for `static readonly` fields (SA1311)
  - I prefix for interfaces
- **Async**: Use async/await pattern throughout
- **Nullability**: Enable nullable reference types

### File Operations

- **Read before edit**: Always read a file completely before making edits
- **Minimal changes**: Make the smallest possible change to achieve the goal
- **Style matching**: Match existing code style and patterns
- **API design**: All public APIs must have XML documentation
- **Breaking changes**: Document in CHANGELOG.md and use appropriate version bump

### Git Operations

- **Protected branches**: `main`, `master`, `release/*`
- **Push policy**: 
  - Never push to protected branches without PR
  - Feature branches: `feat/<name>`, `fix/<name>`, `docs/<name>`
- **Branch cleanup**: a PR's branch is deleted when the PR is closed, merged or not
  (`.github/workflows/delete-closed-branch.yml`). Never reuse a branch whose PR was closed; protected
  branches and fork branches are left alone.
- **Force push**: Require explicit confirmation; prefer `--force-with-lease`
- **Blast radius**: Changes here affect every application consuming the packages

### Testing Strategy

- **Unit tests**: 100% coverage for public APIs
- **Integration tests**: Validate package interactions
- **Contract tests**: Ensure backward compatibility
- **Sample validation**: Samples must build and run successfully

### Test Writing Directives

- **Testing Framework**: xUnit
- **Mocking Framework**: NSubstitute
- **Fact Attribute**: All test methods must use `[Fact(DisplayName = "...")]` with a descriptive display name
- **Test Naming**: Test names must use PascalCase without underscores (e.g., `GetByIdWhenIdExistsReturnsEntity`)
- **Assertions**: Prefer raw assertions or use Shouldly

### Test Creation Rules

- **Ask before editing outside test library**: When creating tests, always ask for explicit permission before editing code outside of the test library. Test code should be isolated and not require modifications to production code.
- **Tests must pass**: When creating tests, do not consider the work done until all tests are passing. Partial test implementations or failing tests are not acceptable.
- **Revert on regression**: When editing existing test code, if tests that were previously passing begin to fail after the edit, immediately revert the changes or ask for guidance. Never leave tests in a failing state.
- **No base types in DI constructors**: Do not put any base type or collection of base type (like `string` or `List<string>`) on constructors for types that are created by dependency injection.

### Messaging Constraints

- **Integration events are immutable records** (`record`, `init`-only properties): never mutate one after raising it. In-memory queues share the same instance between modules.
- **Integration event handlers are idempotent**: delivery is at least once, and a message may be retried for some modules after others received it. Never assume a handler runs once per event.
- **Never drop a message silently**: a message leaves an outbox or inbox only when delivered or handled, or after being written to the module's error queue. A valid message that fails is retried (`RetryLaterAsync`), never dead-lettered; only invalid ones (unreadable, `PoisonMessageException`, validation failure) go to the error queue.

### Public API Standards

- **Documentation**: All public types and members must have XML documentation
- **Examples**: Include `<example>` tags in XML docs where helpful
- **Deprecation**: Use `[Obsolete]` attribute with clear migration path
- **Exceptions**: Document all exceptions that can be thrown

## Package Structure

### Package Naming

```
Polochon                    # Meta-package (depends on all)
Polochon.Abstractions          # Interfaces and DTOs
```

### Package Contents

Each package should include:
- **Source code**: Compiled assemblies
- **XML documentation**: Generated docs file
- **Source link**: For debugging support
- **Symbol package**: PDB files for debugging
- **README**: Package-specific documentation

## Samples

### Sample Projects

One shop (`samples/Shop`: a catalog, an orders and a notifications module), deployed three ways:

- **Monolith**: the catalog and orders modules in one ASP.NET Core process, local modules with in-memory queues (the notifications module has worker message handlers, so it cannot be local)
- **Microservices**: web hosts running the modules as Hosts, built from the same declarations (`AddShopModules`), plus an event bus host of facades; SQL Server outboxes, Azure Storage Queue inboxes, the notifications module's SQL Server inbox pair and Azure Storage Queue worker inbox pair (`docker-compose.yml`)
- **Worker**: a job running the notifications module as a Worker (`RunWorkerAsync`) on the worker inbox of the Microservices deployment

Samples reference `src/` projects, target `net10.0` only (`samples/Directory.Build.props`) and are in `Shinboku.Polochon.slnx`, so CI builds them. They create their databases and queues on first run: say so in comments, as an application would not.

### Sample Maintenance

- **Always working**: All samples must build and run
- **Documented**: Each sample has a README explaining its purpose
- **Tested**: Samples are validated in CI

## Documentation Standards

### Public Documentation (docs/)

- **API Reference**: Auto-generated from XML docs
- **Getting Started**: Step-by-step onboarding guide
- **Architecture**: High-level design decisions
- **Patterns**: Common patterns and best practices
- **Migration Guides**: For breaking changes

### Code Documentation

- **XML Documentation**: Required for all public APIs
- **Code comments**: Explain "why", not "what"
- **TODO comments**: Use `// TODO: <description>` format
- **HACK comments**: Use `// HACK: <description>` for temporary solutions

## Consumers

- **Dependency direction**: applications depend on this kernel, never the reverse: nothing here may reference an application
- **Distribution**: applications consume the `Shinboku.Polochon.*` NuGet packages; one may also reference these projects from source during development
- **Workspace instructions**: when this repository is checked out next to an application, an AGENTS.md in the enclosing folder may add workspace-wide directives; this file takes precedence for work in this repository

## Open Source Considerations

- **Public repository**: All code and documentation can be public
- **License**: Include appropriate OSS license (MIT, Apache 2.0, etc.)
- **Contributing**: CONTRIBUTING.md with contribution guidelines
- **Code of Conduct**: CODE_OF_CONDUCT.md for community standards
- **Issue tracking**: Use GitHub issues for bug reports and feature requests
- **Pull requests**: All changes via PR, code review required

## Quality Gates

- **Build**: All projects must build without warnings
- **Tests**: All tests must pass
- **Code analysis**: Run `dotnet format` and address warnings
- **Documentation**: All public APIs must be documented
- **Versioning**: Follow semantic versioning strictly
- **Changelog**: Maintain CHANGELOG.md for all releases

## Version Management

### Release Process

1. Update CHANGELOG.md with new version
2. Update version in all .csproj files
3. Create and push git tag: `v<major>.<minor>.<patch>`
4. CI/CD automatically builds and publishes packages
5. Create GitHub release with release notes

### Dependency Releases

Dependabot (`.github/dependabot.yml`) opens PRs against `Directory.Packages.props`. Merging one to
`master` runs `.github/workflows/dependency-release.yml`, which publishes a patch of **only** the packages
whose NuGet dependencies moved; the others keep their published version.

- **Code shipped**: the latest full release (`v<x.y.z>` tag) with master's central package versions, never
  master's unreleased code. A dependency update that needs code changes waits for the next full release.
- **Version**: the package's current version with the patch number bumped (`0.6.0` → `0.6.1`). Packages
  referencing a released Polochon package are released too, so their dependency floor follows.
- **Baseline**: the current version and its dependencies are read from nuget.org when it has the tagged
  version or a newer one, so a package published without (or with wrong) tags is never re-released under
  its version, which NuGet would silently keep.
- **Tags and changelog**: each released package gets a `<PackageId>/v<version>` tag and a GitHub release
  whose notes list its dependency changes (also in the package's `<PackageReleaseNotes>`).
- **Preview**: `pwsh eng/release/New-DependencyRelease.ps1` prints the plan locally, or run the workflow
  manually (dry run by default).
- **Full releases** must be newer than every `<PackageId>/v*` tag (checked by `release.yml`). Major
  dependency updates are not proposed by Dependabot: do them by hand, in a full release.

### Version Bumping Rules

- **Major**: Breaking changes to public APIs
- **Minor**: New features, backward compatible
- **Patch**: Bug fixes, backward compatible
