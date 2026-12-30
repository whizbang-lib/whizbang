// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Configuration;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2810 (transitional, removed before 1.0): the one-time catch-up pass that finds read models whose cursor applied its
/// stream in an order other than the replay order and declares a rewind for each. The shape a deployed system held: a
/// read model's streams settled in arrival order before the ordering fixes, an origin's later-committed event applied
/// first, and nothing revisiting them.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/ReplayOrderCatchUpStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/917_AReadModelOutOfReplayOrderIsRewoundOnce.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class ReplayOrderCatchUpStepTests : EFCoreTestBase {
  private const string ORDERS = "Probe.Orders+Projection";
  private const string INVOICES = "Probe.Invoices+Projection";
  private const string COLLECTIVE = "__collective__";
  private const string EVENT_TYPE = "Probe.Contracts.OrderPlaced, Probe.Contracts";
  private const string OTHER_TYPE = "Probe.Contracts.OrderNoted, Probe.Contracts";
  private const string OUT_OF_ORDER_METRIC = "whizbang.perspective.replay_order_catch_up.out_of_order";
  private const string DECLARED_METRIC = "whizbang.perspective.replay_order_catch_up.declared";
  private const string REMAINING_METRIC = "whizbang.perspective.replay_order_catch_up.remaining";
  private const int REWIND_REQUIRED = 32;
  private static readonly Guid _origin = Guid.Parse("7a000000-0000-0000-0000-000000000001");

  [Test]
  public async Task DryRun_CountsAndLogsPerPerspective_WritesNothing_AndCompletesOnceAsync() {
    await using var conn = await _openAsync();
    var (outOfOrder, _) = await _seedArrivedOutOfOrderAsync(conn, ORDERS);
    await _seedArrivedInOrderAsync(conn, ORDERS);
    await _seedArrivedOutOfOrderAsync(conn, INVOICES);
    var logger = new ListLogger();
    await using var meterServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var measured = new List<(string Name, long Value)>();
    using var listener = _listen(measured, meterServices.GetRequiredService<IMeterFactory>());
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterServices.GetRequiredService<IMeterFactory>()));
    await using var services = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.DryRun }, metrics);

    var result = await new ReplayOrderCatchUpStep(logger).CatchUpAsync(services, CancellationToken.None);

    await Assert.That((result.Walked, result.OutOfOrder, result.Declared, result.Remaining, result.Status))
      .IsEqualTo((3, 2, 0, 0L, "completed"));
    await Assert.That((await _cursorAsync(conn, outOfOrder, ORDERS)).Status & REWIND_REQUIRED).IsEqualTo(0)
      .Because("a dry run declares nothing");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_perspective_events")).IsEqualTo(0L);
    await Assert.That(logger.Entries.Count(e => e.Contains(ORDERS, StringComparison.Ordinal) && e.Contains("1 cursor", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("the pass says, per perspective, how many it found");
    await Assert.That(logger.Entries.Count(e => e.Contains("walked every cursor", StringComparison.Ordinal))).IsEqualTo(1);
    listener.RecordObservableInstruments();
    await Assert.That(measured.Where(m => m.Name == OUT_OF_ORDER_METRIC).Sum(m => m.Value)).IsEqualTo(2L);
    await Assert.That(measured.Last(m => m.Name == REMAINING_METRIC).Value).IsEqualTo(0L);

    var again = await new ReplayOrderCatchUpStep(logger).CatchUpAsync(services, CancellationToken.None);

    await Assert.That((again.Batches, again.Walked, again.Status)).IsEqualTo((0, 0, "caught-up"))
      .Because("a walk that has read every cursor in its mode does nothing more in it");
    await Assert.That(logger.Entries.Count(e => e.Contains("walked every cursor", StringComparison.Ordinal))).IsEqualTo(1);
  }

  [Test]
  public async Task AnOriginsEventsPublishedBeforeTheirStamp_AreJudgedByTheirOriginStreamVersion_AsTheReplayPlacesThemAsync() {
    // Merging #2810 with #2800: the replay places an event received without a commit sequence by its origin stream
    // version, so the catch-up must too. Each stream's ids sort against its versions (the later id at version 1).
    await using var conn = await _openAsync();
    var inVersionOrder = (Guid)TrackedGuid.New();
    var outOfVersionOrder = (Guid)TrackedGuid.New();
    var (early, late) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _seedReceivedAsync(conn, inVersionOrder, 1, late, originVersion: 1);
    await _seedReceivedAsync(conn, inVersionOrder, 2, early, originVersion: 2);
    await _seedCursorAsync(conn, inVersionOrder, ORDERS, early);
    var (early2, late2) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _seedReceivedAsync(conn, outOfVersionOrder, 1, late2, originVersion: 2);
    await _seedReceivedAsync(conn, outOfVersionOrder, 2, early2, originVersion: 1);
    await _seedCursorAsync(conn, outOfVersionOrder, ORDERS, early2);
    await using var declare = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Declare });

    var result = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(declare, CancellationToken.None);

    await Assert.That((result.Walked, result.OutOfOrder, result.Declared)).IsEqualTo((2, 1, 1));
    await Assert.That((await _cursorAsync(conn, inVersionOrder, ORDERS)).Status & REWIND_REQUIRED).IsEqualTo(0)
      .Because("stored in its origin's version order, the stream is in the replay's order whatever its ids");
    var (status, trigger) = await _cursorAsync(conn, outOfVersionOrder, ORDERS);
    await Assert.That(status & REWIND_REQUIRED).IsEqualTo(REWIND_REQUIRED);
    await Assert.That(trigger).IsEqualTo(late2).Because("the origin wrote version 1 second; the replay folds it first");
  }

  /// <summary>
  /// #3216: the walk places a composite's child the replay places: a child received without a position takes its
  /// composite's place (read from the first hop it stored), never its own id's. A stream holding the creating event and then
  /// the children of a composite its handling emitted after it, stored in that order, is in the replay's order though the
  /// first child's own id sorts below the creating event's; reading the child by its own id declared a rewind it did not need.
  /// </summary>
  [Test]
  public async Task ACompositesChildren_StoredWhereTheirCompositeWasEmitted_AreInTheReplaysOrder_WhateverTheirIdsAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var (created, composite, child0, child1) = _handlingWhoseFirstChildSortsBelowCreation();
    await _seedReceivedAsync(conn, stream, 1, created, originVersion: 1);
    // The creating event arrived with its origin commit sequence, as a current origin sends it.
    await _execAsync(conn, $"UPDATE wh_event_store SET origin_commit_sequence = 10 WHERE event_id = '{created}'");
    await _seedChildAsync(conn, stream, 2, child0, composite);
    await _seedChildAsync(conn, stream, 3, child1, composite);
    await _seedCursorAsync(conn, stream, ORDERS, child1);
    await using var declare = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Declare });

    var result = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(declare, CancellationToken.None);

    await Assert.That((result.Walked, result.OutOfOrder, result.Declared)).IsEqualTo((1, 0, 0));
    await Assert.That((await _cursorAsync(conn, stream, ORDERS)).Status & REWIND_REQUIRED).IsEqualTo(0);
  }

  private static (Guid Created, Guid Composite, Guid Child0, Guid Child1) _handlingWhoseFirstChildSortsBelowCreation() {
    var prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    for (var i = 1; i < 10_000; i++) {
      var cause = Guid.Parse($"{prefix}8000-{i:D12}");
      var created = Whizbang.Core.Messaging.EmissionIdentity.Derive(cause, "origin", "H", EVENT_TYPE, 0);
      var composite = Whizbang.Core.Messaging.EmissionIdentity.Derive(cause, "origin", "H", "Probe.Contracts.OrdersPlaced, Probe.Contracts", 1);
      var child0 = Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, 0, EVENT_TYPE);
      if (string.CompareOrdinal(child0.ToString("D"), created.ToString("D")) < 0) {
        return (created, composite, child0, Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, 1, EVENT_TYPE));
      }
    }
    throw new InvalidOperationException("no cause derives a first child below its creating event");
  }

  // A composite's child as the receiver stores it: no origin position, the slim stored form's first hop naming the composite.
  private static async Task _seedChildAsync(NpgsqlConnection conn, Guid streamId, int version, Guid id, Guid composite) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at,
                                  commit_sequence, flags, origin_service_id, origin_commit_sequence, origin_stream_version)
      VALUES (@id, @sid, @sid, 'Order', @v, @type, NULL, NOW(), nextval('wh_commit_seq'), 0, @origin, NULL, NULL);
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      VALUES (@id, '{}'::jsonb, jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('ca', @composite::text))));
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("v", version);
    cmd.Parameters.AddWithValue("type", EVENT_TYPE);
    cmd.Parameters.AddWithValue("origin", _origin);
    cmd.Parameters.AddWithValue(nameof(composite), composite);
    await cmd.ExecuteNonQueryAsync();
  }

  [Test]
  public async Task Declare_AfterADryRun_RewalksAndDeclaresARewindAtTheEarliestOutOfPlaceEventAsync() {
    await using var conn = await _openAsync();
    var (outOfOrder, firstApplied) = await _seedArrivedOutOfOrderAsync(conn, ORDERS);
    var inOrder = await _seedArrivedInOrderAsync(conn, ORDERS);
    await using var dryRun = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.DryRun });
    await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(dryRun, CancellationToken.None);
    await using var meterServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var measured = new List<(string Name, long Value)>();
    using var listener = _listen(measured, meterServices.GetRequiredService<IMeterFactory>());
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterServices.GetRequiredService<IMeterFactory>()));
    await using var declare = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Declare }, metrics);

    var result = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(declare, CancellationToken.None);

    listener.RecordObservableInstruments();
    await Assert.That(measured.Where(m => m.Name == DECLARED_METRIC).Sum(m => m.Value)).IsEqualTo(1L);

    await Assert.That((result.Walked, result.OutOfOrder, result.Declared, result.Status)).IsEqualTo((2, 1, 1, "completed"))
      .Because("a new mode walks the cursors again from the start");
    var (status, trigger) = await _cursorAsync(conn, outOfOrder, ORDERS);
    await Assert.That(status & REWIND_REQUIRED).IsEqualTo(REWIND_REQUIRED);
    await Assert.That(trigger).IsEqualTo(firstApplied)
      .Because("the rewind starts at the first event applied in a place the replay gives another");
    await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM wh_perspective_events WHERE stream_id = '{outOfOrder}' AND processed_at IS NULL"))
      .IsEqualTo(1L).Because("the declaration queues its trigger, as every declared rewind does");
    await Assert.That((await _cursorAsync(conn, inOrder, ORDERS)).Status & REWIND_REQUIRED).IsEqualTo(0);
  }

  /// <summary>
  /// The owner's ruling: the pass repairs on first deploy in every environment with no configuration. The default mode
  /// declares, and the per-pass cap bounds the load; DryRun is the opt-in that only counts.
  /// </summary>
  [Test]
  public async Task TheDefault_IsDeclare_AndAnUnconfiguredHostDeclaresTheRewindsAsync() {
    await Assert.That(new ReplayOrderCatchUpOptions().Mode).IsEqualTo(ReplayOrderCatchUpMode.Declare);
    await Assert.That(new PerspectiveWorkerOptions().ReplayOrderCatchUp.Mode).IsEqualTo(ReplayOrderCatchUpMode.Declare);
    await using var conn = await _openAsync();
    var (outOfOrder, firstApplied) = await _seedArrivedOutOfOrderAsync(conn, ORDERS);
    // No options registered at all: what a host that configures nothing runs.
    await using var unconfigured = new ServiceCollection().AddSingleton(_database("public")).BuildServiceProvider();

    var result = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(unconfigured, CancellationToken.None);

    await Assert.That((result.OutOfOrder, result.Declared)).IsEqualTo((1, 1))
      .Because("an unconfigured host repairs what it finds, within the per-pass cap");
    var (status, trigger) = await _cursorAsync(conn, outOfOrder, ORDERS);
    await Assert.That((status & REWIND_REQUIRED, trigger)).IsEqualTo((REWIND_REQUIRED, (Guid?)firstApplied));
  }

  [Test]
  public async Task Declare_StopsAtTheRewindCap_AndTheNextPassResumesAtTheCursorItStoppedAtAsync() {
    await using var conn = await _openAsync();
    var streams = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      streams.Add((await _seedArrivedOutOfOrderAsync(conn, ORDERS)).Stream);
    }
    await using var services = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Declare, MaxRewindsPerPass = 2 });

    var first = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(services, CancellationToken.None);
    var second = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(services, CancellationToken.None);

    await Assert.That((first.Walked, first.Declared, first.Remaining, first.Status)).IsEqualTo((2, 2, 1L, "rewind-cap"));
    await Assert.That((second.Walked, second.Declared, second.Remaining, second.Status)).IsEqualTo((1, 1, 0L, "completed"))
      .Because("the next pass resumes at the cursor the cap stopped at, and declares it");
    foreach (var stream in streams) {
      await Assert.That((await _cursorAsync(conn, stream, ORDERS)).Status & REWIND_REQUIRED).IsEqualTo(REWIND_REQUIRED);
    }

    await using var noRoom = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Declare, MaxRewindsPerPass = 0 });
    await _execAsync(conn, "DELETE FROM wh_replay_order_catch_up");
    var waits = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(noRoom, CancellationToken.None);
    await Assert.That((waits.Walked, waits.Declared, waits.Status)).IsEqualTo((0, 0, "rewind-cap"))
      .Because("a cap of zero declares nothing, and the walk waits at its first out-of-order cursor");
  }

  [Test]
  public async Task TheWalk_SkipsTheCollectiveSink_ACursorWithCompleteMarks_AndReadsNothingForOneWithoutAPositionAsync() {
    await using var conn = await _openAsync();
    await _seedArrivedOutOfOrderAsync(conn, COLLECTIVE);
    var marked = await _seedArrivedOutOfOrderAsync(conn, ORDERS);
    await _execAsync(conn, $"UPDATE wh_perspective_cursors SET marks_complete = true WHERE stream_id = '{marked.Stream}'");
    var unplaced = await _seedArrivedOutOfOrderAsync(conn, INVOICES);
    await _execAsync(conn, $"UPDATE wh_perspective_cursors SET last_event_id = NULL WHERE stream_id = '{unplaced.Stream}'");
    await using var services = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Declare });

    var result = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(services, CancellationToken.None);

    await Assert.That((result.Walked, result.OutOfOrder, result.Declared)).IsEqualTo((1, 0, 0))
      .Because("the sink rewinds by its own path, complete marks mean the history was checked under the current rule, and a "
        + "cursor with no last event has no position to read up to");
  }

  [Test]
  public async Task TheOrder_IsReadFromThePerspectivesOwnTypes_AtOrBelowTheCursorAsync() {
    await using var conn = await _openAsync();
    // Out of order only among a type the perspective does not read.
    var otherType = (Guid)TrackedGuid.New();
    var a = await _seedEventAsync(conn, otherType, 1, OTHER_TYPE, 2);
    await _seedEventAsync(conn, otherType, 2, OTHER_TYPE, 1);
    var c = await _seedEventAsync(conn, otherType, 3, EVENT_TYPE, 3);
    await _seedCursorAsync(conn, otherType, ORDERS, c);
    _ = a;
    // Out of order only above the cursor.
    var above = (Guid)TrackedGuid.New();
    var first = await _seedEventAsync(conn, above, 1, EVENT_TYPE, 1);
    await _seedEventAsync(conn, above, 2, EVENT_TYPE, 3);
    await _seedEventAsync(conn, above, 3, EVENT_TYPE, 2);
    await _seedCursorAsync(conn, above, ORDERS, first);
    // Local events, with no origin and no position, keep the places the stream gave them.
    var local = (Guid)TrackedGuid.New();
    await _seedEventAsync(conn, local, 1, EVENT_TYPE, null);
    var lastLocal = await _seedEventAsync(conn, local, 2, EVENT_TYPE, null);
    await _seedCursorAsync(conn, local, ORDERS, lastLocal);
    await using var services = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Declare });

    var result = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(services, CancellationToken.None);

    await Assert.That((result.Walked, result.OutOfOrder)).IsEqualTo((3, 0))
      .Because("only the events the perspective applied count: its own types, at or below its cursor");
  }

  [Test]
  public async Task APass_StopsAtItsBatchBudget_AndIsSkipped_WhenTurnedOffAsync() {
    await using var conn = await _openAsync();
    for (var i = 0; i < 3; i++) {
      await _seedArrivedInOrderAsync(conn, ORDERS);
    }
    // No schema named: the step reaches the tables through the connection's search path.
    await using var services = _services(new ReplayOrderCatchUpOptions { BatchCursors = 1, MaxBatchesPerPass = 2 }, schema: null);
    await using var off = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Off });

    var budget = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(services, CancellationToken.None);
    var turnedOff = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(off, CancellationToken.None);

    await Assert.That((budget.Batches, budget.Walked, budget.Remaining, budget.Status)).IsEqualTo((2, 2, 1L, "budget"));
    await Assert.That(turnedOff.Status).IsEqualTo("skipped (turned off)");
  }

  [Test]
  public async Task FromServices_AndItsArguments_AreCheckedAsync() {
    await using var withLogging = new ServiceCollection().AddLogging().BuildServiceProvider();
    await Assert.That(ReplayOrderCatchUpStep.FromServices(withLogging)).IsNotNull();
    await Assert.That(ReplayOrderCatchUpStep.FromServices(new ServiceCollection().BuildServiceProvider()).Name)
      .IsEqualTo("replay-order-catch-up");
    await Assert.That(() => ReplayOrderCatchUpStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new ReplayOrderCatchUpStep(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await new ReplayOrderCatchUpStep(NullLogger.Instance).RunAsync(null!)).Throws<ArgumentNullException>();
    // Off by configuration: the run reaches nothing else.
    await using var off = _services(new ReplayOrderCatchUpOptions { Mode = ReplayOrderCatchUpMode.Off });
    await new ReplayOrderCatchUpStep(NullLogger.Instance).RunAsync(off, CancellationToken.None);
    // No options at all: the default mode, over a store with no cursors.
    await using var defaults = new ServiceCollection().AddSingleton(_database("public")).BuildServiceProvider();
    var unconfigured = await new ReplayOrderCatchUpStep(NullLogger.Instance).CatchUpAsync(defaults, CancellationToken.None);
    await Assert.That(unconfigured.Status).IsEqualTo("completed");
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheStepAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var steps = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<ReplayOrderCatchUpStep>().ToList();

    await Assert.That(steps.Count).IsEqualTo(1);
  }

  // ===== Helpers =====

  private sealed class ListLogger : ILogger {
    public List<string> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
      Entries.Add(formatter(state, exception));
  }

  private PostgresArchiveConnection _database(string? schema) => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, schema);

  private ServiceProvider _services(ReplayOrderCatchUpOptions catchUp, PerspectiveMetrics? metrics = null, string? schema = "public") {
    var services = new ServiceCollection()
      .AddSingleton(_database(schema))
      .AddSingleton(Options.Create(new PerspectiveWorkerOptions { ReplayOrderCatchUp = catchUp }));
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    return services.BuildServiceProvider();
  }

  private static MeterListener _listen(List<(string Name, long Value)> measured, IMeterFactory factory) {
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        // Only this test's meters: a meter a factory creates is scoped to it.
        if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name is OUT_OF_ORDER_METRIC or DECLARED_METRIC or REMAINING_METRIC) {
          l.EnableMeasurementEvents(instrument);
        }
      }
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => {
      lock (measured) {
        measured.Add((instrument.Name, value));
      }
    });
    listener.Start();
    return listener;
  }

  /// <summary>Opens a connection, with both perspectives reading the event type (a perspective reads only the types its
  /// association rows name).</summary>
  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _associateAsync(conn, ORDERS, EVENT_TYPE);
    await _associateAsync(conn, INVOICES, EVENT_TYPE);
    return conn;
  }

  /// <summary>
  /// A stream whose origin committed its version-2 event first: the origin positions are 2 then 1, so the replay folds
  /// version 2 before version 1. The cursor applied both, in stream order. Returns the stream and the first event applied.
  /// </summary>
  private static async Task<(Guid Stream, Guid FirstApplied)> _seedArrivedOutOfOrderAsync(NpgsqlConnection conn, string perspective) {
    var stream = (Guid)TrackedGuid.New();
    var first = await _seedEventAsync(conn, stream, 1, EVENT_TYPE, 2);
    var second = await _seedEventAsync(conn, stream, 2, EVENT_TYPE, 1);
    await _seedCursorAsync(conn, stream, perspective, second);
    return (stream, first);
  }

  private static async Task<Guid> _seedArrivedInOrderAsync(NpgsqlConnection conn, string perspective) {
    var stream = (Guid)TrackedGuid.New();
    await _seedEventAsync(conn, stream, 1, EVENT_TYPE, 1);
    var second = await _seedEventAsync(conn, stream, 2, EVENT_TYPE, 2);
    await _seedCursorAsync(conn, stream, perspective, second);
    return stream;
  }

  private static async Task<Guid> _seedEventAsync(NpgsqlConnection conn, Guid streamId, int version, string type, long? originSequence) {
    var id = (Guid)TrackedGuid.New();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at,
                                  commit_sequence, flags, origin_service_id, origin_commit_sequence)
      VALUES (@id, @sid, @sid, 'Order', @v, @type, NULL, NOW(), nextval('wh_commit_seq'), 0, @origin, @seq);
      INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@id, '{}'::jsonb, '{}'::jsonb);
      """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("v", version);
    cmd.Parameters.AddWithValue(nameof(type), type);
    cmd.Parameters.AddWithValue("origin", originSequence is null ? DBNull.Value : (object)_origin);
    cmd.Parameters.AddWithValue("seq", (object?)originSequence ?? DBNull.Value);
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task _seedReceivedAsync(NpgsqlConnection conn, Guid streamId, int version, Guid id, long originVersion) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at,
                                  commit_sequence, flags, origin_service_id, origin_commit_sequence, origin_stream_version)
      VALUES (@id, @sid, @sid, 'Order', @v, @type, NULL, NOW(), nextval('wh_commit_seq'), 0, @origin, NULL, @over);
      INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@id, '{}'::jsonb, '{}'::jsonb);
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("v", version);
    cmd.Parameters.AddWithValue("type", EVENT_TYPE);
    cmd.Parameters.AddWithValue("origin", _origin);
    cmd.Parameters.AddWithValue("over", originVersion);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _seedCursorAsync(NpgsqlConnection conn, Guid streamId, string perspective, Guid last) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status)
      VALUES (@sid, @p, @last, 2)
      """;
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("p", perspective);
    cmd.Parameters.AddWithValue(nameof(last), last);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _associateAsync(NpgsqlConnection conn, string perspective, string type) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), @type, 'perspective', @p, 'probe-service', @type, NOW(), NOW())
      ON CONFLICT DO NOTHING
      """;
    cmd.Parameters.AddWithValue(nameof(type), type);
    cmd.Parameters.AddWithValue("p", perspective);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<(int Status, Guid? Trigger)> _cursorAsync(NpgsqlConnection conn, Guid streamId, string perspective) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT status, rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @sid AND perspective_name = @p";
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("p", perspective);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }
}
