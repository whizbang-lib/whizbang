// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2518: a strongly-typed id in a perspective document is written as its UUID string, and the stored-form rewrite runs,
/// only once the whole fleet can take it. Each instance's heartbeat says it reads the UUID string (strong-id document level 1;
/// a release before says nothing) and, once it does, that it writes it. The schema's gate
/// (<c>wh_strong_id_document_gate</c>) latches once every live instance reads it, which switches this process's writes;
/// the rewrite waits until every live instance also writes it. A version comparison decides nothing: two prereleases
/// of one release differ only in what they announce.
/// </summary>
/// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/StrongIdDocumentGate.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/562_StrongIdsStoredAsUuidStrings.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class StrongIdDocumentGateTests : EFCoreTestBase {
  private const string READS = """{"stored_form_level":2,"strong_id_document_level":1}""";
  private const string WRITES = """{"stored_form_level":2,"strong_id_document_level":1,"strong_id_document_form":"uuid-string"}""";
  private const string EARLIER = """{"stored_form_level":2}""";
  private static readonly DateTime _written = new(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);

  [Test]
  public async Task AFreshService_StaysClosed_UntilAnInstanceThatReadsTheUuidStringIsLiveAsync() {
    await using var conn = await _openAsync();

    var empty = await StrongIdDocumentGate.CheckAsync(conn, "public");
    await _registerThisBuildAsync();
    var registered = await StrongIdDocumentGate.CheckAsync(conn, "public");

    await Assert.That(empty.State).IsEqualTo(StrongIdDocumentGateState.Closed);
    await Assert.That(empty.Status).IsEqualTo("closed (0 of 0 live instances read strong ids as UUID strings)");
    await Assert.That(registered.Status).IsEqualTo("opened").Because("the one live instance is this build, whose heartbeat says strong-id document level 1");
    await Assert.That(await _scalarAsync(conn, "SELECT metadata ->> 'strong_id_document_level' FROM wh_service_instances LIMIT 1"))
      .IsEqualTo("1").Because("the EF Core driver's heartbeat wrote this build's level");
    await Assert.That(await _flagAsync(conn)).IsEqualTo("true");
    await Assert.That(StrongIdDocumentForms.IsOpen(conn.Database, "public")).IsTrue()
      .Because("this process's writes switch with the gate");
  }

  /// <summary>
  /// An instance of an earlier release holds both the write form and the rewrite; so does one of an earlier prerelease of
  /// the same release, whose numeric version is the same: what it announces decides, not its version (#2518).
  /// </summary>
  [Test]
  [Arguments("0.4522.0", "0.4523.0")]
  [Arguments("0.4522.0-alpha.356", "0.4522.0-alpha.357")]
  public async Task AnInstanceThatDoesNotReadTheUuidString_HoldsTheWriteFormAndTheRewrite_WhateverItsVersionAsync(
      string earlier, string current) {
    await using var conn = await _openAsync();
    var older = await _registerAsync(conn, EARLIER, earlier);
    await _registerAsync(conn, WRITES, current);

    var gate = await StrongIdDocumentGate.CheckAsync(conn, "public");
    var hold = await StrongIdDocumentGate.RewriteHoldAsync(conn, "public");
    var run = await _runRewriteAsync();

    await Assert.That(gate.State).IsEqualTo(StrongIdDocumentGateState.Closed);
    await Assert.That(gate.Status).IsEqualTo("closed (1 of 2 live instances read strong ids as UUID strings)");
    await Assert.That(StrongIdDocumentForms.IsOpen(conn.Database, "public")).IsFalse()
      .Because($"an instance of {earlier} is live, whose Entity Framework reader cannot read the UUID string");
    await Assert.That(WhizbangIdDocumentForm.ProcessWritesUuidString).IsFalse()
      .Because("a schema this process writes to is held, so the process writes the object form");
    await Assert.That(hold).IsNotNull();
    await Assert.That(run.Outcome).IsEqualTo(BatchedRewriteOutcome.HeldForFleet);
    await Assert.That(await _rewriteRanAsync(conn)).IsFalse();
    await Assert.That(await _flagAsync(conn)).IsNull().Because("while closed, nothing is latched");

    await _executeAsync(conn, "DELETE FROM wh_service_instances WHERE instance_id = @i", ("i", older));
    var after = await StrongIdDocumentGate.CheckAsync(conn, "public");

    await Assert.That(after.Status).IsEqualTo("opened").Because("the last instance that could not read it has left");
    await Assert.That(StrongIdDocumentForms.IsOpen(conn.Database, "public")).IsTrue();
  }

  /// <summary>
  /// The gate reads the strong-id marker alone (round 9): an instance without it holds the write form and the rewrite
  /// however high its <c>stored_form_level</c>, which belongs to other features (#2323, #2625) and is frozen at 2.
  /// </summary>
  [Test]
  [Arguments(2)]
  [Arguments(99)]
  public async Task AnInstanceWithoutTheStrongIdMarker_HoldsTheWriteFormAndTheRewrite_WhateverItsStoredFormLevelAsync(int storedFormLevel) {
    await using var conn = await _openAsync();
    await _registerAsync(conn, $$"""{"stored_form_level":{{storedFormLevel}}}""", "0.4600.0");
    await _registerAsync(conn, WRITES, "0.4601.0");

    var gate = await StrongIdDocumentGate.CheckAsync(conn, "public");
    var run = await _runRewriteAsync();

    await Assert.That(gate.State).IsEqualTo(StrongIdDocumentGateState.Closed)
      .Because($"stored_form_level {storedFormLevel} says nothing about reading a strongly-typed id stored as its UUID string");
    await Assert.That(gate.Status).IsEqualTo("closed (1 of 2 live instances read strong ids as UUID strings)");
    await Assert.That(run.Outcome).IsEqualTo(BatchedRewriteOutcome.HeldForFleet);
    await Assert.That(await _flagAsync(conn)).IsNull();
  }

  /// <summary>
  /// The marker alone opens the gate: an instance that says strong-id document level 1 with no stored form level at all,
  /// or one below the packed-vector level, reads the UUID string.
  /// </summary>
  [Test]
  public async Task TheStrongIdMarker_OpensTheGate_WithoutAnyStoredFormLevelAsync() {
    await using var conn = await _openAsync();
    await _registerAsync(conn, """{"strong_id_document_level":1,"strong_id_document_form":"uuid-string"}""", "0.4601.0");
    await _registerAsync(conn, """{"stored_form_level":1,"strong_id_document_level":1}""", "0.4601.0");

    var gate = await StrongIdDocumentGate.CheckAsync(conn, "public");

    await Assert.That(gate.Status).IsEqualTo("opened");
  }

  /// <summary>
  /// While an instance that cannot read the UUID string is live, neither writer of a document writes it: the atomic upsert
  /// and Entity Framework both store the id in the object form every release reads (#2518).
  /// </summary>
  [Test]
  public async Task WhileAnEarlierInstanceIsLive_NeitherWriterWritesTheUuidStringAsync() {
    await using var conn = await _openAsync();
    await _registerAsync(conn, EARLIER, "0.4522.0-alpha.356");
    await _registerAsync(conn, WRITES, "0.4522.0-alpha.357");
    await Assert.That((await StrongIdDocumentGate.CheckAsync(conn, "public")).State).IsEqualTo(StrongIdDocumentGateState.Closed);
    var upserted = (Guid)TrackedGuid.New();
    var added = (Guid)TrackedGuid.New();

    await using (var context = CreateDbContext()) {
      await new PostgresUpsertStrategy().UpsertPerspectiveRowAsync(context, "wh_per_order", upserted,
        new Order { OrderId = new TestOrderId(upserted), Amount = 1m, Status = "atomic" },
        new PerspectiveMetadata { EventType = "OrderCreated", EventId = TrackedGuid.New().ToString(), Timestamp = _written },
        new PerspectiveScope());
    }
    await using (var context = CreateDbContext()) {
      context.Set<PerspectiveRow<Order>>().Add(new PerspectiveRow<Order> {
        Id = added,
        Data = new Order { OrderId = new TestOrderId(added), Amount = 2m, Status = "ef" },
        Metadata = new PerspectiveMetadata { EventType = "OrderCreated", EventId = TrackedGuid.New().ToString(), Timestamp = _written },
        Scope = new PerspectiveScope(),
        CreatedAt = _written,
        UpdatedAt = _written,
        Version = 1,
      });
      await context.SaveChangesAsync();
    }

    await Assert.That(await _scalarAsync(conn, $"SELECT jsonb_typeof(data -> 'OrderId') FROM wh_per_order WHERE id = '{upserted}'"))
      .IsEqualTo("object").Because("the atomic upsert writes the form the earlier release reads");
    await Assert.That(await _scalarAsync(conn, $"SELECT jsonb_typeof(data -> 'OrderId') FROM wh_per_order WHERE id = '{added}'"))
      .IsEqualTo("object").Because("so does Entity Framework");
    await using var reader = CreateDbContext();
    await Assert.That(await reader.Set<PerspectiveRow<Order>>().AsNoTracking()
      .Where(r => r.Data.OrderId == new TestOrderId(added)).Select(r => r.Id).ToListAsync()).IsEquivalentTo([added]);
  }

  [Test]
  public async Task AStaleEarlierInstance_IsNotLive_AndHoldsNothingAsync() {
    await using var conn = await _openAsync();
    var older = await _registerAsync(conn, EARLIER, "0.4522.0-alpha.356");
    await _registerAsync(conn, READS, "0.4522.0-alpha.357");
    await _executeAsync(conn, "UPDATE wh_service_instances SET last_heartbeat_at = now() - interval '1 hour' WHERE instance_id = @i",
      ("i", older));

    await Assert.That((await StrongIdDocumentGate.CheckAsync(conn, "public")).Status).IsEqualTo("opened");
  }

  /// <summary>
  /// Once open, the rewrite still waits for every live instance to write the UUID string, so none writes the object form
  /// behind it; it runs once they all do (#2518).
  /// </summary>
  [Test]
  public async Task TheRewrite_WaitsUntilEveryLiveInstanceWritesTheUuidString_ThenRunsAsync() {
    await using var conn = await _openAsync();
    var reader = await _registerAsync(conn, READS, "0.4522.0");
    await _registerAsync(conn, WRITES, "0.4522.0");
    await Assert.That((await StrongIdDocumentGate.CheckAsync(conn, "public")).Status).IsEqualTo("opened");

    var open = await StrongIdDocumentGate.CheckAsync(conn, "public");
    var held = await _runRewriteAsync();

    await Assert.That(open.State).IsEqualTo(StrongIdDocumentGateState.Open);
    await Assert.That(open.Status).IsEqualTo("open (1 of 2 live instances write strong ids as UUID strings)");
    await Assert.That(held.Outcome).IsEqualTo(BatchedRewriteOutcome.HeldForFleet);
    await Assert.That(await _rewriteRanAsync(conn)).IsFalse();

    await _registerAsync(conn, WRITES, "0.4522.0", reader);
    var ready = await StrongIdDocumentGate.CheckAsync(conn, "public");
    await _runRewriteAsync();

    await Assert.That(ready.State).IsEqualTo(StrongIdDocumentGateState.Ready);
    await Assert.That(await _rewriteRanAsync(conn)).IsTrue();
  }

  /// <summary>
  /// The latch is one-way: an instance that cannot read the UUID string starting later does not close it. Each check
  /// names it, with a Warning when the set of such instances changes and on the gauge for as long as it is live (#2518).
  /// </summary>
  [Test]
  public async Task OnceOpen_AnEarlierInstanceThatJoins_IsNamedByEveryCheck_AndTheGateStaysOpenAsync() {
    await using var conn = await _openAsync();
    await _registerAsync(conn, WRITES, "0.4522.0");
    await Assert.That((await StrongIdDocumentGate.CheckAsync(conn, "public")).Status).IsEqualTo("opened");
    var logger = new TestLogger<StrongIdDocumentGateTests>();
    var earlier = await _registerAsync(conn, EARLIER, "0.4521.0");

    var first = await StrongIdDocumentGate.CheckAsync(conn, "public", logger);
    var second = await StrongIdDocumentGate.CheckAsync(conn, "public", logger);
    var gauged = _observeUnreadable(conn.Database, "public");

    await Assert.That(first.State).IsEqualTo(StrongIdDocumentGateState.Open);
    await Assert.That(first.Status).IsEqualTo(
      "open (1 of 2 live instances write strong ids as UUID strings); 1 live instances cannot read them");
    await Assert.That(first.Unreadable.Select(i => i.InstanceId)).IsEquivalentTo([earlier]);
    await Assert.That(first.Unreadable[0].StrongIdDocumentLevel).IsNull();
    await Assert.That(second.Unreadable.Select(i => i.InstanceId)).IsEquivalentTo([earlier]);
    await Assert.That(logger.LoggedMessages.Count(m => m.Contains(earlier.ToString(), StringComparison.Ordinal))).IsEqualTo(1)
      .Because("the Warning comes when the set of unreadable instances changes, not on every check");
    await Assert.That(gauged).IsEquivalentTo([earlier.ToString()]);
    await Assert.That(StrongIdDocumentForms.IsOpen(conn.Database, "public")).IsTrue();
  }

  /// <summary>Once no unreadable instance is live, the gauge names none.</summary>
  [Test]
  public async Task OnceTheEarlierInstanceIsGone_TheGaugeNamesNoneAsync() {
    await using var conn = await _openAsync();
    await _registerAsync(conn, WRITES, "0.4522.0");
    await StrongIdDocumentGate.CheckAsync(conn, "public");
    var earlier = await _registerAsync(conn, EARLIER, "0.4521.0");
    await StrongIdDocumentGate.CheckAsync(conn, "public");
    var named = _observeUnreadable(conn.Database, "public");

    await _executeAsync(conn, "DELETE FROM wh_service_instances WHERE instance_id = @i", ("i", earlier));
    var after = await StrongIdDocumentGate.CheckAsync(conn, "public");

    await Assert.That(named).IsEquivalentTo([earlier.ToString()]);
    await Assert.That(after.Unreadable).IsEmpty();
    await Assert.That(_observeUnreadable(conn.Database, "public")).IsEmpty();
  }

  /// <summary>
  /// An operator reads where a schema stands without latching it: the status function never writes the flag, even when
  /// every live instance reads the UUID string (#2518).
  /// </summary>
  [Test]
  public async Task TheStatusFunction_NeverLatchesTheGateAsync() {
    await using var conn = await _openAsync();
    await _registerAsync(conn, READS, "0.4522.0");

    var status = await _scalarAsync(conn, "SELECT wh_strong_id_document_status()");

    await Assert.That(status).IsEqualTo("closed (1 of 1 live instances read strong ids as UUID strings)");
    await Assert.That(await _flagAsync(conn)).IsNull();
    await Assert.That((await StrongIdDocumentGate.CheckAsync(conn, "public")).Status).IsEqualTo("opened");
    await Assert.That(await _scalarAsync(conn, "SELECT wh_strong_id_document_status()"))
      .IsEqualTo("open (0 of 1 live instances write strong ids as UUID strings)");
  }

  [Test]
  public async Task AFlagWrittenByHandOtherThanTrue_IsNotOpenAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn,
      "INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('strong_id_uuid_string_documents', 'false', 'boolean')");
    await _registerAsync(conn, EARLIER, "0.4521.0");

    await Assert.That((await StrongIdDocumentGate.CheckAsync(conn, "public")).State).IsEqualTo(StrongIdDocumentGateState.Closed);
  }

  /// <summary>
  /// A schema with no gate (not yet migrated, or migrated by an earlier release) is held, so nothing this process writes
  /// to it carries the UUID string, which that schema's readers may not read (#2518).
  /// </summary>
  [Test]
  public async Task ASchemaWithoutTheGate_IsUnavailable_AndHeld_SoNothingWritesTheUuidStringIntoItAsync() {
    await using var conn = await _openAsync();

    var answer = await StrongIdDocumentGate.CheckAsync(conn, "no_such_schema");

    await Assert.That(answer.State).IsEqualTo(StrongIdDocumentGateState.Unavailable);
    await Assert.That(StrongIdDocumentForms.IsHeld(conn.Database, "no_such_schema")).IsTrue();
    await Assert.That(WhizbangIdDocumentForm.WritesUuidStringTo(conn.Database, "no_such_schema")).IsFalse();
  }

  /// <summary>
  /// A gate that could not be asked holds its schema, so the process keeps the form every release reads: under a
  /// provisional name while the server has not named the database, and under the server's name once it has.
  /// </summary>
  [Test]
  public async Task HoldUnasked_HoldsTheSchema_AndTheHoldFollowsTheServersNameAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    StrongIdDocumentGate.HoldUnasked(conn, "unasked");
    var provisional = PostgresServerDatabase.KeyOf(conn);

    await conn.OpenAsync();
    var database = await PostgresServerDatabase.ResolveAsync(conn);

    await Assert.That(provisional).StartsWith("?");
    await Assert.That(StrongIdDocumentForms.IsHeld(provisional, "unasked")).IsFalse();
    await Assert.That(StrongIdDocumentForms.IsHeld(database, "unasked")).IsTrue()
      .Because("the hold moved to the name the server gives the database");
  }

  /// <summary>
  /// A connection opened synchronously learns the server's name for its database the same way: asked once, the hold
  /// recorded under the provisional name follows it, and the next resolve answers from what was learned.
  /// </summary>
  [Test]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "S6966:Awaitable method should be used", Justification = "The synchronous open and resolve are what is under test.")]
  public async Task Resolve_OnASynchronouslyOpenedConnection_AsksTheServerOnce_AndTheHoldFollowsItsNameAsync() {
    var fresh = await Whizbang.Testing.Containers.PerTestDatabaseFactory.CreateAsync("sync_resolve");
    try {
      await using var conn = new NpgsqlConnection(fresh.ConnectionString);
      StrongIdDocumentGate.HoldUnasked(conn, "sync_unasked");
      var provisional = PostgresServerDatabase.KeyOf(conn);
      conn.Open();

      var first = PostgresServerDatabase.Resolve(conn);
      var second = PostgresServerDatabase.Resolve(conn);

      await Assert.That(first).IsEqualTo(fresh.Name);
      await Assert.That(second).IsEqualTo(first);
      await Assert.That(StrongIdDocumentForms.IsHeld(provisional, "sync_unasked")).IsFalse();
      await Assert.That(StrongIdDocumentForms.IsHeld(fresh.Name, "sync_unasked")).IsTrue()
        .Because("asking the server moved the hold to the name it gives the database");
    } finally {
      await Whizbang.Testing.Containers.PerTestDatabaseFactory.DropAsync(fresh.Name);
    }
  }

  [Test]
  [Arguments("ready", StrongIdDocumentGateState.Ready)]
  [Arguments("opened", StrongIdDocumentGateState.Open)]
  [Arguments("open (1 of 2 live instances write strong ids as UUID strings)", StrongIdDocumentGateState.Open)]
  [Arguments("open (1 of 2 live instances write strong ids as UUID strings); 1 live instances cannot read them", StrongIdDocumentGateState.Open)]
  [Arguments("closed (0 of 0 live instances read strong ids as UUID strings)", StrongIdDocumentGateState.Closed)]
  public async Task StateOf_ReadsTheGatesWordsAsync(string status, StrongIdDocumentGateState expected) =>
    await Assert.That(StrongIdDocumentGate.StateOf(status)).IsEqualTo(expected);

  // ===== Helpers =====

  /// <summary>The instance ids the unreadable-instances gauge names for one schema, read through a meter listener.</summary>
  private static List<string> _observeUnreadable(string database, string schema) {
    var named = new List<string>();
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, l) => {
      if (instrument.Meter == StrongIdDocumentGate.UnreadableMeter
          && instrument.Name == StrongIdDocumentGate.UNREADABLE_INSTRUMENT_NAME) {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<int>((_, _, tags, _) => {
      var tagged = new Dictionary<string, string?>(StringComparer.Ordinal);
      foreach (var tag in tags) {
        tagged[tag.Key] = tag.Value as string;
      }
      if (tagged.GetValueOrDefault("database") == database && tagged.GetValueOrDefault("schema") == schema
          && tagged.GetValueOrDefault("instance_id") is { } instance) {
        named.Add(instance);
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return named;
  }

  /// <summary>Registers an instance of this build through the EF Core driver's heartbeat.</summary>
  private async Task _registerThisBuildAsync() {
    await using var dbContext = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      dbContext, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    var accepted = await coordinator.RecordHeartbeatAsync(new HeartbeatRequest((Guid)TrackedGuid.New(), "svc", "this-build", 1));
    await Assert.That(accepted).IsTrue();
  }

  /// <summary>Registers, or beats again for, a live instance whose heartbeat says <paramref name="metadata"/>.</summary>
  private static async Task<Guid> _registerAsync(NpgsqlConnection conn, string metadata, string libraryVersion, Guid? instance = null) {
    var id = instance ?? (Guid)TrackedGuid.New();
    await _executeAsync(conn, "SELECT record_heartbeat(@i, 'svc', 'host', 2, @m::jsonb, NULL, @v)",
      ("i", id), ("m", metadata), ("v", libraryVersion));
    return id;
  }

  /// <summary>
  /// One batch of a stand-in rewrite under the strong-id gate: its statement marks that it ran, so the test reads whether
  /// the gate let it.
  /// </summary>
  private async Task<BatchedRewriteRun> _runRewriteAsync() =>
    await BatchedRewriteRunner.RunAsync(
      new BatchedRewriteRequest(
        () => new NpgsqlConnection(ConnectionString), "public", BatchedRewriteLockKey.Compute("public"),
        [("strong-id-scalar:gate_probe:0", "CREATE TABLE IF NOT EXISTS strong_id_gate_probe_ran (ran boolean)")], 60),
      new BatchedRewriteBudget(1, TimeSpan.FromDays(1)),
      (connection, ct) => StrongIdDocumentGate.RewriteHoldAsync(connection, "public", ct),
      applier: null,
      new Microsoft.Extensions.Time.Testing.FakeTimeProvider());

  private static async Task<bool> _rewriteRanAsync(NpgsqlConnection conn) =>
    await _scalarAsync(conn, "SELECT to_regclass('strong_id_gate_probe_ran') IS NOT NULL") == "True";

  private static Task<string?> _flagAsync(NpgsqlConnection conn) =>
    _scalarAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'strong_id_uuid_string_documents'");

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task<string?> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    return await cmd.ExecuteScalarAsync() is { } value and not DBNull ? value.ToString() : null;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
