# Security Policy

## Supported Versions

The following table outlines the lifecycle and security update policy for `EricksonLopez.Caching`:

| Version | Target Frameworks | Status | Security Maintenance Level |
| :--- | :--- | :---: | :--- |
| **2.0.x** *(Candidate on `main`)* | `net10.0` (Modern LTS) | :white_check_mark: | Active Development & Security Hardening |
| **1.0.x** *(NuGet Baseline)* | Legacy v1 Baseline | :warning: | Published NuGet Baseline (superseded by `2.0.x` on `main`) |
| < 1.0.0 | Pre-release | :x: | Unsupported |

---

## Supply Chain Security

- **Dual Strong-Name Signing**: Local and PR builds compile with `<PublicSign>true</PublicSign>` using the public key blob in `EricksonLopez.snk`. Release builds in `.github/workflows/publish.yml` decode the private key from `${{ secrets.SNK_KEY }}` (`PublicSign=false`) and shred the temporary key file immediately afterward.
- **NuGet Trusted Publishing (OIDC)**: Packages are pushed via `NuGet/login` using short-lived GitHub Actions OIDC tokens (`id-token: write`) with zero long-lived NuGet API keys stored in secrets.
- **Sigstore Build Provenance**: `.github/workflows/publish.yml` generates SLSA provenance attestations using `actions/attest-build-provenance`. Verify downloaded packages via:
  ```bash
  gh attestation verify EricksonLopez.Caching.<version>.nupkg --owner ericksonlopezf
  ```
- **MSBuild Vulnerability Auditing**: `Directory.Build.props` enforces `<NuGetAudit>true</NuGetAudit>`, `<NuGetAuditMode>all</NuGetAuditMode>`, and `<NuGetAuditLevel>low</NuGetAuditLevel>`.

---

## Reporting a Vulnerability

We treat the security of our libraries with the highest priority. If you identify a potential security vulnerability, memory safety issue, or sensitive data leak in `EricksonLopez.Caching` or `EricksonLopez.Caching.Redis`, please follow this responsible disclosure procedure:

1. **Do NOT open a public GitHub issue or discussion** regarding the vulnerability.
2. Send an email directly to the project maintainer:
   - **Contact**: Erickson Lopez
   - **Email**: [ericksonlopezf@gmail.com](mailto:ericksonlopezf@gmail.com)
   - **Subject Line**: `[SECURITY VULNERABILITY] EricksonLopez.Caching - <Brief Description>`
3. Include detailed information to assist in reproducing and assessing the vulnerability:
   - Affected package name and version.
   - Minimal reproduction code or test scenario.
   - Potential attack vectors, preconditions, or impact analysis (e.g., cross-tenant cache pollution, denial-of-service via stampede).
   - Any proposed remediation or patches.

### Response Timeline

- **Initial Acknowledgment**: Within 48 hours of receipt.
- **Triage & Assessment**: Within 5 business days, including confirmation of severity and potential CVSS score.
- **Remediation & Patch Release**: Dependent on complexity; critical vulnerabilities will be addressed via hotfix releases on NuGet within 14 business days.
- **Public Disclosure**: Coordinated public disclosure after patched releases have been published to NuGet.org.

---

## Security Invariants

`EricksonLopez.Caching` enforces several security guarantees by design:
1. **Empty Prefix Protection**: Eviction by prefix (`RemoveByPrefixAsync`, `InvalidateByPrefixAsync`) strictly validates against `null`, empty, or whitespace-only inputs (`ArgumentException.ThrowIfNullOrWhiteSpace`), preventing unintended wildcard purges across multi-tenant keyspaces.
2. **Fail-Closed Keyspace Scoping (`TenantPartitionedCacheProvider`)**: URL-encodes tenant IDs and tags via `Uri.EscapeDataString` and fails closed with `InvalidOperationException` when the tenant resolver returns `null`, empty, or whitespace.
3. **Distributed Single-Flight Lease Safety**: Distributed stampede locks in Redis utilize `Guid.CreateVersion7()` ownership tokens and atomic Lua script releases (`UnlockLuaScript`), scoped strictly to best-effort cache-aside computation (not transactional mutual exclusion).
4. **Native AOT & PII Telemetry Redaction**: Core providers are trim-compatible when configured with a source-generated `JsonSerializerContext` (`EX-AOT-PARTIAL` applies to `AddMicrosoftHybridCache()` fallback and `SystemTextJsonCacheSerializer.Default`). `CacheDiagnostics.IncludeSensitiveKeyTags` defaults to `false`, redacting `cache.key` span tags to `"[redacted]"`.
