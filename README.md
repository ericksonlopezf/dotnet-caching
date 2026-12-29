# EricksonLopez.Caching

High-throughput, multi-tier caching engine with dual-scope stampede protection, tag-based invalidation, and Native AOT-compatible core (`Partial` via `EX-AOT-PARTIAL`) for .NET 10.

[![CI](https://img.shields.io/github/actions/workflow/status/ericksonlopezf/dotnet-caching/ci.yml?branch=main&style=for-the-badge&logo=githubactions&logoColor=white&label=CI)](https://github.com/ericksonlopezf/dotnet-caching/actions)
[![Coverage](https://img.shields.io/badge/Coverage-99.3%25-brightgreen?style=for-the-badge&logo=codecov&logoColor=white)](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/validation-report.md)
[![Quality Gate](https://img.shields.io/badge/Quality_Gate-Passed-brightgreen?style=for-the-badge&logo=sonarqube&logoColor=white)](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/validation-report.md)
[![Mutation Score](https://img.shields.io/badge/Mutation_Score-95.5%25-green?style=for-the-badge&logo=stryker&logoColor=white)](https://github.com/ericksonlopezf/dotnet-caching/blob/main/stryker-config.json)
[![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Caching?style=for-the-badge&logo=nuget&logoColor=white&color=512BD4)](https://www.nuget.org/packages/EricksonLopez.Caching)
[![NuGet Downloads](https://img.shields.io/nuget/dt/EricksonLopez.Caching?style=for-the-badge&logo=nuget&logoColor=white&color=004880)](https://www.nuget.org/packages/EricksonLopez.Caching)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg?style=for-the-badge)](https://github.com/ericksonlopezf/dotnet-caching/blob/main/LICENSE)
[![.NET](https://img.shields.io/badge/.NET_10_LTS-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-Partial_(Core_100%25)-yellowgreen?style=for-the-badge)](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot)

---

**`EricksonLopez.Caching`** is a multi-tier caching engine for **.NET 10 LTS** (`net10.0`) microservices and concurrent multi-tenant workloads. It prevents cache stampedes (thundering herd), eliminates unhandled infrastructure exceptions from domain workflows via `Result<T>` return paths, and guards multi-tenant backends with atomic tag invalidation and prefix evictions. With dual-scope single-flight synchronization (keyed `SemaphoreSlim` in L1 memory and atomic Redis `SETNX` lock leases with Lua scripts in L2), a reflection-free Native AOT-compatible core (`Partial` overall via `EX-AOT-PARTIAL`), tiered TTL coordination, and OpenTelemetry instrumentation, it maintains deterministic bounds under concurrent load.

---

## Table of Contents

- [What Problem It Solves](#-what-problem-it-solves)
  - [Traditional Caching Anti-Patterns & Operational Hazards](#traditional-caching-anti-patterns--operational-hazards)
  - [How EricksonLopez.Caching Eliminates These Hazards](#how-ericksonlopezcaching-eliminates-these-hazards)
- [Key Features](#-key-features)
- [Ecosystem](#-ecosystem)
- [Documentation](#-documentation)
  - [Step-by-Step Interactive Showcase (Samples: Levels 00 to 11)](#-step-by-step-interactive-showcase-samples-levels-00-to-11)
  - [Technical Reference & Architecture Guides](#-technical-reference--architecture-guides)
- [Installation](#-installation)
  - [Core Package (Required)](#core-package-required)
  - [Distributed Redis Provider (Optional)](#distributed-redis-provider-optional)
- [Quick Start](#-quick-start)
  - [1. In-Memory Cache with Single-Flight Stampede Protection](#1-in-memory-cache-with-single-flight-stampede-protection)
  - [2. Multi-Tier Hybrid Cache with Independent L1/L2 TTLs](#2-multi-tier-hybrid-cache-with-independent-l1l2-ttls)
  - [3. Multi-Key Tagged Invalidation for Domain Projections](#3-multi-key-tagged-invalidation-for-domain-projections)
  - [4. Scoped Invalidation in Application Handlers](#4-scoped-invalidation-in-application-handlers)
  - [5. Resilient Fail-Safe Stale Cache Serving](#5-resilient-fail-safe-stale-cache-serving)
- [Core Use Cases](#-core-use-cases)
  - [Use Case 1: High-Concurrency Catalog Reads (PostgreSQL Stampede Shield)](#use-case-1-high-concurrency-catalog-reads-postgresql-stampede-shield)
  - [Use Case 2: Multi-Tenant Key Isolation with Scoped Prefix Eviction](#use-case-2-multi-tenant-key-isolation-with-scoped-prefix-eviction)
  - [Use Case 3: CQRS Query Handler with Functional Result Control Flow](#use-case-3-cqrs-query-handler-with-functional-result-control-flow)
  - [Use Case 4: CQRS Command Handler with Tagged Multi-Projection Eviction](#use-case-4-cqrs-command-handler-with-tagged-multi-projection-eviction)
  - [Use Case 5: Distributed Multi-Instance Redis Locking with Local Fallback](#use-case-5-distributed-multi-instance-redis-locking-with-local-fallback)
  - [Use Case 6: Resilient Stale-While-Revalidate Fallback for High Availability](#use-case-6-resilient-stale-while-revalidate-fallback-for-high-availability)
- [Configuration & Integrations](#-configuration--integrations)
  - [Dependency Injection Setup](#dependency-injection-setup)
  - [ASP.NET Core & Minimal APIs Integration](#aspnet-core--minimal-apis-integration)
  - [Custom Connection Multiplexer Integration](#custom-connection-multiplexer-integration)
  - [Native AOT & Source-Generated Serialization](#native-aot--source-generated-serialization)
  - [OpenTelemetry & Metrics Instrumentation](#opentelemetry--metrics-instrumentation)
  - [Zero-Allocation High-Performance Structured Logging](#zero-allocation-high-performance-structured-logging)
- [Testing & Quality](#-testing--quality)
  - [Test Suite Execution](#test-suite-execution)
  - [Deterministic Time Testing with TimeProvider](#deterministic-time-testing-with-timeprovider)
  - [Architectural Fitness Functions (System.Reflection)](#architectural-fitness-functions-systemreflection)
  - [Certified Coverage & Stryker Mutation Testing](#certified-coverage--stryker-mutation-testing)
- [Performance Benchmarks](#-performance-benchmarks)
  - [Verified Allocation & Fast-Path Profile](#verified-allocation--fast-path-profile)
  - [Stampede Protection Under Contention](#stampede-protection-under-contention)
- [Compatibility & Technical Matrix](#-compatibility--technical-matrix)
  - [Target Framework & Runtime Support](#target-framework--runtime-support)
  - [Error Taxonomy & Functional Result Mapping](#error-taxonomy--functional-result-mapping)
- [Architecture & Design Principles](#-architecture--design-principles)
  - [Multi-Tier Read Flow & Stampede Resolution](#multi-tier-read-flow--stampede-resolution)
  - [Cache Entry Lifecycle & Fail-Safe State Machine](#cache-entry-lifecycle--fail-safe-state-machine)
  - [Distributed Caching Guarantees](#distributed-caching-guarantees)
- [Best Practices & Anti-Patterns](#-best-practices--anti-patterns)
- [Troubleshooting & Common Pitfalls](#-troubleshooting--common-pitfalls)
  - [1. ArgumentException: Invalid Cache Prefix or Tag](#1-argumentexception-invalid-cache-prefix-or-tag)
  - [2. Transient Redis Connection Failures](#2-transient-redis-connection-failures)
  - [3. Native AOT Trimming Warnings (IL2026, IL3050)](#3-native-aot-trimming-warnings-il2026-il3050)
  - [4. Distributed Lock Wait Timeouts](#4-distributed-lock-wait-timeouts)
- [Part of the EricksonLopez Ecosystem](#-part-of-the-ericksonlopez-ecosystem)
- [Contributing](#-contributing)
  - [Prerequisites](#prerequisites)
  - [Local Development Workflow](#local-development-workflow)
- [License](#-license)

---

## 🎯 What Problem It Solves

### Traditional Caching Anti-Patterns & Operational Hazards

1. **The Cache Stampede (Thundering Herd) Disaster**: In standard caching implementations (`IMemoryCache`, `IDistributedCache`), when a heavily trafficked cache key expires, thousands of concurrent requests observe a cache miss simultaneously. Each thread independently invokes the expensive factory function, flooding downstream databases (e.g. PostgreSQL, SQL Server) with identical queries, causing connection pool exhaustion, latency spikes, and cascading outages.
2. **Infrastructure Exceptions Crashing Business Workflows**: Redis socket disconnects, command timeouts, and serialization errors frequently leak unhandled exceptions directly into application command and query handlers. Business operations crash instead of gracefully degrading to local caches or serving stale data.
3. **Accidental Full-Cache Wipeouts**: Naive prefix-eviction APIs that accept empty strings (`""`) or whitespace without validation inadvertently match every key in the keyspace via string scanning or Redis wildcards, wiping out entire multi-tenant caches in production.
4. **L1/L2 Desynchronization and Cold-Start Latency**: Managing both local memory and distributed Redis manually leads to complex, error-prone boilerplate. Developers struggle to establish independent TTL policies (e.g. fast 30-second RAM cache vs. 2-hour Redis cache) without risking memory bloat or serving corrupted projections.
5. **Runtime Reflection Breaking Native AOT**: Traditional caching frameworks rely heavily on unconstrained runtime reflection and binary formatters for serialization. When deployed to Native AOT (`PublishAot=true`), these libraries fail at runtime due to trimmer optimization (`IL2026`, `IL3050`).

### How EricksonLopez.Caching Eliminates These Hazards

- **Dual-Scope Single-Flight Synchronization**: Concurrent requests for the same key are coordinated through keyed `SemaphoreSlim` instances in local memory and distributed `SETNX` lock leases with unique cryptographic tokens and non-blocking Lua scripts in Redis. The factory executes **exactly once per cold key**, regardless of concurrency volume.
- **Railway-Oriented Functional Control Flow**: Every API returns `Result<T>` or `Result<bool>` (via `EricksonLopez.Result`). Network interruptions, timeouts, and cache misses never throw raw infrastructure exceptions; failure modes are explicit, typed, and composable.
- **Strict Precondition Guarding**: Prefix and tag invalidation strictly rejects `null`, empty, or whitespace inputs (`ArgumentException.ThrowIfNullOrWhiteSpace`), preventing inadvertent whole-cache purges at compile and runtime boundaries.
- **Coordinated Tiered Expiration (`HybridCacheEntryOptions`)**: Decouples local L1 memory TTL from distributed L2 Redis TTL, enabling ultra-fast in-process reads with long-term distributed durability and automatic L2-to-L1 promotion.
- **Native AOT-Compatible Core (`Partial` Overall)**: Reflection-free core providers (`MemoryCacheProvider`, `HybridCacheProvider`, `TenantPartitionedCacheProvider`, `RedisCacheProvider`) with pluggable `ICacheSerializer` abstraction, validated on `.NET 10 LTS` (`net10.0`) (`EX-AOT-PARTIAL` applies only to the `AddMicrosoftHybridCache()` reflection fallback and `SystemTextJsonCacheSerializer.Default`).

---

## ⚡ Key Features

- 🛡️ **Dual-Scope Stampede Protection**: Single-flight execution guaranteed locally via per-key `SemaphoreSlim` and across distributed clusters via atomic Redis `SETNX` lease locking with non-blocking Lua release scripts.
- ⚡ **Multi-Tier Hybrid Coordination (`HybridCacheProvider`)**: Combines fast local in-process memory (L1) with distributed Redis (L2), featuring independent TTL durations (`HybridCacheEntryOptions`) and automatic L2→L1 read promotion.
- 🧱 **Functional Control Flow (`Result<T>`)**: Zero infrastructure exceptions thrown to callers. All misses and errors return strongly-typed `Result<T>` and `Result<bool>` primitives.
- 🏷️ **Multi-Key Tagged Invalidation (`ITaggedCacheProvider`)**: Group and atomically evict disparate cache projections using domain tags, powered by non-blocking Redis Lua scripts (`SMEMBERS` + `UNLINK`) and thread-safe concurrent memory indices.
- 🚫 **Precondition Safety**: Hardened against disastrous whole-cache wipeouts by rejecting empty or whitespace prefixes and tags with `ArgumentException.ThrowIfNullOrWhiteSpace`.
- 🔄 **Fail-Safe Stale Serving (`FailSafeMaxStale`)**: Resilient fallback that serves expired cache entries within a configurable stale window if the underlying database factory fails.
- 🔌 **Pluggable & AOT-Safe Serialization (`ICacheSerializer`)**: Comes with `SystemTextJsonCacheSerializer` supporting source-generated `JsonSerializerContext` for reflection-free Native AOT execution (`EX-AOT-PARTIAL` applies when falling back to `SystemTextJsonCacheSerializer.Default` or `AddMicrosoftHybridCache()` without a context).
- 🔁 **Self-Contained Transient Resilience**: Built-in exponential backoff and retry loop for transient Redis socket disconnects, governed by `MaxRetries` and `RetryDelay`, with zero external dependencies.
- 📊 **In-Box OpenTelemetry Observability**: Native metric instrumentation via `System.Diagnostics.Metrics` (`Meter`: `"EricksonLopez.Caching"`) tracking hits, misses, stampedes prevented, evictions, and infrastructure errors.
- 📝 **Zero-Allocation Structured Logging**: High-performance logging utilizing compile-time `[LoggerMessage]` source generation for zero garbage collection overhead.

---

## 📦 Ecosystem

| Package | Version | Description |
|---|---|---|
| [`EricksonLopez.Caching`](https://www.nuget.org/packages/EricksonLopez.Caching) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Caching?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Caching) | Core library: in-memory engine, multi-tier hybrid cache, tag/prefix invalidation, OpenTelemetry metrics, and Native AOT core. |
| [`EricksonLopez.Caching.Redis`](https://www.nuget.org/packages/EricksonLopez.Caching.Redis) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Caching.Redis?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Caching.Redis) | Distributed L2 Redis provider: atomic Lua scripts for stampede leases, tag eviction, and transient retry resilience. |

---

## 📚 Documentation

> 🌐 **Official Portal & Landing:** [ericksonlopez.dev/libraries/caching](https://ericksonlopez.dev/libraries/caching/) · [Conceptual Docs](https://ericksonlopez.dev/docs/caching/) · [API Reference](https://ericksonlopez.dev/api-reference/caching/)  
> 📚 **Repository Documentation Hub:** [`docs/`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/readme.md)

### 🎓 Step-by-Step Interactive Showcase (Samples: Levels 00 to 11)

The repository provides a 12-level runnable C# showcase under [`samples/EricksonLopez.Caching.Showcase`](https://github.com/ericksonlopezf/dotnet-caching/tree/main/samples/EricksonLopez.Caching.Showcase) (alongside supporting narrative guides in [`docs/showcase/`](https://github.com/ericksonlopezf/dotnet-caching/tree/main/docs/showcase)). Run the non-interactive showcase end-to-end (completes locally in < 1 second with zero external dependencies):

```bash
dotnet run --project samples/EricksonLopez.Caching.Showcase/EricksonLopez.Caching.Showcase.csproj -c Release -- --all
```

| Level | Topic | Reference |
|---|---|---|
| **Level 00** | **Conceptual & Invariant Foundation** | [`Level00_Conceptual.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level00_Conceptual.cs) · [Architectural Justification](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/architectural-justification.md) |
| **Level 01** | **Quick Start** | [`Level01_QuickStart.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level01_QuickStart.cs) · [Quick Start Guide](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/quick-start.md) |
| **Level 02** | **Configuration, Guards & AOT Serialization** | [`Level02_Configuration.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level02_Configuration.cs) · [API Inventory](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/api-inventory.md) |
| **Level 03** | **Real-World Use Cases & Stampede Protection** | [`Level03_RealWorldUseCases.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level03_RealWorldUseCases.cs) · [Cookbook](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/cookbook.md) |
| **Level 04** | **Hybrid, MicrosoftHybrid & Multi-Tenant Integration** | [`Level04_AdvancedIntegration.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level04_AdvancedIntegration.cs) · [Functional Map](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/functional-map.md) |
| **Level 05** | **Processing Mechanics, Fail-Safe & Compaction** | [`Level05_Processing.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level05_Processing.cs) · [Architecture Guide](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/architecture.md) |
| **Level 06** | **Fault Models, Error Handling & Recovery** | [`Level06_ErrorHandling.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level06_ErrorHandling.cs) · [Troubleshooting](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/troubleshooting.md) |
| **Level 07** | **Scalability, Batching & `IBufferDistributedCache`** | [`Level07_Scalability.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level07_Scalability.cs) · [Performance Profile](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/performance.md) |
| **Level 08** | **Custom Extensibility & OpenTelemetry Diagnostics** | [`Level08_Customization.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level08_Customization.cs) · [API Reference](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/api-reference.md) |
| **Level 09** | **Dependency Injection & Satellite Adapters** | [`Level09_DependencyInjection.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level09_DependencyInjection.cs) · [Getting Started](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/getting-started.md) |
| **Level 10** | **Enterprise Reference Architecture** | [`Level10_EnterpriseArchitecture.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level10_EnterpriseArchitecture.cs) · [Best Practices](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/best-practices.md) |
| **Level 11** | **Comprehensive 100% API Coverage Gate** | [`Level11_ComprehensiveApiCoverage.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/samples/EricksonLopez.Caching.Showcase/Levels/Level11_ComprehensiveApiCoverage.cs) · [Validation Report](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/validation-report.md) |

### 📖 Technical Reference & Architecture Guides

- [**Getting Started**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/getting-started.md) · [**Quickstart**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/quickstart.md) — Installation, DI setup, and core `Result<T>` cache patterns.
- [**Architecture Guide**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/architecture.md) · [**Functional Map**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/functional-map.md) — Archetype II transition pipeline, 5 formal invariant axes, and Mermaid architecture diagrams.
- [**Cookbook**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/cookbook.md) · [**API Reference**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/api-reference.md) · [**API Inventory**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/api-inventory.md) — Production recipes, 12-section Microsoft Learn API reference, and 9-column AST inventory.
- [**Best Practices**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/best-practices.md) · [**Performance**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/performance.md) · [**Troubleshooting**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/troubleshooting.md) · [**FAQ**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/faq.md) — Operational tuning, BenchmarkDotNet profiles, and common error remediation.
- [**Architectural Justification & Invariants**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/architectural-justification.md) — Multi-tenant backend protection, the 5 core invariants, and why BCL caching primitives are insufficient.
- [**Architectural Decision Records (ADRs)**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/adr/readme.md) — Canonical catalog of 6 ADRs covering memory caching, Redis stampede leases, tag invalidation, and boundary decoupling:
  - [ADR-001: Core Cache Architecture & Functional Invariants](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/adr/adr-001-cache-architecture.md)
  - [ADR-002: Package Existence & Invariant Justification](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/adr/adr-002-package-existence-justification.md)
  - [ADR-003: Distributed Stampede Protection Strategy](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/adr/adr-003-distributed-stampede-protection.md)
  - [ADR-004: L1/L2 TTL Separation and Graceful Degradation](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/adr/adr-004-l1-l2-ttl-separation.md)
  - [ADR-005: Tag-Based Invalidation Strategy](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/adr/adr-005-tag-based-invalidation.md)
  - [ADR-006: Exclusion of Redis Pub/Sub Backplane from Core](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/adr/adr-006-backplane-excluded-from-core.md)
- [**v2.0.0 Migration Guide (`MicrosoftHybridCacheProvider` & Breaking Changes)**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/migration-v2.md) — Upgrade steps from `v1.0.0` to `v2.0.0`, including `MicrosoftHybridCacheProvider` and `RedisDistributedCache`.
- [**Quality & Verification Report**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/validation-report.md) — Empirical validation checklist, 100% Showcase AST coverage, and compliance gates.
- [**CI/CD & Quality Gates**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/cicd.md) — GitHub Actions workflows, Stryker.NET (`≥ 95%`), Sigstore provenance, and NuGet OIDC publishing.
- [**Release Changelog**](https://github.com/ericksonlopezf/dotnet-caching/blob/main/CHANGELOG.md) — Full semver release history and migration guides.

---

## 📥 Installation

Install the required packages using the .NET CLI or NuGet Package Manager:

### Core Package (Required)

Contains the in-memory cache engine, multi-tier hybrid coordinator, tagging contracts, and OpenTelemetry instrumentation:

```bash
dotnet add package EricksonLopez.Caching
```

### Distributed Redis Provider (Optional)

Required for multi-node deployments utilizing Redis as an L2 distributed cache:

```bash
dotnet add package EricksonLopez.Caching.Redis
```

---

## 🚀 Quick Start

### 1. In-Memory Cache with Single-Flight Stampede Protection

Protect high-throughput operations from stampedes by invoking `GetOrCreateAsync`. Concurrent requests for cold keys execute the factory delegate exactly once:

```csharp
using System;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

// Instantiate in-memory provider (or resolve from DI)
ICacheProvider cache = new MemoryCacheProvider();

// 100 concurrent threads requesting this key will trigger the factory delegate only once
Result<ProductDto> result = await cache.GetOrCreateAsync(
    key: "products:sku:48291",
    factory: async cancellationToken =>
    {
        // Expensive database call (e.g. Dapper, EF Core)
        return await database.LoadProductBySkuAsync("48291", cancellationToken);
    },
    options: CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));

if (result.IsSuccess)
{
    Console.WriteLine($"Product retrieved: {result.Value.Name}");
}
```

### 2. Multi-Tier Hybrid Cache with Independent L1/L2 TTLs

Configure local in-memory caching (L1) with short TTL alongside a distributed Redis cache (L2) with longer TTL:

```csharp
using System;
using EricksonLopez.Caching;

// 30 seconds in local memory (ultra-fast RAM), 2 hours in Redis (cluster persistence)
var options = HybridCacheEntryOptions.FromDurations(
    localDuration: TimeSpan.FromSeconds(30),
    distributedDuration: TimeSpan.FromHours(2));

var result = await hybridCache.GetOrCreateAsync(
    key: "catalog:categories:tree",
    factory: ct => LoadCategoryTreeFromDatabaseAsync(ct),
    options: options);
```

### 3. Multi-Key Tagged Invalidation for Domain Projections

Associate cache entries with domain tags and invalidate all related denormalized projections in one atomic operation:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using Microsoft.Extensions.DependencyInjection;

public static class TaggingExamples
{
    public static async Task ExampleAsync(
        IServiceProvider serviceProvider,
        OrderSummary orderSummary,
        InvoiceData invoiceData,
        CancellationToken ct)
    {
        ITaggedCacheProvider taggedCache = serviceProvider.GetRequiredService<ITaggedCacheProvider>();

        // Cache individual projections associated with domain tags
        await taggedCache.SetWithTagsAsync(
            key: "order:1042:summary",
            value: orderSummary,
            tags: ["order:1042", "customer:883", "tenant:east"],
            cancellationToken: ct);

        await taggedCache.SetWithTagsAsync(
            key: "order:1042:invoice",
            value: invoiceData,
            tags: ["order:1042", "customer:883"],
            cancellationToken: ct);

        // When order 1042 is updated, invalidate all its projections atomically:
        var evictResult = await taggedCache.RemoveByTagAsync("order:1042", ct);
    }
}
```

### 4. Scoped Invalidation in Application Handlers

Inject `ICacheInvalidator` into application command handlers to keep domain write paths decoupled from cache storage internals:

```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Result;

public class UpdateTenantCommandHandler(ICacheInvalidator cacheInvalidator, ITenantRepository repository)
{
    public async Task<Result<bool>> Handle(UpdateTenantCommand command, CancellationToken ct)
    {
        await repository.UpdateAsync(command.Tenant, ct);

        // Invalidate all keys matching the tenant prefix
        return await cacheInvalidator.InvalidateByPrefixAsync($"tenant:{command.Tenant.Id}:", ct);
    }
}
```

### 5. Resilient Fail-Safe Stale Cache Serving

Tolerate downstream database failures by allowing the cache to serve expired entries within a defined stale grace window:

```csharp
using System;
using EricksonLopez.Caching;

// 5 minutes fresh TTL; if database factory fails thereafter, serve stale data for up to 1 hour
var options = CacheEntryOptions.FromAbsoluteWithFailSafe(
    duration: TimeSpan.FromMinutes(5),
    maxStale: TimeSpan.FromHours(1));

var result = await cache.GetOrCreateAsync(
    key: "exchange-rates:usd-eur",
    factory: ct => FetchExternalRatesApiAsync(ct),
    options: options);
```

---

## 💡 Core Use Cases

### Use Case 1: High-Concurrency Catalog Reads (PostgreSQL Stampede Shield)

In e-commerce flash sales or high-frequency catalogs, a cold cache key can trigger hundreds of simultaneous database queries. `EricksonLopez.Caching` ensures that only one thread queries the database, while remaining concurrent callers await the synchronized result without contention:

```csharp
public async Task<Result<ProductCatalogView>> GetCatalogViewAsync(string categoryId, CancellationToken ct)
{
    return await _cache.GetOrCreateAsync(
        key: $"catalog:category:{categoryId}:view",
        factory: async token =>
        {
            using var connection = _dbConnectionFactory.CreateReadOnlyConnection();
            return await connection.QuerySingleAsync<ProductCatalogView>(
                "SELECT * FROM v_catalog_categories WHERE id = @Id",
                new { Id = categoryId });
        },
        options: CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(15)),
        cancellationToken: ct);
}
```

### Use Case 2: Multi-Tenant Key Isolation with Scoped Prefix Eviction

Multi-tenant architectures require isolating keyspaces so tenants can never read or poison another tenant's cache entries. `TenantPartitionedCacheProvider` wraps any `ICacheProvider` / `ITaggedCacheProvider` and automatically prefixes keys (`tenant:{sanitizedTenantId}:{key}`) and tags (`tenant:{sanitizedTenantId}:tag:{tag}`), resolving the active tenant ID once per operation:

```csharp
using EricksonLopez.Caching;
using EricksonLopez.Result;

// Wrap your underlying provider with TenantPartitionedCacheProvider:
var tenantCache = new TenantPartitionedCacheProvider(
    innerProvider: hybridCache,
    tenantIdResolver: () => tenantContextAccessor.Current?.TenantId?.Value);

// Automatically stored under "tenant:acme-corp:settings:billing"
await tenantCache.SetAsync("settings:billing", billingConfig);

// Purge an entire tenant's cached data upon subscription changes or compliance purges:
public async Task<Result<bool>> PurgeTenantCacheAsync(string tenantId, CancellationToken ct)
{
    // ArgumentException.ThrowIfNullOrWhiteSpace guarantees tenantId cannot be empty or whitespace
    return await _cacheInvalidator.InvalidateByPrefixAsync($"tenant:{Uri.EscapeDataString(tenantId)}:", ct);
}
```

### Use Case 3: CQRS Query Handler with Functional Result Control Flow

Integrating caching directly into `EricksonLopez.Mediator` query handlers using `Result<T>` enables Railway-Oriented Programming without `try/catch` infrastructure blocks:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Caching;
using EricksonLopez.Mediator;
using EricksonLopez.Result;

public sealed record CustomerProfileDto(Guid CustomerId, string DisplayName, string Tier);

public sealed record GetCustomerProfileQuery(Guid CustomerId) : IQuery<Result<CustomerProfileDto>>;

public interface ICustomerRepository
{
    Task<CustomerProfileDto> GetProfileByIdAsync(Guid customerId, CancellationToken ct);
}

public sealed class GetCustomerProfileHandler(
    ICacheProvider cache,
    ICustomerRepository repository) : IQueryHandler<GetCustomerProfileQuery, Result<CustomerProfileDto>>
{
    public async ValueTask<Result<CustomerProfileDto>> Handle(
        GetCustomerProfileQuery query,
        CancellationToken cancellationToken)
    {
        return await cache.GetOrCreateAsync(
            key: $"customer:{query.CustomerId}:profile",
            factory: ct => repository.GetProfileByIdAsync(query.CustomerId, ct),
            options: CacheEntryOptions.FromSliding(TimeSpan.FromMinutes(30)),
            cancellationToken: cancellationToken);
    }
}
```

### Use Case 4: CQRS Command Handler with Tagged Multi-Projection Eviction

When a customer profile changes, multiple disparate read models (e.g. customer profile, customer billing summary, order header) must be evicted simultaneously across the cluster:

```csharp
using EricksonLopez.Caching;
using EricksonLopez.Mediator;
using EricksonLopez.Result;

public sealed class UpdateCustomerAddressHandler(
    ICacheInvalidator invalidator,
    ICustomerRepository repository) : ICommandHandler<UpdateCustomerAddressCommand, Result<bool>>
{
    public async ValueTask<Result<bool>> Handle(
        UpdateCustomerAddressCommand command,
        CancellationToken cancellationToken)
    {
        var updateResult = await repository.UpdateAddressAsync(command.CustomerId, command.NewAddress, cancellationToken);
        if (updateResult.IsFailure)
        {
            return updateResult;
        }

        // Invalidate all read models tagged with this customer ID
        return await invalidator.InvalidateByTagAsync($"customer:{command.CustomerId}", cancellationToken);
    }
}
```

### Use Case 5: Distributed Multi-Instance Redis Locking with Local Fallback

In a multi-node Kubernetes cluster, all instances synchronize on cold cache keys via Redis `SETNX`. If Redis experiences a transient network outage, `HybridCacheProvider` degrades to local L1 cache execution, recording telemetry rather than throwing exceptions:

```csharp
// RedisCacheOptions configured with bounded spin-wait and timeouts
var result = await redisProvider.GetOrCreateAsync(
    key: "reports:global-sales:daily",
    factory: ct => GenerateHeavyDailyReportAsync(ct),
    options: CacheEntryOptions.FromAbsolute(TimeSpan.FromHours(6)),
    cancellationToken: ct);
```

### Use Case 6: Resilient Stale-While-Revalidate Fallback for High Availability

When a third-party microservice or downstream relational database becomes temporarily unavailable, serving slightly stale data is vastly superior to returning HTTP 500 errors to end users:

```csharp
var options = CacheEntryOptions.FromAbsoluteWithFailSafe(
    duration: TimeSpan.FromMinutes(2),
    maxStale: TimeSpan.FromMinutes(30));

var weatherResult = await cache.GetOrCreateAsync(
    key: "weather:station:94103",
    factory: ct => weatherApiClient.GetForecastAsync("94103", ct),
    options: options);
```

---

## 🔌 Configuration & Integrations

### Dependency Injection Setup

Register providers and invalidators in your `Program.cs` or DI composition root:

```csharp
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

// 1. Register In-Memory L1 Cache Provider
services.AddMemoryCacheProvider();

// 2. Register Distributed Redis L2 Provider
services.AddRedisCaching(options =>
{
    options.Configuration = "redis.internal:6379,abortConnect=false";
    options.InstanceName = "ecommerce";
    options.Database = 0;
    options.MaxRetries = 3;
    options.RetryDelay = TimeSpan.FromMilliseconds(100);
    options.LockTimeout = TimeSpan.FromSeconds(30);
    options.MaxLockWaitTime = TimeSpan.FromSeconds(30);
});

// 3. Register Multi-Tier Hybrid Cache Provider
services.AddHybridCache(
    localCacheFactory: sp => sp.GetRequiredService<MemoryCacheProvider>(),
    distributedCacheFactory: sp => sp.GetRequiredService<RedisCacheProvider>());

// 3b. Or adopt Microsoft.Extensions.Caching.Hybrid (v2.0.0)
// services.AddRedisDistributedCache(options => { options.Configuration = "redis.internal:6379"; options.InstanceName = "ecommerce"; });
// services.AddMicrosoftHybridCache(jsonSerializerContext: AppJsonSerializerContext.Default);
// services.AddTenantPartitionedCache(_ => tenantAccessor.TenantId);

// 4. Register Scoped Invalidator for Command Handlers
services.AddCacheInvalidator();
```

### ASP.NET Core & Minimal APIs Integration

Expose cached domain views in Minimal APIs while mapping `Result<T>` directly to HTTP responses:

```csharp
app.MapGet("/api/products/{id}", async (
    string id,
    ICacheProvider cache,
    IProductRepository repository,
    CancellationToken ct) =>
{
    var result = await cache.GetOrCreateAsync(
        key: $"products:{id}",
        factory: token => repository.FindByIdAsync(id, token),
        options: CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(15)),
        cancellationToken: ct);

    return result.IsSuccess && result.Value is not null
        ? Results.Ok(result.Value)
        : Results.NotFound();
})
.WithName("GetProductById")
.Produces<ProductDto>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);
```

### Custom Connection Multiplexer Integration

If your application already manages an `IConnectionMultiplexer` instance (e.g. shared across data protection, health checks, and pub/sub), pass it directly:

```csharp
using StackExchange.Redis;

IConnectionMultiplexer sharedMultiplexer = ConnectionMultiplexer.Connect("redis:6379");

services.AddRedisCaching(sharedMultiplexer, options =>
{
    options.InstanceName = "tenant-service";
    options.Database = 1;
});
```

### Native AOT & Source-Generated Serialization

To run under **Native AOT** (`PublishAot=true`) without reflection warnings (`IL2026`, `IL3050`), provide a custom serializer configured with a source-generated `JsonSerializerContext`:

```csharp
using System.Text.Json.Serialization;
using EricksonLopez.Caching;
using EricksonLopez.Caching.Redis;
using Microsoft.Extensions.DependencyInjection;

// Configure Redis with Native AOT serializer (reflection-free JsonSerializerContext)
services.Configure<RedisCacheOptions>(options =>
{
    options.JsonSerializerContext = AppJsonSerializerContext.Default;
});

[JsonSerializable(typeof(ProductDto))]
[JsonSerializable(typeof(CustomerProfileDto))]
internal partial class AppJsonSerializerContext : JsonSerializerContext { }
```

### OpenTelemetry & Metrics Instrumentation

The library natively exposes standard BCL metrics via `System.Diagnostics.Metrics.Meter` without third-party dependencies:

```csharp
using OpenTelemetry.Metrics;

services.AddOpenTelemetry()
    .WithMetrics(builder =>
    {
        builder
            .AddMeter("EricksonLopez.Caching") // Matches CacheDiagnostics.MeterName
            .AddOtlpExporter();
    });
```

#### Exported Diagnostic Instruments

| Instrument | Type | Unit | Description | Tags |
|---|---|---|---|---|
| `cache.hits` | Counter | `{hits}` | Total successful cache lookups | `cache.provider`, `cache.operation` |
| `cache.misses` | Counter | `{misses}` | Total cache misses | `cache.provider`, `cache.operation` |
| `cache.stampedes_prevented` | Counter | `{stampedes}` | Concurrent executions prevented by single-flight | `cache.provider` |
| `cache.evictions` | Counter | `{evictions}` | Entries evicted (explicit, expired, prefix, tag) | `cache.provider`, `eviction.reason` |
| `cache.errors` | Counter | `{errors}` | Infrastructure errors (e.g. Redis timeouts) | `cache.provider`, `error.code` |

### Zero-Allocation High-Performance Structured Logging

`EricksonLopez.Caching.Redis` leverages high-performance compile-time `[LoggerMessage]` source generation to guarantee zero allocation overhead on logging paths:

```csharp
// Internally implemented in Log.cs
[LoggerMessage(Level = LogLevel.Warning, Message = "Transient Redis failure on {Operation} (attempt {Attempt}/{MaxRetries}). Retrying...")]
internal static partial void RetryAttempt(ILogger logger, string operation, int attempt, int maxRetries, Exception exception);
```

---

## 🧪 Testing & Quality

### Test Suite Execution

Every line of production code is rigorously verified on `.NET 10.0 LTS` (`net10.0`):

```bash
# Clean, restore, and run complete test suite
dotnet clean
dotnet restore
dotnet build -c Release
dotnet test -c Release --collect:"XPlat Code Coverage"
```

### Deterministic Time Testing with TimeProvider

All expiration calculations in `MemoryCacheProvider` and `RedisCacheProvider` rely on `System.TimeProvider`, enabling zero-delay deterministic unit tests via `FakeTimeProvider`:

```csharp
using Microsoft.Extensions.Time.Testing;
using EricksonLopez.Caching;

var fakeTime = new FakeTimeProvider();
var cache = new MemoryCacheProvider(fakeTime);

await cache.SetAsync("temp-key", 42, CacheEntryOptions.FromAbsolute(TimeSpan.FromMinutes(10)));

// Advance time by 11 minutes deterministically without Task.Delay
fakeTime.Advance(TimeSpan.FromMinutes(11));

var result = await cache.GetAsync<int>("temp-key");
Assert.True(result.IsSuccess);
Assert.Equal(0, result.Value); // Expired!
Assert.False((await cache.ExistsAsync("temp-key")).Value);
```

### Architectural Fitness Functions (System.Reflection)

Both test projects enforce zero-dependency BCL `System.Reflection` architectural fitness functions:
1. **Strict Encapsulation**: All internal implementation details not part of the public contract are `sealed` or `internal`.
2. **Dependency Invariant**: `EricksonLopez.Caching` depends strictly on `EricksonLopez.Result` and Microsoft `.NET` extension abstractions (`Options`, `DependencyInjection.Abstractions`, `Logging.Abstractions`). `EricksonLopez.Caching.Redis` depends exclusively on Core and `StackExchange.Redis`.
3. **Native AOT Compliance**: All production assemblies compile with `IsAotCompatible=true`, `EnableTrimAnalyzer=true`, and source-generated `JsonSerializerContext` serialization support (`SystemTextJsonCacheSerializer(JsonSerializerContext)` and `RedisCacheOptions.JsonSerializerContext`).

### Certified Coverage & Stryker Mutation Testing

| Metric | Empirical Result | Quality Gate Target | Status |
|---|:---:|:---:|:---:|
| **Production Line Coverage (Core)** | **99.50%** (1,601 / 1,609 lines, net10.0) | ≥ 95.0% | ✅ Certified |
| **Production Line Coverage (Redis)** | **99.09%** (1,204 / 1,215 lines, net10.0) | ≥ 95.0% | ✅ Certified |
| **Production Branch Coverage** | **96.65%** (Core) / **97.66%** (Redis) | ≥ 90.0% | ✅ Certified |
| **Unit + Docker Redis Suite** | **383 test methods (440 discovered cases, net10.0) + AotSmokeTest** | 0 failures | ✅ Certified |
| **Empirical Mutation Score (Core)** | **95.31%** (976 / 1,024 evaluated) | ≥ 95.0% (`break`) | ✅ Certified |
| **Empirical Mutation Score (Redis)** | **95.89%** (653 / 681 evaluated) | ≥ 95.0% (`break`) | ✅ Certified |
| **Combined Empirical Mutation Score** | **95.54%** (1,629 / 1,705 evaluated) | ≥ 95.0% (`break`) | ✅ Certified |

*(Detailed evidence documented in [Quality & Verification Report](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/showcase/validation-report.md)).*

---

## ⚡ Performance Benchmarks

> [!NOTE]
> **Benchmark Baseline Status:** The repository includes a dedicated BenchmarkDotNet suite at [`benchmarks/EricksonLopez.Caching.Benchmarks/CacheEngineBenchmarks.cs`](https://github.com/ericksonlopezf/dotnet-caching/blob/main/benchmarks/EricksonLopez.Caching.Benchmarks/CacheEngineBenchmarks.cs), with no committed `BenchmarkDotNet.Artifacts` baseline report on disk yet. Rather than citing unverified nanosecond timings, the table below summarizes the verified allocation and concurrency characteristics from `src/`. Run the suite locally on your target hardware with:
>
> ```bash
> dotnet run --project benchmarks/EricksonLopez.Caching.Benchmarks/EricksonLopez.Caching.Benchmarks.csproj -c Release
> ```

### Verified Allocation & Fast-Path Profile

| Benchmark Method (`CacheEngineBenchmarks`) | Code Path & Synchronization | Verified Allocation / Runtime Behavior in `src/` |
|---|---|---|
| `MemoryCache_GetAsync_StringHit` | `MemoryCacheProvider.GetAsync<string>` | Lock-free `ConcurrentDictionary` read + `Interlocked` sliding-tick update; returns `Task<Result<string?>>` |
| `MemoryCache_GetOrCreateAsync_IntHit` | `MemoryCacheProvider.GetOrCreateAsync<int>` | Lock-free hit fast-path bypasses per-key `SemaphoreSlim` acquisition |
| `TenantPartitioned_GetAsync_StringHit` | `TenantPartitionedCacheProvider.GetAsync<string>` | URL-encodes tenant key segment via `Uri.EscapeDataString` and delegates to inner `ICacheProvider` |
| `MicrosoftHybrid_GetOrCreateAsync_Hit` | `MicrosoftHybridCacheProvider.GetOrCreateAsync` | Wraps `Microsoft.Extensions.Caching.Hybrid.HybridCache` with bounded tracked-key eviction (`16,384` cap) |
| `HybridSerializer_RoundTrip_Aot` | `JsonTypeInfoHybridCacheSerializer<T>` | Source-generated `JsonSerializerContext` over `IBufferWriter<byte>` / `ReadOnlySequence<byte>` (zero reflection) |

- **64-Stripe Tag Synchronization**: `MemoryCacheProvider` partitions tag-index locking across 64 stripes (`StripeMask = 63`) and streams `RemoveByPrefixAsync` directly over `_entries` without materializing LOH key snapshots.
- **Direct UTF-8 Redis Payloads**: `RedisCacheProvider` serializes/deserializes UTF-8 byte payloads directly via `SystemTextJsonCacheSerializer` and uses non-blocking Lua `SCAN` + `UNLINK` scripts.
- **Gated Zero-Allocation Telemetry**: `CacheDiagnostics` uses stack-allocated `TagList` structs and gates `ActivitySource.StartActivity` behind `ActivitySource.HasListeners()`.

### Stampede Protection Under Contention

| Scenario | Concurrent Callers | Origin Factory Executions | Stampedes Prevented |
|---|---:|---:|---:|
| Unprotected `IMemoryCache` pattern | 100 cold misses | 100 executions | 0 |
| `MemoryCacheProvider.GetOrCreateAsync` | 100 concurrent callers | **1 execution** (per-key `SemaphoreSlim`) | **99** |
| `RedisCacheProvider.GetOrCreateAsync` | 100 distributed callers | **1 execution** (local `LockHolder` + Redis `SETNX` lease) | **99** |

---

## 🌐 Compatibility & Technical Matrix

### Target Framework & Runtime Support

| Package | .NET 10.0 LTS | Native AOT | Trimmable | Support Policy |
|---|:---:|:---:|:---:|---|
| **`EricksonLopez.Caching`** | ✅ Active | ⚠️ Partial* | ✅ 100% Verified | Active (`net10.0` Modern LTS) |
| **`EricksonLopez.Caching.Redis`** | ✅ Active | ⚠️ Partial** | ✅ 100% Verified | Active (`net10.0` Modern LTS) |

*\* Core providers (`MemoryCacheProvider`, `HybridCacheProvider`, `TenantPartitionedCacheProvider`, `MicrosoftHybridCacheProvider`, `SystemTextJsonHybridCacheSerializerFactory`, and `JsonTypeInfoHybridCacheSerializer<T>`) are Native AOT compatible when configured with a source-generated `JsonSerializerContext`. Calling `AddMicrosoftHybridCache()` without a `JsonSerializerContext` invokes upstream `Microsoft.Extensions.Caching.Hybrid.AddHybridCache()`, whose internal `DefaultJsonSerializerFactory` fallback emits `IL2026`/`IL3050`/`IL2070` (`EX-AOT-PARTIAL`), and `SystemTextJsonCacheSerializer.Default` uses `JsonSerializerOptions.Default` reflection fallback.*
*\*\* Full Native AOT when configured with a custom `ICacheSerializer` or `SystemTextJsonCacheSerializer(JsonSerializerContext)` (or `RedisCacheOptions.JsonSerializerContext`); falls back to `SystemTextJsonCacheSerializer.Default` reflection serialization when no `JsonSerializerContext` is provided (`EX-AOT-PARTIAL`).*

### Error Taxonomy & Functional Result Mapping

| Error Code | Type | Trigger Scenario | Operational Behavior |
|---|---|---|---|
| `Cache.InvalidKey` | `ErrorType.Validation` | Null, empty, or whitespace key supplied to invalidation API | Rejects invalid key with strongly-typed `Result<bool>.Failure`. |
| `Cache.InvalidPrefix` | `ErrorType.Validation` | Null, empty, or whitespace prefix supplied to `InvalidateByPrefixAsync` | Prevents whole-cache purge; returns strongly-typed failure. |
| `Cache.InvalidTag` | `ErrorType.Validation` | Null, empty, or whitespace tag supplied to `InvalidateByTagAsync` | Rejects empty tag; returns strongly-typed failure. |
| `Cache.TagsNotSupported` | `ErrorType.Failure` | Invoking tag invalidation against a provider not implementing `ITaggedCacheProvider` | Returns typed error indicating missing tagged capability. |
| `Cache.Redis.ConnectionFailed` | `ErrorType.Failure` | Redis network unreachable or command timeout | Retried up to `MaxRetries`; returns typed error without throwing. |
| `Cache.Redis.FactoryFailed` | `ErrorType.Failure` | User-supplied factory delegate threw an unhandled exception | Logged; factory error wrapped in typed `Result<T>.Failure`. |
| `Cache.Redis.DeserializationFailed` | `ErrorType.Failure` | Deserialization of the cached Redis payload failed | Logged; returns typed failure indicating payload corruption. |
| `Cache.Redis.SerializationFailed` | `ErrorType.Failure` | Serialization of the value for caching in Redis failed | Logged; returns typed failure before network transmission. |
| `Cache.L2Unavailable` | Internal Diagnostic | L2 Redis outage during `HybridCacheProvider` execution | Gracefully degraded: returns L1 data or treats as miss; increments `cache.errors`. |

> **Target Framework & Lifecycle Policy**: Pure `.NET 10` (`net10.0` Modern LTS) runtime floor with zero legacy polyfills and a Native AOT & trim-compatible core (`EX-AOT-PARTIAL` on `AddMicrosoftHybridCache()` and default reflection fallback) — alongside `.NET Standard 2.0` (`netstandard2.0`) exclusively for Roslyn analyzers and incremental source generators in sibling packages.

---

## 🏛️ Architecture & Design Principles

### Multi-Tier Read Flow & Stampede Resolution

```mermaid
flowchart TD
    Start(["Client: GetOrCreateAsync(key)"]) --> L1Check{"L1 In-Memory Hit?"}
    
    L1Check -- Yes --> ReturnL1["Return L1 Value (Sub-Microsecond)"]
    
    L1Check -- No --> L1Lock["Acquire Local SemaphoreSlim(key)"]
    L1Lock --> L1DoubleCheck{"L1 Double-Check Hit?"}
    
    L1DoubleCheck -- Yes --> UnlockL1Early["Release SemaphoreSlim"] --> ReturnL1
    
    L1DoubleCheck -- No --> L2Check{"L2 Redis Hit?"}
    
    L2Check -- Yes --> PopulateL1["Populate L1 Cache"]
    PopulateL1 --> ReleaseL1["Release SemaphoreSlim"] --> ReturnL2["Return L2 Value"]
    
    L2Check -- No --> RedisLock{"Acquire Redis SETNX Lock"}
    
    RedisLock -- Won Lock --> RunFactory["Execute Factory Delegate"]
    RedisLock -- Lost Lock --> PollWait["Spin-Wait & Poll L2 Key"]
    PollWait --> ReturnPolled["Return Resolved Value"]
    
    RunFactory --> WriteL2["Write L2 Redis Cache"]
    WriteL2 --> UnlockRedis["Release Redis Lock via Lua DEL"]
    UnlockRedis --> WriteL1["Write L1 Memory Cache"]
    WriteL1 --> ReleaseAll["Release SemaphoreSlim"] --> ReturnFinal["Return Computed Value"]
```

### Cache Entry Lifecycle & Fail-Safe State Machine

```mermaid
stateDiagram-v2
    [*] --> Active: SetAsync(TTL)
    
    Active --> Active: Read Hit (Update Sliding Expiration)
    Active --> Expired: Clock > AbsoluteExpiration
    
    state Expired {
        [*] --> StaleWindow: Clock <= (Expiration + FailSafeMaxStale)
        StaleWindow --> FactoryRetry: Concurrent GetOrCreateAsync
        
        FactoryRetry --> FreshActive: Factory Succeeds
        FactoryRetry --> ServeStale: Factory Throws Exception
        
        StaleWindow --> EvictionCandidate: Clock > (Expiration + FailSafeMaxStale)
    }
    
    FreshActive --> Active: Update Cache Entry
    ServeStale --> StaleWindow: Return Stale Fallback
    
    Expired --> Evicted: Explicit Remove / Prefix / Tag / GC
    Evicted --> [*]
```

### Distributed Caching Guarantees

- **(a) Preconditions**: Non-`null` `key`/`factory`; non-whitespace `prefix`/`tag` (`ArgumentException.ThrowIfNullOrWhiteSpace`); `TimeSpan.Zero < duration <= 3,650 days`; reserved Redis affixes (`tag:`, `:__lock`, `:__tags`, `:__sliding`) rejected; `TenantPartitionedCacheProvider` fails closed (`InvalidOperationException`) on null/whitespace tenant IDs.
- **(b) Consistency Boundary**: Eventual consistency across cluster nodes (not linearizable across L1+L2 or Redis Master→Replica failover). Because Redis Pub/Sub backplanes are excluded per [ADR-006](https://github.com/ericksonlopezf/dotnet-caching/blob/main/docs/adr/adr-006-backplane-excluded-from-core.md), cross-node L1 staleness is bounded by `LocalCacheDuration` / `DefaultLocalPromotionDuration` (30s).
- **(c) Failure Model**: Precondition violations and `OperationCanceledException` throw fast; operational errors (factory failures without valid fail-safe stale data, Redis timeouts with `FailOpen = false`, serialization faults, L2 removal faults under default `failOpenOnRemoval = false`) return `Result<T>.Failure(Error)`. Cache misses return `Result<T?>.Success(default)`.
- **(d) Temporal & Lease Semantics**: Enforces absolute, sliding (`:__sliding` `abs_ticks` ceiling + monotonic `tag:{tag}` extension), and `FailSafeMaxStale` windows. Redis `SETNX` locks (`Guid.CreateVersion7()`, `LockTimeout = 30s`) have **no fencing tokens or watchdog renewal** and provide best-effort single-flight coalescing only (never transactional mutual exclusion).
- **(e) Safety & Liveness**: L1 single-flight decouples cancelled leaders via `CompleteDeferredFlightAsync`; `HybridCacheProvider` short-circuits repeated L2 probes during outages (`l2Faulted = true`); and `RedisCacheProvider` falls back to factory execution after `MaxLockWaitTime` (30s).

---

## 🛡️ Best Practices & Anti-Patterns

| Scenario | ❌ Avoid | ✅ Recommended |
|---|---|---|
| **Control Flow** | Wrapping cache calls in raw `try/catch` blocks | Evaluating `result.IsSuccess` via Railway-Oriented Programming |
| **Prefix Invalidation** | Passing empty string `""` or whitespace to clear cache | Supplying explicit prefixes (e.g. `"tenant:42:"`) or using `RemoveByTagAsync` |
| **High Concurrency** | Invoking `GetAsync` followed by manual `SetAsync` | Using `GetOrCreateAsync` to eliminate cache stampedes |
| **Hybrid TTL Configuration** | Setting identical TTLs for L1 RAM and L2 Redis | Using shorter L1 TTL (e.g. 30s) and longer L2 TTL (e.g. 2h) via `HybridCacheEntryOptions` |
| **Native AOT Serialization** | Relying on `SystemTextJsonCacheSerializer.Default` in AOT | Supplying a source-generated `JsonSerializerContext` to `RedisCacheOptions.Serializer` |
| **Connection Multiplexer** | Creating new `ConnectionMultiplexer` instances per request | Registering `IConnectionMultiplexer` as a singleton connection pool |

---

## ⚠️ Troubleshooting & Common Pitfalls

> [!CAUTION]
> Misconfiguring cache key namespaces or attempting wildcard invalidations with empty prefixes can destabilize cache performance. Adhere to the following remediation steps:

### 1. ArgumentException: Invalid Cache Prefix or Tag
- **Symptom**: Calling `RemoveByPrefixAsync("")` or `RemoveByTagAsync("   ")` throws an `ArgumentException`.
- **Cause**: Enforced by design under BC-001 to prevent inadvertent cluster-wide cache wipeouts.
- **Remediation**: Supply a valid, non-whitespace key prefix (e.g. `"catalog:"`, `"tenant:10:"`) or invoke `RemoveByTagsAsync` for grouped eviction.

### 2. Transient Redis Connection Failures
- **Symptom**: `RedisException: No connection is active/available to service this operation`.
- **Cause**: Transient socket exhaustion or cloud network partition.
- **Remediation**: Verify `RedisCacheOptions.MaxRetries` (default 3) and `RetryDelay` (default 100ms). When using `HybridCacheProvider`, L2 failures degrade gracefully to local memory without crashing the application.

### 3. Native AOT Trimming Warnings (IL2026, IL3050)
- **Symptom**: Build warnings or runtime failures when compiling with `PublishAot=true`.
- **Cause**: Using reflection-based JSON serialization in `SystemTextJsonCacheSerializer.Default`.
- **Remediation**: Define a source-generated `JsonSerializerContext` and register it via `services.Configure<RedisCacheOptions>(opt => opt.JsonSerializerContext = MyContext.Default)` or `new SystemTextJsonCacheSerializer(MyContext.Default)`.

### 4. Distributed Lock Wait Timeouts
- **Symptom**: Redis log warning `Lock wait timed out for key '...'`.
- **Cause**: The factory delegate holding the lock took longer than `RedisCacheOptions.MaxLockWaitTime` (default 30s).
- **Remediation**: Optimize the underlying database query, increase `LockTimeout` and `MaxLockWaitTime`, or implement background refresh.

---

## 🌐 Part of the EricksonLopez Ecosystem

- ⚡ [**EricksonLopez.Result**](https://github.com/ericksonlopezf/dotnet-result) — High-Performance Struct-Based Result Pattern & Telemetry.
- 🧱 [**EricksonLopez.SharedKernel**](https://github.com/ericksonlopezf/dotnet-shared-kernel) — Domain Primitives, Specifications, and Domain Events.
- 🔍 [**EricksonLopez.Specification**](https://github.com/ericksonlopezf/dotnet-specification) — Composable AOT-First Specification Pattern.
- 📬 [**EricksonLopez.Mediator**](https://github.com/ericksonlopezf/dotnet-mediator) — Zero-Allocation Pipeline Mediator Engine.
- 🧠 **EricksonLopez.Caching** — Multi-Tier Stampede-Protected Hybrid & Redis Caching Engine *(this repository)*.
- 💾 [**EricksonLopez.Transaction**](https://github.com/ericksonlopezf/dotnet-transaction) — Unit of Work & Multi-Tenant Database Transaction Management.
- 🔁 [**EricksonLopez.Idempotency**](https://github.com/ericksonlopezf/dotnet-idempotency) — Distributed Idempotent Request Execution & Coordination.

Explore the full ecosystem catalog at [ericksonlopez.dev](https://ericksonlopez.dev).

---

## 🤝 Contributing

We welcome contributions! Please review our standard guidelines before submitting pull requests:

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- Docker (optional, for local Redis integration testing).

### Local Development Workflow

```bash
# 1. Clone the repository
git clone https://github.com/ericksonlopezf/dotnet-caching.git
cd dotnet-caching

# 2. Restore dependencies
dotnet restore EricksonLopez.Caching.slnx

# 3. Build in Release configuration with warnings as errors
dotnet build EricksonLopez.Caching.slnx -c Release /p:TreatWarningsAsErrors=true

# 4. Execute all unit and container integration tests on .NET 10.0 LTS (net10.0)
dotnet test EricksonLopez.Caching.slnx -c Release

# 5. Execute mutation testing (optional)
dotnet stryker
```

Please review the [Contributing Guide](https://github.com/ericksonlopezf/dotnet-caching/blob/main/CONTRIBUTING.md), [Code of Conduct](https://github.com/ericksonlopezf/dotnet-caching/blob/main/CODE_OF_CONDUCT.md), [Security Policy](https://github.com/ericksonlopezf/dotnet-caching/blob/main/SECURITY.md), and [Support Policy](https://github.com/ericksonlopezf/dotnet-caching/blob/main/SUPPORT.md). For support, architectural questions, or vulnerability reports, contact the maintainer at [ericksonlopezf@gmail.com](mailto:ericksonlopezf@gmail.com).

---

## 📄 License

Distributed under the [MIT License](https://github.com/ericksonlopezf/dotnet-caching/blob/main/LICENSE).

Copyright © 2026 Erickson Lopez.
