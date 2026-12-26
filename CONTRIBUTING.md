# Contributing to EricksonLopez.Caching

Thank you for your interest in contributing to **`EricksonLopez.Caching`**! We welcome bug reports, documentation enhancements, feature proposals, and pull requests.

As a high-performance **Tier L2** cross-cutting infrastructure library, all contributions must respect our architectural invariants, explicit import conventions, and strict quality standards.

---

## Code of Conduct

All contributors and maintainers are expected to uphold the [Contributor Covenant Code of Conduct](CODE_OF_CONDUCT.md). Please report unacceptable behavior to [ericksonlopezf@gmail.com](mailto:ericksonlopezf@gmail.com).

---

## Architectural Invariants & Rules

Before opening a pull request, ensure your proposed changes adhere to the following rules:

1. **Railway-Oriented Result Paradigm**:
   - All cache methods return `Task<Result<T>>` or `Task<Result<bool>>`.
   - Never throw exceptions for cache misses, network timeouts, or transient backend unavailability. Return explicit `Error.Failure` or appropriate result values.
2. **Native AOT & Trimming Compatibility (`Partial` Overall)**:
   - `IsAotCompatible=true` and `EnableTrimAnalyzer=true` are active across all libraries under `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
   - Core providers (`MemoryCacheProvider`, `HybridCacheProvider`, `TenantPartitionedCacheProvider`, `RedisCacheProvider`) are reflection-free when configured with a source-generated `JsonSerializerContext` (`EX-AOT-PARTIAL` applies only to the `AddMicrosoftHybridCache()` reflection fallback and `SystemTextJsonCacheSerializer.Default`).
3. **Explicit Imports & Compiler Pinning**:
   - `<ImplicitUsings>disable</ImplicitUsings>`, `<Nullable>enable</Nullable>`, `<LangVersion>14.0</LangVersion>`, and `global.json` SDK `10.0.100` are strictly enforced.
4. **One Type Per File (`Count == 1`)**:
   - Every `.cs` file in `src/` must declare strictly one top-level type matching the filename.
5. **Roy Osherove Test Naming**:
   - Test methods must follow `UnitOfWork_ScenarioUnderTest_ExpectedBehavior` (`Method_Scenario_Result`).
4. **License Header**:
   - Every `.cs` source file must begin with the exact copyright banner:
     ```csharp
     // Copyright © Erickson Lopez. MIT License.
     ```
5. **XML Documentation (CS1591)**:
   - All public types, constructors, methods, properties, and parameters must be documented with comprehensive XML doc comments (`<summary>`, `<param>`, `<returns>`, `<exception>`).
   - Warning `CS1591` is strictly treated as an error and must never be suppressed.
6. **No Obsolete APIs**:
   - Usage of `[Obsolete]` is prohibited across the repository.
7. **Zero-Allocation Logging**:
   - Use compile-time `[LoggerMessage]` source generation for all logging definitions.

---

## Development Workflow

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download) (`10.0.100` pinned in `global.json`).
- Git.
- Optional: Docker (for testing against a local Redis instance).

### Local Setup
```bash
git clone https://github.com/ericksonlopezf/dotnet-caching.git
cd dotnet-caching
dotnet restore EricksonLopez.Caching.slnx
dotnet build EricksonLopez.Caching.slnx -c Release -warnaserror
dotnet test EricksonLopez.Caching.slnx -c Release
dotnet run --project samples/EricksonLopez.Caching.Showcase/EricksonLopez.Caching.Showcase.csproj -c Release -- --all
./scripts/verify-compliance.ps1 -RepoPath .
```

### Code Formatting
Ensure all code conforms to the repository's `.editorconfig` rules:
```bash
dotnet format --verify-no-changes
```

### Branching Model
- `main`: Protected trunk containing production releases.
- Feature branches: Use descriptive kebab-case naming, e.g., `feature/redis-distributed-lock`, `fix/empty-prefix-guard`.

---

## Pull Request Checklist

When submitting a pull request, ensure:

- [ ] All unit and integration tests pass locally on .NET 10.0 (`dotnet test EricksonLopez.Caching.slnx -c Release`).
- [ ] Showcase runs cleanly (`dotnet run --project samples/EricksonLopez.Caching.Showcase/EricksonLopez.Caching.Showcase.csproj -c Release -- --all`).
- [ ] Repository compliance passes with 0 violations (`./scripts/verify-compliance.ps1 -RepoPath .`).
- [ ] Code formatting complies with `.editorconfig` (`dotnet format --verify-no-changes`).
- [ ] No compiler warnings or trimmer warnings exist (`dotnet build -c Release -warnaserror`, `CS1591 = 0`).
- [ ] All public APIs have XML documentation comments.
- [ ] Every `.cs` file has the `// Copyright © Erickson Lopez. MIT License.` header and `Count == 1` type parity in `src/`.
- [ ] New features include comprehensive unit tests and Stryker mutation score `>= 95%` (`stryker-config.json` / `stryker-redis-config.json`).
- [ ] Any documentation changes use **kebab-case** filenames and technical English only, matching `.github/PULL_REQUEST_TEMPLATE.md`.

---

## Contact & Questions

For questions or design discussions, open a [GitHub Issue](https://github.com/ericksonlopezf/dotnet-caching/issues) or reach out directly to the maintainer at [ericksonlopezf@gmail.com](mailto:ericksonlopezf@gmail.com).
