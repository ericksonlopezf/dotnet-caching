# CI/CD Pipelines & Quality Gates — `EricksonLopez.Caching`

This document describes the automated GitHub Actions workflows, compiler toolchain governance, quality gates, and supply chain security controls verified in `.github/workflows/*.yml`, `Directory.Build.props`, `global.json`, and `stryker-*.json`.

---

## 1. GitHub Actions Workflow Catalog

All third-party GitHub Actions are pinned to immutable 40-character commit SHAs, and workflows enforce least-privilege `permissions` blocks.

| Workflow | File | Real Triggers | Permissions | Secrets Referenced | Purpose |
|---|---|---|---|---|---|
| **CI** | `.github/workflows/ci.yml` | `push` (`main`), `pull_request` (`main`), `workflow_dispatch` | `contents: read` | None | Runs `verify-compliance.ps1`, `dotnet format --verify-no-changes`, Release build/test with Coverlet threshold check (`>=95%` line, `>=90%` branch), Linux `PublishAot=true` smoke test, and `dotnet pack` validation |
| **Repository Compliance & Quality Gate** | `.github/workflows/repo-compliance.yml` | `push` (`main`), `pull_request` (`main`), `workflow_dispatch` | `contents: read` | None | Runs `./scripts/verify-compliance.ps1 -RepoPath .`, Release build, unit tests, and NuGet package packing |
| **NativeAOT Smoke Test** | `.github/workflows/aot-smoke-test.yml` | `push` (`main`), `pull_request` (`main`), `workflow_dispatch` | `contents: read` | None | Installs `clang`/`lld`/`zlib1g-dev` on `ubuntu-latest`, publishes `tests/EricksonLopez.Caching.AotSmokeTest` with `-p:PublishAot=true -p:TrimmerSingleWarn=false -p:TreatWarningsAsErrors=true`, and executes the native binary |
| **Mutation Testing (Stryker)** | `.github/workflows/mutation-testing.yml` | `schedule` (`0 4 * * 1`), `workflow_dispatch`, `workflow_call` | `contents: read` (detect/mutation), `statuses: write`, `actions: read` (summary) | `SNK_KEY`, `GITHUB_TOKEN` | Detects affected packages via `scripts/detect-affected-projects.ps1`, runs Stryker.NET across `stryker-config.json` and `stryker-redis-config.json`, records summaries via `scripts/record-stryker-result.js`, and posts commit status `mutation-testing/stryker` |
| **Release Please** | `.github/workflows/release-please.yml` | `push` (`main`) | `contents: write`, `pull-requests: write`, `actions: write` (trigger job) | `GITHUB_TOKEN` (default) | Analyzes Conventional Commits using `.release-please-config.json` (`skip-changelog: true`) and `.release-please-manifest.json`, opens Release PRs updating `Directory.Build.props`, tags `vX.Y.Z`, and dispatches `publish.yml` |
| **Publish NuGet** | `.github/workflows/publish.yml` | `push` tags (`v*.*.*`), `workflow_dispatch` | `id-token: write`, `contents: write`, `attestations: write`, `statuses: read`, `actions: read` | `SNK_KEY`, `CODECOV_TOKEN` | Evaluates Stryker gate (`scripts/verify-mutation-gate.js`, invoking `mutation-testing.yml` if needed), runs `./scripts/verify-compliance.ps1`, restores `SNK_KEY`, builds/tests/packs both `.nupkg` packages, uploads OpenCover coverage to Codecov, generates Sigstore provenance attestations, logs in via NuGet OIDC, pushes to NuGet.org, and creates GitHub Releases on tag pushes |

---

## 2. Deterministic Build & Compiler Governance

- **Pinned SDK (`global.json`)**: `10.0.100` (`rollForward: latestFeature`, `allowPrerelease: false`).
- **Compiler & Language (`Directory.Build.props`)**:
  - `TargetFramework`: `net10.0`
  - `LangVersion`: `14.0`
  - `Nullable`: `enable`
  - `ImplicitUsings`: `disable`
  - `TreatWarningsAsErrors`: `true` (`WarningLevel: 5`, `AnalysisLevel: 10.0-recommended`, `EnforceCodeStyleInBuild: true`)
  - `GenerateDocumentationFile`: `true` for `src/` packages (`CS1591 = 0`)
  - `Deterministic`: `true` (`ContinuousIntegrationBuild=true` when `CI=true` or `GITHUB_ACTIONS=true`)
  - `EnablePackageValidation`: `true`, SourceLink (`Microsoft.SourceLink.GitHub`), `.snupkg` symbol packages
- **Central Package Management (`Directory.Packages.props`)**: `ManagePackageVersionsCentrally=true` pins all ecosystem, `Microsoft.Extensions.*`, `StackExchange.Redis`, and test dependencies.

---

## 3. Quality Gates

1. **Repository Compliance (`scripts/verify-compliance.ps1`)**: 11 automated checks covering `kebab-case.md` docs, MIT headers, ASCII `Erickson Lopez`, `Count == 1` top-level type per `.cs` file in `src/`, zero `[Obsolete]`, `<ImplicitUsings>disable</ImplicitUsings>`, `<NoWarn>` governance, `PackageProjectUrl` (`https://ericksonlopez.dev/caching`), `ericksonlopezf@gmail.com`, zero Spanish text in code/normative docs, case-sensitive Markdown links, Stryker thresholds, and workflow SHA pinning.
2. **Code Coverage**: `ci.yml` parses `coverage.cobertura.xml` and fails if either `EricksonLopez.Caching` or `EricksonLopez.Caching.Redis` drops below **95% line coverage** or **90% branch coverage**.
3. **Mutation Testing (`Stryker.NET`)**:
   - `stryker-config.json` (`EricksonLopez.Caching.csproj`) and `stryker-redis-config.json` (`EricksonLopez.Caching.Redis.csproj`) both enforce `high: 100`, `low: 98`, `break: 95`, `concurrency: 2`, `mutation-level: Standard`.
   - Deferred off PRs onto weekly Monday `04:00 UTC` schedules and pre-publish validation via `scripts/verify-mutation-gate.js` + `mutation-testing.yml`.
4. **Native AOT & Trim Guard**: `aot-smoke-test.yml` and `ci.yml` execute `dotnet publish -p:PublishAot=true -p:TrimmerSingleWarn=false -p:TreatWarningsAsErrors=true` against `EricksonLopez.Caching.AotSmokeTest`.

---

## 4. Branching, Release Strategy & Supply Chain Security

- **Branch Strategy**: Single protected trunk (`main`) verified across all CI triggers.
- **Release Strategy**: SemVer 2.0.0 governed by `release-please.yml` (Conventional Commits) with manually curated `CHANGELOG.md` (`skip-changelog: true`) and pre-release detection (`contains(steps.version.outputs.VERSION, '-')`).
- **Standard 2A Strong-Name Signing**:
  - `Directory.Build.props` enables full assembly signing (`<SignAssembly>true</SignAssembly>`, `<PublicSign>false</PublicSign>`) using the committed 596-byte RSA `PRIVATEKEYBLOB` keypair `EricksonLopez.snk` (`PublicKeyToken=f3a287785b2818a1`; signing is disabled only when `STRYKER_MUTATION_RUN=true`).
  - `publish.yml` verifies that `EricksonLopez.snk` is a valid full `PRIVATEKEYBLOB` (`Length >= 596`, header `0x07 0x02`) prior to packing and publishing.
- **NuGet Trusted Publishing (OIDC)**: `publish.yml` authenticates via `NuGet/login` (`id-token: write`, `user: ericksonlopezf`) with zero long-lived NuGet API keys.
- **Sigstore Build Provenance**: `actions/attest-build-provenance` attests all `./nupkgs/*.nupkg` artifacts. Consumers can verify provenance locally:
  ```bash
  gh attestation verify EricksonLopez.Caching.<version>.nupkg --owner ericksonlopezf
  ```
- **Vulnerability Auditing**: `<NuGetAudit>true</NuGetAudit>`, `<NuGetAuditMode>all</NuGetAuditMode>`, `<NuGetAuditLevel>low</NuGetAuditLevel>` in `Directory.Build.props`.

---

## 5. Pipeline Flow

```mermaid
flowchart LR
    Commit["Commit / PR to main"] --> CI["ci.yml & repo-compliance.yml"]
    CI --> Compliance["verify-compliance.ps1 + dotnet format"]
    Compliance --> BuildTest["Release Build + Unit/Integration Tests + Coverage Gate"]
    BuildTest --> AotSmoke["Native AOT Publish & Run (linux-x64)"]
    BuildTest --> PackCheck["dotnet pack Validation"]
    Commit --> WeeklyStryker["mutation-testing.yml (Weekly / Workflow Call)"]
    Commit --> ReleasePlease["release-please.yml (main push)"]
    ReleasePlease -->|"Merge Release PR / v*.*.* tag"| Publish["publish.yml"]
    Publish --> MutGate["verify-mutation-gate.js (>=95% break)"]
    MutGate --> FullSign["Restore SNK_KEY & Full-Sign Pack"]
    FullSign --> Sigstore["Sigstore Provenance Attestation"]
    Sigstore --> NuGetOIDC["NuGet OIDC Push & GitHub Release"]
```
