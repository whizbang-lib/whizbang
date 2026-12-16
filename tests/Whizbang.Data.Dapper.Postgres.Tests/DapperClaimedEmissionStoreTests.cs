// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper driver's claim store: the same claim table, the same rules and the same SQL as the EF Core
/// driver's, so <c>PublishOnceAsync</c> and everything built on it (saga completion, the saga finality
/// claim, the saga claim prune) work on either driver.
/// </summary>
/// <docs>fundamentals/dispatcher/publish-once</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperClaimedEmissionStore.cs</code-under-test>
[Category("Integration")]
[Category("Dispatcher")]
public class DapperClaimedEmissionStoreTests : PostgresTestBase {
  /// <summary>How long a new connection to the test's database takes to log in, in the test that slows it: as under load.</summary>
  private const double SLOW_LOGIN_SECONDS = 5.2;

  [Test]
  public async Task Constructor_NullConnectionString_ThrowsAsync() {
    await Assert.That(() => new DapperClaimedEmissionStore(null!)).ThrowsExactly<ArgumentNullException>();
  }

  [Test]
  public async Task TryClaim_SecondAttemptSameKey_ReturnsFalseAsync() {
    var store = new DapperClaimedEmissionStore(ConnectionString);
    var key = $"test:{Guid.NewGuid():N}";

    var first = await store.TryClaimAsync(key, TrackedGuid.New(), CancellationToken.None);
    var second = await store.TryClaimAsync(key, TrackedGuid.New(), CancellationToken.None);

    await Assert.That(first).IsTrue();
    await Assert.That(second).IsFalse().Because("the first claimant of a key holds it until it is released");
  }

  /// <summary>
  /// The holder read back is the winner's, not a later loser's, and a key nobody holds has none: the saga
  /// framework reads it to tell which ending won a run's finality claim.
  /// </summary>
  [Test]
  public async Task GetClaimedBy_ReturnsTheWinningEventIdAsync() {
    var store = new DapperClaimedEmissionStore(ConnectionString);
    var key = $"test:{Guid.NewGuid():N}";
    var winner = TrackedGuid.New();

    await store.TryClaimAsync(key, winner, CancellationToken.None);
    await store.TryClaimAsync(key, TrackedGuid.New(), CancellationToken.None);

    await Assert.That(await store.GetClaimedByAsync(key, CancellationToken.None)).IsEqualTo((Guid?)winner);
    await Assert.That(await store.GetClaimedByAsync($"test:{Guid.NewGuid():N}:free", CancellationToken.None)).IsNull()
      .Because("a key nobody holds has no holder");
  }

  [Test]
  public async Task FindClaimed_ReturnsExactlyTheHeldKeys_AndNoKeysReadsNoneAsync() {
    var store = new DapperClaimedEmissionStore(ConnectionString);
    var held = $"test:{Guid.NewGuid():N}:held";
    var free = $"test:{Guid.NewGuid():N}:free";
    await store.TryClaimAsync(held, TrackedGuid.New(), CancellationToken.None);

    await Assert.That(await store.FindClaimedAsync([held, free], CancellationToken.None)).IsEquivalentTo([held]);
    await Assert.That(await store.FindClaimedAsync([], CancellationToken.None)).IsEmpty();
  }

  [Test]
  public async Task Release_HeldKey_CanBeClaimedAgain_AndAFreeKeyReportsNothingReleasedAsync() {
    var store = new DapperClaimedEmissionStore(ConnectionString);
    var key = $"test:{Guid.NewGuid():N}";
    await store.TryClaimAsync(key, TrackedGuid.New(), CancellationToken.None);

    var released = await store.ReleaseAsync(key, CancellationToken.None);
    var releasedAgain = await store.ReleaseAsync(key, CancellationToken.None);
    var reclaimed = await store.TryClaimAsync(key, TrackedGuid.New(), CancellationToken.None);

    await Assert.That(released).IsTrue();
    await Assert.That(releasedAgain).IsFalse();
    await Assert.That(reclaimed).IsTrue();
  }

  [Test]
  public async Task Prune_RemovesOnlyThePrefixesClaimsTakenBeforeTheCutoffAsync() {
    var store = new DapperClaimedEmissionStore(ConnectionString);
    var run = Guid.NewGuid().ToString("N");
    var prefix = $"prune_test-{run}:";
    var old = $"{prefix}old";
    var recent = $"{prefix}recent";
    var likeWildcard = $"pruneXtest-{run}:old";
    foreach (var key in new[] { old, recent, likeWildcard }) {
      await store.TryClaimAsync(key, TrackedGuid.New(), CancellationToken.None);
    }
    await _executeAsync("UPDATE wh_unique_emission_claims SET claimed_at = NOW() - INTERVAL '30 days' WHERE claim_key = ANY(@keys)", [old, likeWildcard]);

    var pruned = await store.PruneAsync(prefix, (await _databaseNowAsync()).AddDays(-7), CancellationToken.None);

    await Assert.That(pruned).IsEqualTo(1);
    await Assert.That(await store.FindClaimedAsync([old, recent, likeWildcard], CancellationToken.None)).IsEquivalentTo([recent, likeWildcard])
      .Because("the prefix is matched literally");
  }

  [Test]
  public async Task PruneExpired_RemovesExpiredClaims_AndKeepsRetainedPrefixesAndUnexpiredOnesAsync() {
    var store = new DapperClaimedEmissionStore(ConnectionString);
    var run = Guid.NewGuid().ToString("N");
    var expired = $"publish-once-{run}:expired";
    var live = $"publish-once-{run}:live";
    var retained = $"keep_{run}:abandoned";
    foreach (var key in new[] { expired, live, retained }) {
      await store.TryClaimAsync(key, TrackedGuid.New(), CancellationToken.None);
    }
    await _executeAsync("UPDATE wh_unique_emission_claims SET expires_at = NOW() - INTERVAL '400 days' WHERE claim_key = ANY(@keys)", [expired, retained]);

    var pruned = await store.PruneExpiredAsync((await _databaseNowAsync()).AddDays(-300), [$"keep_{run}:"], 100, CancellationToken.None);

    await Assert.That(pruned).IsEqualTo(1);
    await Assert.That(await store.FindClaimedAsync([expired, live, retained], CancellationToken.None)).IsEquivalentTo([live, retained]);
  }

  [Test]
  public async Task Arguments_AreCheckedBeforeAnyConnectionAsync() {
    var store = new DapperClaimedEmissionStore("Host=unreachable.invalid;Database=none");

    await Assert.That(() => store.TryClaimAsync(" ", Guid.Empty, CancellationToken.None)).ThrowsExactly<ArgumentException>();
    await Assert.That(() => store.FindClaimedAsync(null!, CancellationToken.None)).ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => store.ReleaseAsync(" ", CancellationToken.None)).ThrowsExactly<ArgumentException>();
    await Assert.That(() => store.GetClaimedByAsync(" ", CancellationToken.None)).ThrowsExactly<ArgumentException>();
    await Assert.That(() => store.PruneAsync(" ", DateTimeOffset.UnixEpoch, CancellationToken.None)).ThrowsExactly<ArgumentException>();
    await Assert.That(() => store.PruneExpiredAsync(DateTimeOffset.UnixEpoch, [], 0, CancellationToken.None)).ThrowsExactly<ArgumentOutOfRangeException>();
    await Assert.That(() => store.PruneExpiredAsync(DateTimeOffset.UnixEpoch, null!, 1, CancellationToken.None)).ThrowsExactly<ArgumentNullException>();
  }

  /// <summary>A connection that cannot be opened fails the call and leaves no connection behind.</summary>
  [Test]
  public async Task TryClaim_DatabaseUnreachable_FailsTheCallAsync() {
    var missing = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = $"missing_{Guid.NewGuid():N}", Pooling = false }.ConnectionString;
    var store = new DapperClaimedEmissionStore(missing);

    await Assert.That(() => store.TryClaimAsync("k", TrackedGuid.New(), CancellationToken.None)).Throws<PostgresException>();
  }

  /// <summary>
  /// A call that fails after its connection opened (here, while the store asks the server for its schema) fails the
  /// call and returns the connection to the pool. The pool holds one connection, so a leaked one would leave every
  /// later open waiting out the pool's timeout and then failing.
  /// </summary>
  [Test]
  public async Task TryClaim_FailingAfterTheConnectionOpens_FailsTheCall_AndReturnsTheConnectionAsync() {
    // The search path is a server option, not the string's Search Path, so the store asks the server for its schema;
    // the schema it puts ahead of pg_catalog has a current_schema() that refuses.
    await _executeAsync("""
      CREATE SCHEMA refuses_lookup;
      CREATE FUNCTION refuses_lookup.current_schema() RETURNS name LANGUAGE plpgsql
        AS $$ BEGIN RAISE EXCEPTION 'schema lookup refused'; END $$;
      """, []);
    // A loaded server is slow to accept a connection: every connection to this test's database takes longer than five
    // seconds to establish, so the test cannot pass by finding the server idle.
    await _executeAsync($"""
      CREATE FUNCTION _wh_test_slow_login() RETURNS event_trigger LANGUAGE plpgsql AS $body$
      BEGIN
        PERFORM pg_sleep({SLOW_LOGIN_SECONDS.ToString(System.Globalization.CultureInfo.InvariantCulture)});
      END
      $body$;
      CREATE EVENT TRIGGER _wh_test_slow_login ON login EXECUTE FUNCTION _wh_test_slow_login();
      """, []);
    var refusing = new NpgsqlConnectionStringBuilder(ConnectionString) {
      Options = "-c search_path=refuses_lookup,pg_catalog",
      // Npgsql's default Timeout, which every other test connects under: it bounds establishing a connection too, so a
      // shorter one fails the test whenever the server is slow to accept one. A connection the first call kept would
      // still fail the second call, after that Timeout.
      MaxPoolSize = 1,
    }.ConnectionString;
    var store = new DapperClaimedEmissionStore(refusing);

    var first = await Assert.That(() => store.TryClaimAsync("k", TrackedGuid.New(), CancellationToken.None)).Throws<PostgresException>();
    var second = await Assert.That(() => store.GetClaimedByAsync("k", CancellationToken.None)).Throws<PostgresException>();
    await using var connection = new NpgsqlConnection(refusing);
    await connection.OpenAsync();

    await Assert.That(first!.MessageText).IsEqualTo("schema lookup refused");
    await Assert.That(second!.MessageText).IsEqualTo("schema lookup refused")
      .Because("the second call opened the pool's one connection again, so the first call gave it back");
    await Assert.That(connection.State).IsEqualTo(System.Data.ConnectionState.Open)
      .Because("both failed calls returned the pool's one connection");
    NpgsqlConnection.ClearPool(connection);
  }

  /// <summary>
  /// A host whose tables live in a named schema claims in that schema's table, found as the Dapper work
  /// coordinator finds it: the connection string's search path, skipping <c>$user</c> (#1894).
  /// </summary>
  [Test]
  public async Task TryClaim_NamedSchema_ClaimsInThatSchemasTableAsync() {
    const string schema = "svc_dapper_claims";
    await _executeAsync($"""
      CREATE SCHEMA IF NOT EXISTS {schema};
      CREATE TABLE IF NOT EXISTS {schema}.wh_unique_emission_claims (
        claim_key TEXT PRIMARY KEY,
        claimed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        claimed_by_event_id UUID NOT NULL,
        expires_at TIMESTAMPTZ NOT NULL DEFAULT (NOW() + INTERVAL '30 minutes'))
      """, []);
    var named = new NpgsqlConnectionStringBuilder(ConnectionString) { SearchPath = $"$user, {schema}" }.ConnectionString;
    var store = new DapperClaimedEmissionStore(named);
    var key = $"named:{Guid.NewGuid():N}";

    await store.TryClaimAsync(key, TrackedGuid.New(), CancellationToken.None);

    await using var connection = new NpgsqlConnection(ConnectionString);
    var inNamed = await connection.ExecuteScalarAsync<long>($"SELECT count(*) FROM {schema}.wh_unique_emission_claims WHERE claim_key = @key", new { key });
    var inPublic = await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM public.wh_unique_emission_claims WHERE claim_key = @key", new { key });
    await Assert.That(inNamed).IsEqualTo(1);
    await Assert.That(inPublic).IsEqualTo(0).Because("a claim in another schema's table is exactly-once against the wrong table");
  }

  /// <summary>
  /// The Dapper turnkey path registers the claim store, so <c>PublishOnceAsync</c> does not throw for want
  /// of one, and the general claim prune, so the claims it takes do not grow the table for good.
  /// </summary>
  [Test]
  public async Task AddClaimedEmissionStore_RegistersTheStoreAndTheGeneralPruneOnceAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.TryAddWhizbangDefaults();
    ServiceCollectionExtensions._addClaimedEmissionStore(services, "Host=localhost;Database=test;Username=u;Password=p");
    ServiceCollectionExtensions._addClaimedEmissionStore(services, "Host=localhost;Database=test;Username=u;Password=p");

    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    await Assert.That(scope.ServiceProvider.GetService<IClaimedEmissionStore>()).IsTypeOf<DapperClaimedEmissionStore>();
    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<ClaimedEmissionPruneStep>().Count()).IsEqualTo(1);
  }

  [Test]
  public async Task AddClaimedEmissionStore_OnAHostWithoutLogging_StillBuildsThePruneStepAsync() {
    var services = new ServiceCollection();
    ServiceCollectionExtensions._addClaimedEmissionStore(services, "Host=localhost;Database=test;Username=u;Password=p");

    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<ClaimedEmissionPruneStep>().Count()).IsEqualTo(1)
      .Because("a host that registers no logging still gets the prune, logging to nowhere");
  }

  // The claims are aged on the database clock, so the cutoff is read from it too: the host clock may disagree.
  private async Task<DateTimeOffset> _databaseNowAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    return await connection.ExecuteScalarAsync<DateTimeOffset>("SELECT NOW()");
  }

  private async Task _executeAsync(string sql, string[] keys) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.ExecuteAsync(sql, new { keys });
  }
}
