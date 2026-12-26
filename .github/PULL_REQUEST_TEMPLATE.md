## Description
Please include a clear summary of the change, affected invariants, and motivation.

Fixes # (issue)

## Affected Packages
- [ ] `EricksonLopez.Caching`
- [ ] `EricksonLopez.Caching.Redis`
- [ ] Tests / Benchmarks / Showcase / Documentation

## Type of Change
- [ ] Bug fix (non-breaking change fixing an issue)
- [ ] New feature (non-breaking change adding functionality)
- [ ] Breaking change (fix or feature changing existing public contracts or behavior)
- [ ] Documentation update

## Quality Gate Checklist
- [ ] Code adheres to `<ImplicitUsings>disable</ImplicitUsings>`, `<Nullable>enable</Nullable>`, single top-level type per file (`Count == 1` in `src/`), and MIT copyright headers (`Copyright © Erickson Lopez. MIT License.`)
- [ ] All public members in `src/` include complete XML documentation (`CS1591 = 0`)
- [ ] Build succeeds cleanly with warnings as errors (`dotnet build EricksonLopez.Caching.slnx -c Release -warnaserror`)
- [ ] All unit and integration tests pass (`dotnet test EricksonLopez.Caching.slnx -c Release`)
- [ ] Showcase runs end-to-end (`dotnet run --project samples/EricksonLopez.Caching.Showcase/EricksonLopez.Caching.Showcase.csproj -c Release -- --all`)
- [ ] Native AOT smoke test passes (`tests/EricksonLopez.Caching.AotSmokeTest`)
- [ ] Repository compliance passes with 0 violations (`./scripts/verify-compliance.ps1`)
- [ ] Stryker.NET mutation score remains ≥ 95% (`stryker-config.json` and `stryker-redis-config.json`)
- [ ] `README.md` and `docs/` updated to reflect any public API or invariant changes
