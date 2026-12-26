---
name: Bug report
about: Report a reproducible defect, concurrency race, or trimming issue in EricksonLopez.Caching
title: ''
labels: bug
assignees: ''

---

**Describe the bug**
A clear and concise description of the unexpected behavior or invariant violation.

**To Reproduce**
Minimal reproducible C# snippet or steps:
1. ...
2. ...

**Expected behavior**
What you expected to happen (including expected `Result<T>` / `Error` or guard exception).

**Environment**
- Package Name: [e.g. EricksonLopez.Caching, EricksonLopez.Caching.Redis]
- Package Version: [e.g. 1.0.0, 2.0.0]
- Target Framework: [net10.0]
- Native AOT Enabled (`PublishAot=true`): [Yes / No]
- Provider / Topology: [MemoryCacheProvider / RedisCacheProvider / HybridCacheProvider / MicrosoftHybridCacheProvider / TenantPartitionedCacheProvider]
- Redis Topology (if applicable): [Standalone / Cluster / Simulator / N/A]
