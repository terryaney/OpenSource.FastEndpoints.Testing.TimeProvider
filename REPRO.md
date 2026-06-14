# AppFixture builds the SUT/WAF host concurrently → corrupts shared `System.Text.Json` state

## TL;DR

When several xUnit test classes share the **same** `AppFixture<TProgram>` type and start in parallel,
FastEndpoints builds the SUT host **concurrently**. The concurrent builds each run the app's
`UseFastEndpoints()` → `MapFastEndpoints()`, which mutates a process‑shared `System.Text.Json`
configuration list. The result is intermittent crashes (`ArgumentException`, `NullReferenceException`,
`NotSupportedException`) during fixture initialization and request serialization, and — when it doesn't
crash — a **silent** state where `AppFixture.Services` and `AppFixture.Server.Services` resolve different DI
containers (different singletons), which silently breaks any test that asserts on a resolved singleton.

`AppFixture`'s `WafCache` is documented to guarantee "no more than one WAF per fixture type." It guarantees the
*WafWrapper object* is created once, but **not** that the *host* is built once — the build happens later, and
is not serialized across the parallel builders (see **Proven vs inferred** below).

## Environment

- `net10.0`
- `FastEndpoints` / `FastEndpoints.Testing` **8.1.0** (also observed on 7.1.1)
- `xunit.v3` 3.2.2, `Microsoft.NET.Test.Sdk` 18.3.0
- xUnit default parallelization (separate test classes = separate collections = run in parallel)

## The claim under test

From `Src/Testing/AppFixture.Waf.cs` and `Src/Testing/DisableWafCacheAttribute.cs`:

> "we're using an async friendly lazy wrapper to ensure that no more than 1 waf instance is ever created per
> derived AppFixture type in a high concurrency situation."
>
> "the default behavior of AppFixtures is to never boot up more than one SUT/WAF no matter how many
> test‑classes are using an AppFixture."

## Root cause

`AppFixture<TProgram>.InitializeAsync()` (in `AppFixture.Waf.cs`) does, for **every** fixture instance:

```csharp
_wafInstance = (WebApplicationFactory<TProgram>)await WafCache.GetOrAdd(GetType(), _ => new(WafInitializer));
Client = _wafInstance.CreateClient();   // <-- triggers the host BUILD, per instance
await SetupAsync();

async Task<object> WafInitializer()
{
    await PreSetupAsync();
    return new WafWrapper(ConfigureAppHost).WithWebHostBuilder(b => { ... });  // host NOT built yet
}
```

- `WafCache` + `AsyncLazy` correctly serialize creation of the **`WafWrapper` object** — that part is fine.
- But `WithWebHostBuilder(...)` does **not** build the host. The host is built lazily on first access.
- Every test class's fixture instance then calls `_wafInstance.CreateClient()` on the **same shared**
  `WafWrapper`. The deferred host build is **not serialized across these concurrent first callers**, so *N*
  parallel classes run `CreateHost` → `Program.Main` → `UseFastEndpoints` → `MapFastEndpoints` **at the same
  time**, racing on a shared `System.Text.Json` `ConfigurationList`.

So the cache prevents multiple `WafWrapper` objects, but not multiple concurrent host **builds**.

### Proven vs inferred

- **Proven (stack traces + the `SutProbe` assertion + the pre‑warm fix):** the crash occurs inside the
  `CreateClient`‑triggered host build, in `MapFastEndpoints`, mutating an STJ list; it is intermittent only
  under parallel class init; building once single‑threaded eliminates it entirely. So the deferred builds are
  empirically **not serialized** (if they were, there'd be no race).
- **Inferred (not source‑verified):** the *exact* internal reason — e.g. whether `WebApplicationFactory`'s
  `EnsureServer`/`StartServer` is a lock‑free check‑then‑act, or whether `WafCache.GetOrAdd` ever yields more
  than one `WafWrapper` — has not been confirmed by reading the ASP.NET / FE source. The proposed fix does not
  depend on which of these it is.

## The repro

`Tests/WafCacheRaceRepro.cs` — a single self‑contained file:

- `WafRaceApp : AppFixture<Program>` — one shared fixture type. `PreSetupAsync` delays 250 ms only to line the
  parallel builds up so they collide (widens an existing window; does not create the race). Registers a
  `SutProbe` singleton.
- `SutProbe` — singleton whose constructor increments a static counter, so its construction count == the number
  of distinct DI containers (SUTs) actually produced. Under the guarantee it must be **1**.
- `WafRace_01 … WafRace_25` — 25 independent test classes, each `: TestBase<WafRaceApp>`, all sharing the one
  fixture type → 25 parallel `InitializeAsync` calls racing to build the host.
- Each test resolves `SutProbe` from **both** `Services` and `Server.Services` and asserts they're the same
  instance (catches the silent split); the assertion message reports the cross‑class tally.

## How to run

cmd:
```bat
cd C:\BTR\OpenSource\FastEndpoints.Testing.TimeProvider
:: run it ~20-30 times; the race is timing-dependent
for /l %i in (1,1,30) do dotnet test Tests
```

Powershell:
```powershell
cd C:\BTR\OpenSource\FastEndpoints.Testing.TimeProvider
& {
	cls
	$runs = 20
	$errors = 0
	for ($i = 1; $i -le $runs; $i++) {
		Write-Host ("Testing run {0}... " -f $i) -NoNewline
		$output = & dotnet test Tests -v minimal --nologo --no-restore 2>&1
		$exitCode = $LASTEXITCODE

		if ($exitCode -eq 0) {
			Write-Host "SUCCESS" -ForegroundColor Green
		} else {
			$errors++
			Write-Host "FAILED" -ForegroundColor Red
			Write-Host ("----- BEGIN FAILURE OUTPUT (run {0}) -----" -f $i) -ForegroundColor Yellow
			$output
			Write-Host ("----- END FAILURE OUTPUT (run {0}) -----" -f $i) -ForegroundColor Yellow
		}
	}

	$failureRate = if ($runs -gt 0) { [math]::Round(($errors * 100.0) / $runs, 1) } else { 0.0 }
	Write-Host ""
	Write-Host ("{0} of {1} test runs failed, {2}% failure rate" -f $errors, $runs, $failureRate) -ForegroundColor Cyan

	if ($errors -gt 0) { $global:LASTEXITCODE = 1 } else { $global:LASTEXITCODE = 0 }
}
```

Observed repro rate: **~7 / 30 (≈23%)** with 25 classes on an 8‑core dev box. More classes / a longer
`PreSetupAsync` delay raises the rate.

## Observed failures (all the same root cause)

| Signature | Where |
|---|---|
| `System.ArgumentException : Source/Destination array was not long enough` | `List.Insert` → `System.Text.Json…ConfigurationList.Insert` → `FastEndpoints.MainExtensions.MapFastEndpoints` → `UseFastEndpoints` → `Program.Main` → `WafWrapper.CreateHost` → `WebApplicationFactory.StartServer` → `AppFixture.InitializeAsync` |
| `System.NullReferenceException` | `System.Text.Json…JsonTypeInfoResolverChain.GetTypeInfo` during request serialization |
| `System.NotSupportedException : JsonTypeInfo metadata for type '…' was not provided by TypeInfoResolver` | serializer context left in a bad state by the concurrent mutation |
| `Shouldly: fromServer.Id should be 1 but was 2` (**silent**) | `AppFixture.Services` and `Server.Services` resolved **different** `SutProbe` singletons from the same fixture — no crash, just wrong instance |

The last one is the dangerous case: no exception, just a test silently asserting against a different
container than the one the request pipeline used.

## Proposed fix

Force the **single** host build inside `WafInitializer`, so it is serialized by the `AsyncLazy` before any
fixture instance calls `CreateClient()`:

```csharp
async Task<object> WafInitializer()
{
    await PreSetupAsync();
    var waf = new WafWrapper(ConfigureAppHost).WithWebHostBuilder(b => { ... });
    _ = waf.Server; // build the host ONCE here, serialized by the AsyncLazy, before any concurrent CreateClient()
    return waf;
}
```

After this, `await WafCache.GetOrAdd(...)` returns a fully‑built WAF, so every instance's subsequent
`CreateClient()` hits an already‑built host (`EnsureServer` is a no‑op) — no concurrent build, no `STJ` race.

## Confirmation (independent)

In a separate, DB‑backed FastEndpoints integration suite (the project where this was first hit), pre‑warming
the WAF once, single‑threaded, in an xUnit **assembly fixture** before the parallel classes start — i.e. doing
exactly what the proposed fix does, but from the consumer side — turned a **~32% failure rate (8/25, up to 4
distinct WAFs observed)** into **0 failures across 85 consecutive runs**, and made `Services == Server.Services`
on every run. That is strong evidence the defect is the un‑serialized first host build, not anything in the
test code.
