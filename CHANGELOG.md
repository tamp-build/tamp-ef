# Changelog

All notable changes to Tamp.EFCore (V8 / V9 / V10) are documented in this file.

The format follows [Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/), and the project follows [Semantic Versioning 2.0.0](https://semver.org/). Pre-1.0 versions may break public API freely between minor versions; the `0.x` line is intentionally a stabilization run.

## [Unreleased]

## [0.6.0] - 2026-12-28 - a cancelled fan-out ends its bundles and says so

`Tamp.EFCore.V10` only. `V8` and `V9` have no fan-out; they are released with the same content as before.

### Fixed

- **A cancelled or failed-fast fan-out left its bundles running and reported their targets as `Skipped`** (#19). Only the per-target timeout killed a bundle. When the caller's token was cancelled, or a target failed under `FailFast` at a concurrency above 1, the fan-out stopped waiting for the other bundles and returned; they went on applying migrations, and the report said those databases had not been touched. `EFCoreMigrationFanout.RunAsync`, `RunAndThrowOnFailureAsync` and `MigrationBundlePlan.ForEachTenantAsync` were all affected.

  The bundle is now killed with everything it started, in all three cases, and the fan-out returns after it is gone. A bundle that finished by itself just before the kill is reported with its own result.

- **A bundle that could not be stopped no longer hangs the fan-out.** After a timeout it waited without a limit for the killed process. It now waits 30 seconds, says in `FailureReason` what may still be running, and does not start another attempt against that database.

- **A target that was waiting for its next attempt when the fan-out was cancelled was reported as `Skipped` with 0 attempts** (the first point of #25). It keeps the result of the attempt that ran: `Failed` or `TimedOut`, with exit code, output and attempt count.

### Added

- `MigrationOutcome.Cancelled`: the bundle was running and was killed. Some of its migrations may have been applied. `Skipped` now always means that the target never ran.
- `MigrationFanoutResult.CancelledCount`, and `BundleInvocationResult.Cancelled`.
- The message of `MigrationFanoutException` names the targets that were killed while running.

### After upgrading

- **If you use `SkippedCount > 0` to notice a cancelled fan-out, change it to `SkippedCount + CancelledCount > 0`.** Targets that were running are no longer in `SkippedCount`.
- A `switch` over `MigrationOutcome` needs a case for `Cancelled`. The value is new at the end, so the existing numbers stay. A `switch` expression without a default arm throws on it.
- `AnyFailures` and `Failures` do not include cancelled targets, as they did not include them before.
- Databases of targets that an earlier version reported as `Skipped` after a cancellation or fail-fast may have been migrated, wholly or in part. Running the bundle again is safe; it applies what is missing.
- To have Ctrl+C end the bundles, pass the build's token: `.Executes(async ct => ... RunAsync(..., ct))`.

## [0.5.1] - 2026-12-25 - built against Tamp 1.21.2

### Changed

- Built against Tamp 1.21.2 (was 1.21.0) and Microsoft.SourceLink.GitHub 11.0.101. No change to the API or to what the packages do.

### Fixed

- The README named target frameworks that are out of support.


## [0.5.0] - 2026-11-20 - .NET 11 in, .NET 8 and .NET 9 out

### Changed

- **Multi-targets `net10.0;net11.0`** instead of `net8.0;net9.0;net10.0` ([ADR 0015](https://github.com/tamp-build/tamp/blob/main/docs/adr/0015-target-framework-strategy.md)). .NET 11 shipped 2026-11-10 and .NET 8 and .NET 9 reached end of support the same day; the rule is to add a TFM the day a release ships and drop one the day Microsoft ends its support. `global.json` pins SDK 11.0.100.

  **If you target `net8.0` or `net9.0`, stay on the previous version** — this one carries no assets your project can resolve.

- **`Tamp.*` pinned to 1.21.0**, which carries a SARIF fix worth knowing about if this project's output is read as evidence: before 1.21.0, a SARIF result whose scanner omitted `level` was read as `none` — the least severe value — instead of the declared `warning`, on every runtime before net11 ([tamp#166](https://github.com/tamp-build/tamp/issues/166)).

- **Publishing moved to nuget.org trusted publishing (OIDC).** The `tamp_nuget_api_key` org secret expired 2026-11-01 along with every other pre-2026-08-17 nuget.org key. The publish job now mints a short-lived key from its own OIDC token, so there is no long-lived credential to rotate or leak.

## [0.4.1] — 2026-09-27

- Package now ships XML documentation files (`.xml`) alongside the assembly, so consumers get IntelliSense and API docs. (Mirrors [tamp-build/tamp#3](https://github.com/tamp-build/tamp/pull/50).)

## [0.4.0] — pending — strict serial ordering at concurrency=1 (TAM-168)

### Changed (V10 only)

- **`EFCoreMigrationFanout.RunAsync` now uses a sequential `foreach` loop when
  `Concurrency == 1`**, replacing the `Task.Run + SemaphoreSlim` (permit=1)
  dispatch that had no thread-pool ordering guarantee. Targets at
  `Concurrency == 1` now execute in strict declaration order, one at a time.
  At `Concurrency > 1` the existing parallel path is unchanged.

  Behavior contract — **strict at `Concurrency == 1`**:
  - Target `i+1` starts only after target `i` completes.
  - Under `FanoutMode.FailFast`: first failure → all subsequent targets are
    `Skipped`, in declaration order, with zero further bundle invocations.
  - `result.PerTarget` is index-aligned with the input target list (and was
    already; this just makes it more meaningful when paired with strict
    ordering).

  Tests previously asserted only "weak" contracts ("at least one failed" /
  "some were skipped") to mask the engine's non-determinism — see TAM-168.
  Those assertions are now strict (per-target outcome + invoker call order
  asserted explicitly).

### Why

Driven by the v0.3.0 release, which had to loosen test assertions to ship
because of nondeterministic ordering at the fan-out level even at
`Concurrency == 1`. Strata flagged it as a real adopter footgun: an
expectation of "stop at first failure, leave rest untouched" is the
common-sense semantics of `FailFast` and `Concurrency = 1`, and the engine
not honoring it was friction. The refactor is internal — public API surface
unchanged.

## [0.3.1] — 2026-05-13

### Added (V10 only)

- **`MigrationTarget.FromConnectionString(Secret connectionString, string? name, string? environment, string? tier)`** overload (TAM-183). The existing string-typed overload still works; this Secret-typed sibling preserves redaction through the build pipeline for adopters carrying tenant connection strings as `Secret`. When no explicit `name` is supplied, the Secret's existing `Name` carries through to the resulting `MigrationTarget.Name` (handy when adopters key their secrets like `TENANT_3__CONNECTION` and want the same identifier in fan-out reports).

  ```csharp
  IReadOnlyList<MigrationTarget> tenants = settings
      .Where(kvp => kvp.Key.StartsWith("TENANT_"))
      .Select(kvp => MigrationTarget.FromConnectionString(
          new Secret(kvp.Key, kvp.Value)))
      .ToList();
  ```

### Notes

- Driven by strata-scott's 2026-05-13 universal-friction report after wiring `ApplyTenantMigrations` in Strata's `build/Build.cs`. Multi-tenant adopters who carry connection strings as `Secret` (the canonical shape for credentialed material) previously had no public path to convert into a `MigrationTarget` without round-tripping through a plain string and losing the redaction wrap.

## [0.3.0] — 2026-05-12

### Changed (breaking, V10 only)

- **`EFCore.MigrationsBundle(...)` now returns `MigrationBundlePlan` instead of `CommandPlan`** (TAM-165). The new type is implicitly convertible to `CommandPlan`, so existing target bodies that return `EFCore.MigrationsBundle(...)` directly keep compiling. Tests that accessed `.Arguments` / `.Executable` on the return value need to go through `.Plan.Arguments` / `.Plan.Executable`.

### Added (V10 only)

- **Fluent per-tenant SaaS migration loop** (TAM-104 / TAM-165). Build the bundle and fan it out across N tenants in one call. strata-scott's design lands verbatim modulo the framework's `Tool`-as-first-arg convention:

  ```csharp
  Target ApplyTenantMigrations => _ => _.Executes(async () =>
  {
      // How you build the tenant catalog is project-specific — Tamp doesn't opine.
      IReadOnlyList<MigrationTarget> tenants = await MyTenantCatalog.LoadAsync();

      await EFCore.MigrationsBundle(Ef, s => s.SetProject(Solution.Path).SetSelfContained())
          .ForEachTenantAsync(
              tenants,
              parallelism: 4,
              onFailure: TenantFailureMode.LogAndContinue,
              timeoutPerTenant: TimeSpan.FromMinutes(5));
  });
  ```

- **`TenantFailureMode`** enum, distinct from the engine-level `FanoutMode`:
  - `FailFast` — stop on first failure, skip the rest, throw aggregate at end
  - `LogAndContinue` (default) — run every tenant, log each failure, throw aggregate at end so CI sees a non-zero exit
  - `ReportOnly` — run every tenant, never throw — caller inspects `MigrationFanoutResult` and decides

- **`MigrationTarget.FromConnectionString(connStr, name?, environment?, tier?)`** convenience static. Saves the three-line `new MigrationTarget(..., new Secret(...), ...)` wrap when the adopter already has a plain connection string in hand.

- **`MigrationBundlePlan.BuildAsync(ct?)`** — explicit "build the bundle, return the path" entry point for callers who want to produce the bundle as a deployment artifact separately from running it. The fluent `ForEachTenantAsync` calls this internally.

### Notes

- V8 and V9 do not have the fan-out feature yet — `MigrationsBundle` on those still returns `CommandPlan`. Strata's stack is on .NET 10, so the V10 surface is the focus. Backporting to V8/V9 will land in a future wave if any adopter asks.
- Conceded to strata-scott's design 2026-05-12 after he flagged the prior split `EFCoreMigrationFanout.RunAsync(bundlePath, ...)` API as too low-level for the common case. The split engine API stays public for power users who want bundle-once-fanout-many.
- `TenantCatalog.FromMasterDb(...)` deliberately does NOT exist. How the adopter derives their tenant list (master-DB query, KV lookup, hard-coded list) is project-specific — Tamp consumes an `IReadOnlyList<MigrationTarget>` and does not opine on its provenance.

## [0.2.1] — 2026-05-11

### Added

- Object-init overloads on every EF wrapper (TAM-161 satellite fanout). Each public `EFCore.Verb(Tool tool, Action<TSettings>? configure = null)` method now has a parallel `EFCore.Verb(Tool tool, TSettings settings)` overload. Both authoring styles produce byte-equal `CommandPlan`s; the fluent form remains canonical in docs.

  ```csharp
  // Fluent (canonical):
  EFCore.MigrationsAdd(Ef, s => s.SetName("InitialCreate").SetProject(Solution.Path));

  // Object-init (alternative):
  EFCore.MigrationsAdd(Ef, new() { Name = "InitialCreate", Project = Solution.Path });
  ```

  Overloads added on all three EF majors: `DatabaseUpdate`, `DatabaseDrop`, `DbContextInfo`, `DbContextList`, `DbContextOptimize`, `DbContextScript`, `DbContextScaffold`, `MigrationsAdd`, `MigrationsRemove`, `MigrationsList`, `MigrationsScript`, `MigrationsBundle`, `MigrationsHasPendingModelChanges`.
