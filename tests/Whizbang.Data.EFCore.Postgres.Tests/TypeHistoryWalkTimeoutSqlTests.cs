// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Configuration;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3377: a batch of a history walk that times out is retried with fewer events, so one batch the database cannot finish
/// in time never stops the walk. It used to roll back and fail the cycle, and the next cycle asked for the same batch, so
/// that type and every type after it stayed where they were. A trigger on the event store stands in for the database's
/// clock: it cancels a stamp of more events than the test allows, with the error a statement timeout raises, and says how
/// long a stamp took by a notice that moves the test's clock.
/// </summary>
/// <docs>fundamentals/events/superseding-events#history-stored-before-the-declaration</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/TypeHistoryWalker.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class TypeHistoryWalkTimeoutSqlTests : EFCoreTestBase {
  private const string CANCELED = "57014";
  private const string OUT_OF_TIME = "batch ran out of time";
  private static readonly string _pinged = TypeNameFormatter.Format(typeof(EphemeralHistoryProbePinged));
  private static readonly string _opened = TypeNameFormatter.Format(typeof(EphemeralHistoryProbeOpened));

  [Test]
  public async Task ABatchThatTimesOut_IsRetriedSmaller_AndTheWalkFinishesAsync() {
    await using var conn = await _openAsync();
    var streams = await _appendAsync(conn, _pinged, 8);
    var durable = await _appendAsync(conn, "Contracts.Durable, Contracts", 1);
    await _cancelStampsAsync(conn, "SELECT count(*) > 2 FROM stamped");
    var logger = new ListLogger();

    var result = await _step(logger, 8, 20).ReclassifyAsync(_services(), CancellationToken.None);

    await Assert.That(result.EventsReclassified).IsEqualTo(8L).Because("batches of two fit, so the walk gets past the batch that did not");
    await Assert.That(result.EventsScanned).IsEqualTo(8L).Because("a batch that timed out rolled back, and its events are read once more, not counted twice");
    await Assert.That(result.TypesFinished).IsEqualTo(2).Because("the type after it, which has no events, had its turn too");
    await Assert.That(await _sourcedAsync(conn, _pinged)).IsEqualTo(0L);
    await StoredDigestInvariant.AssertAgreeAsync(conn, [.. streams, .. durable]);
    await Assert.That(logger.Entries.Count(e => e.Contains("8 events", StringComparison.Ordinal) && e.Contains(OUT_OF_TIME, StringComparison.Ordinal))).IsEqualTo(1)
      .Because("a timed-out batch is said, with what comes next");
  }

  [Test]
  public async Task ASlowBatch_IsFollowedByAHalfOne_AndACheapOneByADoubledOneAsync() {
    await using var conn = await _openAsync();
    _ = await _appendAsync(conn, _pinged, 20);
    // Half the 30 second command timeout is the most a batch should take.
    await _tellStampsTimeAsync(conn, "CASE WHEN count(*) > 4 THEN 20 ELSE 2 END");

    var result = await _step(new ListLogger(), 8, 3).ReclassifyAsync(_services(new FakeTimeProvider()), CancellationToken.None);

    await Assert.That(result.EventsScanned).IsEqualTo(20L);
    await Assert.That(await _sizesAsync(conn)).IsEqualTo("8, 4, 8").Because("8 took too long, so 4, which was cheap, so 8 again");
  }

  [Test]
  public async Task WithNoCommandTimeout_NoBatchIsTooSlowAsync() {
    await using var conn = await _openAsync();
    _ = await _appendAsync(conn, _pinged, 16);
    await _tellStampsTimeAsync(conn, "max(3600)");

    var result = await _step(new ListLogger(), 8, 2).ReclassifyAsync(_services(new FakeTimeProvider(), ";Command Timeout=0"), CancellationToken.None);

    await Assert.That(result.EventsScanned).IsEqualTo(16L);
    await Assert.That(await _sizesAsync(conn)).IsEqualTo("8, 8").Because("a batch that has no time limit is never near it");
  }

  [Test]
  public async Task TheRetry_IsSmallerThanTheEventsRead_NotJustThanTheSizeAskedForAsync() {
    await using var conn = await _openAsync();
    _ = await _appendAsync(conn, _pinged, 3);
    await _cancelStampsAsync(conn, "SELECT count(*) > 2 FROM stamped");

    var result = await _step(new ListLogger(), 5000, 3).ReclassifyAsync(_services(), CancellationToken.None);

    await Assert.That(result.EventsReclassified).IsEqualTo(3L)
      .Because("the type's three events timed out together, and asking for 2,500 would read the same three again");
    await Assert.That(result.Batches).IsEqualTo(3).Because("one that timed out, one of two events and one of the last");
  }

  [Test]
  public async Task ACycleWhoseLastBatchTimedOut_SaysSo_AndSpentItAsync() {
    await using var conn = await _openAsync();
    _ = await _appendAsync(conn, _pinged, 4);
    await _cancelStampsAsync(conn, "SELECT count(*) > 2 FROM stamped");

    var result = await _step(new ListLogger(), 4, 1).ReclassifyAsync(_services(), CancellationToken.None);

    await Assert.That(result.Batches).IsEqualTo(1).Because("a batch that timed out cost the cycle one of its batches");
    await Assert.That(result.EventsScanned).IsEqualTo(0L);
    await Assert.That(result.Status).StartsWith("held");
    await Assert.That(await _sourcedAsync(conn, _pinged)).IsEqualTo(4L);
  }

  [Test]
  public async Task AnEventThatTimesOutAlone_FailsTheCycle_AfterTheOtherTypesWereWalkedAsync() {
    await using var conn = await _openAsync();
    _ = await _appendAsync(conn, _pinged, 2);
    _ = await _appendAsync(conn, _opened, 2);
    await _cancelStampsAsync(conn, $"SELECT EXISTS (SELECT 1 FROM stamped s WHERE s.event_type = '{_pinged}')");

    var failure = await Assert.That(async () =>
      await _step(new ListLogger(), 2, 10).ReclassifyAsync(_services(), CancellationToken.None)).Throws<PostgresException>();

    await Assert.That(failure!.SqlState).IsEqualTo(CANCELED).Because("nothing smaller is left to try, and the maintenance cycle reports the failure");
    await Assert.That(await _sourcedAsync(conn, _pinged)).IsEqualTo(2L);
    await Assert.That(await _sourcedAsync(conn, _opened)).IsEqualTo(0L).Because("the type after it does not wait for it");
  }

  [Test]
  public async Task SeveralTypesThatTimeOutAlone_FailTheCycleWithTheFirstAsync() {
    await using var conn = await _openAsync();
    _ = await _appendAsync(conn, _pinged, 1);
    _ = await _appendAsync(conn, _opened, 1);
    await _cancelStampsAsync(conn, "SELECT TRUE");
    var logger = new ListLogger();

    await Assert.That(async () =>
      await _step(logger, 2, 10).ReclassifyAsync(_services(), CancellationToken.None)).Throws<PostgresException>();

    await Assert.That(logger.Entries.Count(e => e.Contains(OUT_OF_TIME, StringComparison.Ordinal))).IsEqualTo(2)
      .Because("each type's failure is logged, whichever one the cycle fails with");
  }

  [Test]
  public async Task AFailureThatIsNoTimeout_IsNotRetriedAsync() {
    await using var conn = await _openAsync();
    _ = await _appendAsync(conn, _pinged, 4);
    await _cancelStampsAsync(conn, "SELECT count(*) > 2 FROM stamped", "23514");
    var logger = new ListLogger();

    var failure = await Assert.That(async () =>
      await _step(logger, 4, 10).ReclassifyAsync(_services(), CancellationToken.None)).Throws<PostgresException>();

    await Assert.That(failure!.SqlState).IsEqualTo("23514").Because("fewer events do not answer a defect");
    await Assert.That(logger.Entries.Count(e => e.Contains(OUT_OF_TIME, StringComparison.Ordinal))).IsEqualTo(0);
    await Assert.That(await _sourcedAsync(conn, _pinged)).IsEqualTo(4L);
  }

  // ===== Helpers =====

  private static EphemeralHistoryReclassifyStep _step(ILogger logger, int scanSize, int maxBatches) => new(logger, scanSize, maxBatches);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>Events of a type stored while it was Sourced, each in a stream of its own, numbered in order.</summary>
  private static async Task<Guid[]> _appendAsync(NpgsqlConnection conn, string type, int count) {
    var streams = new Guid[count];
    for (var i = 0; i < count; i++) {
      streams[i] = TrackedGuid.New();
      await _executeAsync(conn, "SELECT wh_append_event(@id, @s, @s, 'Probe', @t, '{}'::jsonb, '{}'::jsonb, NULL, NOW(), 0)",
        ("id", (Guid)TrackedGuid.New()), ("s", streams[i]), ("t", type));
      await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    }
    return streams;
  }

  /// <summary>Fails every stamp <paramref name="condition"/> (a query over <c>stamped</c>, its rows) is true of.</summary>
  private static Task _cancelStampsAsync(NpgsqlConnection conn, string condition, string sqlState = CANCELED) =>
    _onStampAsync(conn, $"IF ({condition}) THEN RAISE EXCEPTION 'canceling statement due to statement timeout' USING ERRCODE = '{sqlState}'; END IF;");

  /// <summary>Says how many seconds each stamp took (an aggregate over its rows), and keeps how many it stamped.</summary>
  private static async Task _tellStampsTimeAsync(NpgsqlConnection conn, string seconds) {
    await _executeAsync(conn, "CREATE TABLE stamp_sizes (n BIGSERIAL, size BIGINT)");
    await _onStampAsync(conn, $"""
      IF EXISTS (SELECT 1 FROM stamped) THEN
        INSERT INTO stamp_sizes (size) SELECT count(*) FROM stamped;
        RAISE NOTICE 'took %', (SELECT {seconds} FROM stamped);
      END IF;
      """);
  }

  private static Task _onStampAsync(NpgsqlConnection conn, string body) =>
    _executeAsync(conn, $"""
      CREATE FUNCTION on_stamp() RETURNS TRIGGER LANGUAGE plpgsql AS $$ BEGIN {body} RETURN NULL; END $$;
      CREATE TRIGGER on_stamp AFTER UPDATE ON wh_event_store REFERENCING NEW TABLE AS stamped
        FOR EACH STATEMENT EXECUTE FUNCTION on_stamp();
      """);

  private static async Task<string> _sizesAsync(NpgsqlConnection conn) {
    await using var cmd = new NpgsqlCommand("SELECT size FROM stamp_sizes ORDER BY n", conn);
    await using var reader = await cmd.ExecuteReaderAsync();
    var sizes = new List<long>();
    while (await reader.ReadAsync()) {
      sizes.Add(reader.GetInt64(0));
    }
    return string.Join(", ", sizes);
  }

  private static async Task<long> _sourcedAsync(NpgsqlConnection conn, string type) {
    await using var cmd = new NpgsqlCommand("SELECT count(*) FROM wh_event_store WHERE event_type = @t AND flags & 8 = 0", conn);
    cmd.Parameters.AddWithValue("t", type);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The step's services. With a clock, each stamp's notice moves it by the seconds the stamp took.</summary>
  private ServiceProvider _services(FakeTimeProvider? clock = null, string connectionSettings = "") {
    var services = new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString + connectionSettings);
        connection.Notice += (_, e) => {
          if (e.Notice.MessageText.StartsWith("took ", StringComparison.Ordinal)) {
            clock?.Advance(TimeSpan.FromSeconds(int.Parse(e.Notice.MessageText[5..], System.Globalization.CultureInfo.InvariantCulture)));
          }
        };
        await connection.OpenAsync(ct);
        return connection;
      }, "public"))
      .AddSingleton(Options.Create(new EphemeralOptions { ReconcileHistoricalOnStartup = true }))
      .AddSingleton<IMessageTypeCatalog>(new Catalog());
    if (clock is not null) {
      services.AddSingleton<TimeProvider>(clock);
    }
    return services.BuildServiceProvider();
  }

  /// <summary>Two ephemeral types, walked in this order.</summary>
  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() =>
      [_entry(typeof(EphemeralHistoryProbePinged)), _entry(typeof(EphemeralHistoryProbeOpened))];

    private static MessageTypeCatalogEntry _entry(Type type) =>
      new(type, TypeNameFormatter.FormatClrTypeName(type), "event", null) { Ephemeral = new EphemeralInfo(default, default) };
  }

  private sealed class ListLogger : ILogger {
    public List<string> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add(formatter(state, exception));
  }
}
