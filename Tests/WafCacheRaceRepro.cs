using System.Collections.Concurrent;

namespace Tests.WafCacheRace;

// =================================================================================================================
// REPRODUCTION — AppFixture builds the SUT/WAF host CONCURRENTLY under parallel test-class init, corrupting
//                shared System.Text.Json state (ArgumentException / NullReferenceException).
// =================================================================================================================
//
// CLAIM UNDER TEST (FastEndpoints.Testing, Src/Testing/AppFixture.Waf.cs + DisableWafCacheAttribute.cs):
//
//     "we're using an async friendly lazy wrapper to ensure that no more than 1 waf instance is ever created
//      per derived AppFixture type in a high concurrency situation."
//     "...never boot up more than one SUT/WAF no matter how many test-classes are using an AppFixture."
//
// ROOT CAUSE (from the stack traces this repro produces):
//
//   WafCache + AsyncLazy only serialize creation of the WafWrapper *object*. The host is not built there — it is
//   built lazily on first access. AppFixture.InitializeAsync runs for EVERY fixture instance and does:
//
//       _wafInstance = await WafCache.GetOrAdd(GetType(), _ => new(WafInitializer)); // one WafWrapper, host NOT built
//       Client = _wafInstance.CreateClient();                                        // <-- triggers the host build
//
//   Because every test class's fixture instance calls CreateClient() on the SAME shared WafWrapper, and
//   WebApplicationFactory's first-call host build (EnsureServer/StartServer) is not synchronized, N test classes
//   starting in parallel all run CreateHost -> Program.Main -> UseFastEndpoints -> MapFastEndpoints
//   CONCURRENTLY. MapFastEndpoints mutates a shared System.Text.Json ConfigurationList, so the concurrent builds
//   race on it.
//
// OBSERVED (run the suite ~20-30x; intermittent):
//
//   * System.ArgumentException : Source array was not long enough...
//       at System.Collections.Generic.List`1.Insert
//       at System.Text.Json.Serialization.ConfigurationList`1.Insert
//       at FastEndpoints.MainExtensions.MapFastEndpoints
//       at FastEndpoints.MainExtensions.UseFastEndpoints
//       at Program.<Main>$
//       at FastEndpoints.Testing.AppFixture`1.ConfigureAppHost / WafWrapper.CreateHost
//       at WebApplicationFactory`1.StartServer / CreateClient
//       at FastEndpoints.Testing.AppFixture`1.InitializeAsync
//   * System.NullReferenceException at System.Text.Json...JsonTypeInfoResolverChain.GetTypeInfo (during a
//       request the SUT serializes while another build is still mutating the shared serializer options).
//
// THE FIX CONFIRMS THE DIAGNOSIS:
//   Building the host ONCE, single-threaded, before the parallel classes start (e.g. CreateClient() inside an
//   xUnit assembly fixture, or forcing the build inside WafInitializer) makes every run pass. The defect is the
//   un-serialized first host build, not anything in the test code.
//
// SECONDARY (silent) SYMPTOM:
//   When the concurrent build does NOT throw, it can still leave AppFixture.Services and Server.Services pointing
//   at different DI containers (different singletons). SutProbe + the assertion below catch that milder variant.
//
// ENVIRONMENT: net10.0, FastEndpoints.Testing 8.1.0, xunit.v3 3.2.2 (also observed on 7.1.1).
// =================================================================================================================

/// <summary>
/// Shared fixture type for the repro. The PreSetupAsync delay only lines the parallel builds up so they hit the
/// shared System.Text.Json config at the same time (it widens an existing window; it does not create the race).
/// </summary>
public sealed class WafRaceApp : AppFixture<Program>
{
    protected override async ValueTask PreSetupAsync() => await Task.Delay( 250 );

    protected override void ConfigureServices( IServiceCollection s ) => s.AddSingleton<SutProbe>();
}

/// <summary>
/// Singleton whose construction count reveals how many distinct SUT / DI-container instances were produced. With
/// FastEndpoints' "one WAF per fixture type" guarantee this is constructed exactly once.
/// </summary>
public sealed class SutProbe
{
    private static int constructions;
    private static readonly ConcurrentDictionary<int, byte> seen = new();

    public static int ConstructionCount => Volatile.Read( ref constructions );
    public static int DistinctSutsSeen => seen.Count;

    public int Id { get; } = Interlocked.Increment( ref constructions );

    public static void Record( int id ) => seen.TryAdd( id, 0 );
}

/// <summary>
/// Secondary (silent-symptom) assertion: resolving from both providers catches the case where the concurrent
/// build did not throw but left Services and Server.Services as different containers. Note the PRIMARY symptom is
/// the InitializeAsync crash above, which happens before this body ever runs.
/// </summary>
internal static class WafRaceAssertions
{
    public static void AssertSingleSut( WafRaceApp app )
    {
        var fromServices = app.Services.GetRequiredService<SutProbe>();
        var fromServer = app.Server.Services.GetRequiredService<SutProbe>();

        SutProbe.Record( fromServices.Id );
        SutProbe.Record( fromServer.Id );

        fromServer.Id.ShouldBe(
            fromServices.Id,
            $"AppFixture.Services resolved SutProbe #{fromServices.Id} but AppFixture.Server.Services (the provider " +
            $"the request pipeline uses) resolved SutProbe #{fromServer.Id} from the SAME fixture — the WAF exposes " +
            $"two DI containers. Distinct SUTs seen across classes so far: {SutProbe.DistinctSutsSeen}; total " +
            $"SutProbe constructions: {SutProbe.ConstructionCount} (expected 1)." );
    }
}

// --- N independent, parallel test classes, all sharing the one WafRaceApp fixture type -------------------------
// Each is its own xUnit collection, so their InitializeAsync (and the host-building CreateClient call inside it)
// run concurrently and race. More classes => wider window.

public sealed class WafRace_01( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_02( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_03( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_04( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_05( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_06( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_07( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_08( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_09( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_10( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_11( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_12( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_13( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_14( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_15( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_16( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_17( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_18( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_19( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_20( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_21( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_22( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_23( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_24( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
public sealed class WafRace_25( WafRaceApp App ) : TestBase<WafRaceApp> { [Fact] public void Sut_is_single_shared_instance() => WafRaceAssertions.AssertSingleSut( App ); }
