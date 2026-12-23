// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Data.Postgres;
using Whizbang.Generators.Shared.Models;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// How a script is divided, for the cases that need no database to decide.
/// </summary>
/// <remarks>
/// Separate from the integration tests below because these are decisions about text. Standing up a
/// database to assert that a script with no marker yields itself would make the cheap half of this
/// type's behavior cost as much as the expensive half.
/// </remarks>
/// <docs>operations/infrastructure/migrations#statements-that-need-a-commit-between-them</docs>
[Category("Shard1")]
public class SchemaCommandBoundarySegmentTests {

  /// <summary>A script with no marker yields itself, so a caller applies both cases alike.</summary>
  [Test]
  public async Task AScriptWithNoMarkerIsOneSegmentAsync() {
    var segments = SchemaCommandBoundary.Segments("SELECT 1;");

    await Assert.That(segments.Length).IsEqualTo(1);
    await Assert.That(segments[0]).IsEqualTo("SELECT 1;");
  }

  /// <summary>Nothing to apply yields nothing, rather than one empty command.</summary>
  [Test]
  [Arguments("")]
  [Arguments("   \n  ")]
  public async Task AnEmptyScriptYieldsNoSegmentAsync(string sql) =>
    await Assert.That(SchemaCommandBoundary.Segments(sql).Length).IsEqualTo(0);

  /// <summary>
  /// A marker is recognized whatever it is indented by, and contributes no segment of its own.
  /// </summary>
  /// <remarks>
  /// The generator writes the schema for a perspective entry indented, so a comparison that did not
  /// trim would match in the bulk script and silently not match in the per-perspective one, which is
  /// the path that actually runs.
  /// </remarks>
  [Test]
  public async Task AnIndentedMarkerStillSeparatesAsync() {
    var segments = SchemaCommandBoundary.Segments(
      $"SELECT 1;\n      {SchemaCommandBoundary.MARKER}   \nSELECT 2;\nSELECT 3;");

    await Assert.That(segments.Length).IsEqualTo(2);
    await Assert.That(segments[0].Trim()).IsEqualTo("SELECT 1;");
    await Assert.That(segments[1]).Contains("SELECT 3;", StringComparison.Ordinal);
    await Assert.That(segments[1]).DoesNotContain("@whizbang", StringComparison.Ordinal);
  }

  /// <summary>
  /// A marker with nothing after it yields no trailing empty segment.
  /// </summary>
  /// <remarks>
  /// An empty command is not merely wasteful: it is a round trip that opens a connection to send
  /// nothing, and Npgsql rejects it.
  /// </remarks>
  [Test]
  public async Task ATrailingMarkerAddsNoSegmentAsync() =>
    await Assert.That(
      SchemaCommandBoundary.Segments($"SELECT 1;\n{SchemaCommandBoundary.MARKER}\n").Length)
      .IsEqualTo(1);

  /// <summary>Several markers divide into several pieces.</summary>
  [Test]
  public async Task SeveralMarkersDivideIntoSeveralPiecesAsync() {
    const string m = SchemaCommandBoundary.MARKER;

    await Assert.That(
      SchemaCommandBoundary.Segments($"SELECT 1;\n{m}\nSELECT 2;\n{m}\nSELECT 3;").Length)
      .IsEqualTo(3);
  }

  /// <summary>A missing script is a caller error rather than a script with nothing in it.</summary>
  [Test]
  public async Task ANullScriptIsRefusedAsync() =>
    await Assert.That(() => SchemaCommandBoundary.Segments(null!))
      .Throws<ArgumentNullException>();

  /// <summary>
  /// Applying without somewhere to apply it is a caller error, said at the call rather than as a
  /// connection failure later.
  /// </summary>
  [Test]
  [Arguments("")]
  [Arguments("   ")]
  public async Task ApplyingWithNoConnectionStringIsRefusedAsync(string connectionString) =>
    await Assert.That(async () =>
        await SchemaCommandBoundary.ApplyAsync(connectionString, "SELECT 1;", 30))
      .Throws<ArgumentException>();

  /// <summary>A missing script is refused by the apply as well.</summary>
  [Test]
  public async Task ApplyingANullScriptIsRefusedAsync() =>
    await Assert.That(async () =>
        await SchemaCommandBoundary.ApplyAsync("Host=nowhere", null!, 30))
      .Throws<ArgumentNullException>();
}

/// <summary>
/// That a rewrite of a stored value and an index built over the result are applied with a commit
/// between them, and what goes wrong when they are not.
/// </summary>
/// <remarks>
/// <para>
/// A perspective holding a date written by an earlier release carries a rendering where the mapping
/// now writes a number, so its schema pass rewrites the column and then indexes it. Both statements
/// are correct and the generator emits them in that order. Applied in one transaction they still
/// fail, because an index over an expression is built by evaluating that expression on every heap
/// tuple that is not yet dead, and the row version an uncommitted rewrite superseded is still live.
/// </para>
/// <para>
/// That failure is self-perpetuating rather than merely noisy, which is why it is pinned here: the
/// rollback undoes the rewrite as well as the index, so every later attempt starts from the state
/// that failed and fails identically. The first test is the characterization that justifies the
/// boundary existing; the second is the behavior that has to hold.
/// </para>
/// <para>
/// Both build their SQL from the generator's own emitters rather than retyping it, so a change to
/// either the rewrite or the index expression cannot pass by being mirrored wrongly here.
/// </para>
/// <para>
/// On the cleanup-horizon server, not the shared container. The wait between pieces is for every writing transaction
/// older than the piece in any database of the server, so on the shared container it waits on every other test, and a
/// test of the wait would depend on what they are doing. See <see cref="CleanupHorizonServer"/>.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/migrations#statements-that-need-a-commit-between-them</docs>
[Category("Integration")]
[Category("Shard1")]
public class SchemaCommandBoundaryTests {
  private const string TABLE = "wh_per_boundary";
  private const string INDEX = "idx_boundary_occurredat_json";
  private const string OLD_RENDERING = "2026-04-21T22:38:17.357886+00:00";
  private const int SEEDED_ROWS = 200;

  /// <summary>
  /// A rewrite of the one property: the statement whose committed effect the index needs to see.
  /// </summary>
  /// <remarks>
  /// Written out rather than taken from the runtime rewrite, because the thing under test is the
  /// boundary between a rewrite and an index, not the rewrite itself.
  /// </remarks>
  private const string REWRITE = $"""
    UPDATE {TABLE}
    SET data = data || jsonb_build_object('OccurredAt',
          (EXTRACT(EPOCH FROM (data ->> 'OccurredAt')::timestamptz) * 1000000)::bigint)
    WHERE jsonb_typeof(data -> 'OccurredAt') = 'string';
    """;

  /// <summary>The declaration that puts an index over the rewritten key.</summary>
  private static readonly JsonIndexInfo _index =
    new("OccurredAt", "OccurredAt", JsonIndexCast.Int8, true, false, false);

  private string _server = null!;
  private string _databaseName = null!;
  private string _connectionString = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    // Through the factory rather than a CREATE DATABASE of its own: this fixture lost that race
    // against its siblings and reported it as this test failing in 130ms, before an assertion had
    // run. See PerTestDatabaseFactory.
    _server = await CleanupHorizonServer.ConnectionStringAsync(CancellationToken.None);
    var database = await PerTestDatabaseFactory.CreateOnServerAsync(_server, "boundary");
    _databaseName = database.Name;
    _connectionString = database.ConnectionString;

    await using (var db = new NpgsqlConnection(_connectionString)) {
      await db.OpenAsync();
      await CleanupHorizonServer.RefuseAnyOtherServerAsync(db, CancellationToken.None);
    }

    // fillfactor leaves no free space in a page, so a rewrite cannot place the new row version
    // beside the old one. That matters: an update that fits in its own page is done in place, the
    // superseded version never becomes separately visible, and an index built in the same
    // transaction then sees only the rewritten value. A perspective row carries a whole document
    // and pages fill, so in-place is the case that does not occur in practice, and a test seeded
    // with one narrow row would pass while the real table failed.
    await _executeAsync($"""
      CREATE TABLE {TABLE} (
        id uuid PRIMARY KEY,
        data jsonb NOT NULL
      ) WITH (fillfactor = 100);
      """);

    // Rows in the shape an earlier release left behind, which is what both the rewrite and the
    // index have to cope with. Padded to a realistic document size so several fill a page.
    await _executeAsync($"""
      INSERT INTO {TABLE} (id, data)
      SELECT gen_random_uuid(),
             jsonb_build_object('OccurredAt', '{OLD_RENDERING}', 'Padding', repeat('x', 1000))
      FROM generate_series(1, {SEEDED_ROWS});
      """);
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_databaseName is not null) {
      await PerTestDatabaseFactory.DropFromServerAsync(_server, _databaseName);
    }
  }

  /// <summary>
  /// The script the generator emits for a perspective whose date is indexed: the rewrite, the
  /// boundary, then the index over the result.
  /// </summary>
  private static string _perspectiveSchema() {
    var script = new System.Text.StringBuilder();

    script.AppendLine(REWRITE);

    script.AppendLine(SchemaCommandBoundary.MARKER);

    foreach (var statement in JsonIndexSql.CreateStatements(_index, TABLE, "boundary")) {
      script.AppendLine(statement);
    }

    return script.ToString();
  }

  private async Task _executeAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<string> _scalarAsync(string sql) {
    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    var value = await command.ExecuteScalarAsync();
    return value?.ToString() ?? "<null>";
  }

  /// <summary>The one stored type across every row, or the count of distinct types if they differ.</summary>
  private async Task<string> _storedTypeAsync() =>
    await _scalarAsync(
      $"SELECT string_agg(DISTINCT jsonb_typeof(data -> 'OccurredAt'), ',') FROM {TABLE}");

  private async Task<string> _indexCountAsync() =>
    await _scalarAsync($"SELECT count(*) FROM pg_indexes WHERE indexname = '{INDEX}'");

  /// <summary>
  /// Applied in one transaction, the index refuses to build and the rewrite is undone with it.
  /// </summary>
  /// <remarks>
  /// The characterization the boundary exists for. Both halves are asserted, because the undone
  /// rewrite is what makes the failure permanent: an attempt that left the rewrite behind would
  /// succeed on the next start, and this one cannot.
  /// </remarks>
  [Test]
  public async Task OneTransactionCannotBuildAnIndexOverAValueItJustRewroteAsync() {
    var script = _perspectiveSchema();

    await using var db = new NpgsqlConnection(_connectionString);
    await db.OpenAsync();
    await using var transaction = await db.BeginTransactionAsync();

    var failure = await Assert.ThrowsAsync<PostgresException>(async () => {
      foreach (var segment in SchemaCommandBoundary.Segments(script)) {
        await using var command = new NpgsqlCommand(segment, db, transaction);
        await command.ExecuteNonQueryAsync();
      }
    });

    // ThrowsAsync fails the test when nothing is thrown, so there is an exception to read here.
    // 22P02 is invalid_text_representation: the cast in the index expression met the rendering the
    // rewrite had already replaced, on the row version the rewrite superseded.
    await Assert.That(failure!.SqlState).IsEqualTo("22P02");
    await Assert.That(failure.MessageText).Contains(OLD_RENDERING);

    await transaction.RollbackAsync();

    await Assert.That(await _storedTypeAsync()).IsEqualTo("string");
    await Assert.That(await _indexCountAsync()).IsEqualTo("0");
  }

  /// <summary>
  /// Applied through the boundary, the rewrite commits and the index is built over its result.
  /// </summary>
  [Test]
  public async Task ApplyingAcrossTheBoundaryRewritesAndThenIndexesAsync() {
    await SchemaCommandBoundary.ApplyAsync(_connectionString, _perspectiveSchema(), 600);

    await Assert.That(await _storedTypeAsync()).IsEqualTo("number");
    await Assert.That(await _indexCountAsync()).IsEqualTo("1");
  }

  /// <summary>
  /// The same script without its boundary fails, so the marker is load-bearing rather than a note.
  /// </summary>
  /// <remarks>
  /// Without this the boundary could be dropped from the generator, every other test here would
  /// still pass, and the failure would come back on the next upgrade of a database that has rows.
  /// A whole script with no marker is one command, which PostgreSQL runs in one transaction, so it
  /// fails the same way an explicit transaction does.
  /// </remarks>
  [Test]
  public async Task WithoutTheBoundaryTheSameScriptStillFailsAsync() {
    var unseparated = _perspectiveSchema()
      .Replace(SchemaCommandBoundary.MARKER, string.Empty, StringComparison.Ordinal);

    var failure = await Assert.ThrowsAsync<PostgresException>(
      async () => await SchemaCommandBoundary.ApplyAsync(_connectionString, unseparated, 600));

    await Assert.That(failure!.SqlState).IsEqualTo("22P02");
    await Assert.That(await _storedTypeAsync()).IsEqualTo("string");
    await Assert.That(await _indexCountAsync()).IsEqualTo("0");
  }

  /// <summary>
  /// A second apply changes nothing, so the schema pass can run it on every start.
  /// </summary>
  [Test]
  public async Task ApplyingTwiceIsANoOpTheSecondTimeAsync() {
    var script = _perspectiveSchema();

    await SchemaCommandBoundary.ApplyAsync(_connectionString, script, 600);
    var afterFirst = await _scalarAsync(
      $"SELECT string_agg(DISTINCT data ->> 'OccurredAt', ',') FROM {TABLE}");

    await SchemaCommandBoundary.ApplyAsync(_connectionString, script, 600);

    await Assert.That(await _scalarAsync(
      $"SELECT string_agg(DISTINCT data ->> 'OccurredAt', ',') FROM {TABLE}")).IsEqualTo(afterFirst);
    await Assert.That(await _indexCountAsync()).IsEqualTo("1");
  }

  /// <summary>
  /// The longest a test waits for a line the apply logs almost at once. The wait is a signal, so
  /// the bound exists only to fail rather than hang when the line never comes.
  /// </summary>
  private static readonly TimeSpan _signalTimeout = TimeSpan.FromSeconds(30);

  private NpgsqlConnection _connect() => new(_connectionString);

  /// <summary>
  /// Opens a repeatable-read transaction and takes its snapshot, so the snapshot predates whatever
  /// the test applies next and stays in force until the test ends it.
  /// </summary>
  /// <remarks>
  /// A long report, a slow request on another instance, or an ANALYZE the server started on its own
  /// all look like this to the database: a snapshot that can still see the row versions a later
  /// rewrite superseded.
  /// </remarks>
  private async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> _holdOlderSnapshotAsync() {
    var holder = _connect();
    await holder.OpenAsync();
    var transaction = await holder.BeginTransactionAsync(IsolationLevel.RepeatableRead);
    await using var take = new NpgsqlCommand("SELECT 1", holder, transaction);
    await take.ExecuteScalarAsync();
    return (holder, transaction);
  }

  /// <summary>
  /// An index built after the rewrite has committed still meets the old rendering while a snapshot
  /// older than that commit is open.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The characterization the wait in <see cref="SchemaCommandBoundary.ApplyAsync(string, string, int, CancellationToken)"/>
  /// exists for. A commit is necessary and not sufficient: a plain <c>CREATE INDEX</c> indexes every
  /// row version that some open snapshot can still see, not only the live one, and the version the
  /// rewrite superseded is one of those for as long as a snapshot taken before the rewrite lives.
  /// </para>
  /// <para>
  /// A read-only snapshot only counts in the same database. A transaction that has written counts
  /// from any database of the server, which the test after the next one pins down.
  /// </para>
  /// </remarks>
  [Test]
  public async Task AnIndexBuiltWhileAnOlderSnapshotIsOpenStillMeetsTheOldRenderingAsync() {
    var (holder, snapshot) = await _holdOlderSnapshotAsync();
    await using var _ = holder;
    await using var __ = snapshot;

    await _executeAsync(REWRITE);

    var failure = await Assert.ThrowsAsync<PostgresException>(async () => {
      foreach (var statement in JsonIndexSql.CreateStatements(_index, TABLE, "boundary")) {
        await _executeAsync(statement);
      }
    });

    await Assert.That(failure!.SqlState).IsEqualTo("22P02");
    await Assert.That(failure.MessageText).Contains(OLD_RENDERING);
    await Assert.That(await _storedTypeAsync()).IsEqualTo("number")
      .Because("the rewrite committed; only the superseded row versions carry the old rendering");
  }

  /// <summary>
  /// Applied across the boundary while an older snapshot is open, the apply waits for that snapshot
  /// to end and then indexes.
  /// </summary>
  /// <remarks>
  /// The schema pass runs at startup, which is exactly when other instances and other work are
  /// connected to the same database, so this is the case an upgrade meets rather than a corner of
  /// one. The snapshot ends only once the apply has said it is waiting, so the test proves a wait
  /// happened rather than a lucky ordering; the logger signals that line and nothing polls for it.
  /// </remarks>
  [Test]
  public async Task ApplyingAcrossTheBoundaryWaitsForAnOlderSnapshotAndThenIndexesAsync() {
    var (holder, snapshot) = await _holdOlderSnapshotAsync();
    await using var _ = holder;
    await using var __ = snapshot;
    var log = new SignalingListLogger();

    var run = SchemaCommandBoundary.ApplyAsync(_connect, _perspectiveSchema(), 600, log);
    var waiting = log.WaitForAsync("older than");

    // Awaited when it finishes first, so a regression reports the apply's own failure, the 22P02 on
    // the superseded rendering, rather than a missing log line.
    if (await Task.WhenAny(run, waiting).WaitAsync(_signalTimeout) == run) {
      await run;
    }

    await Assert.That(run.IsCompleted).IsFalse()
      .Because("an index built while that snapshot is open meets the rendering the rewrite replaced");
    await Assert.That(log.Entries.Any(e => e.Level == LogLevel.Information
        && e.Message.Contains(holder.ProcessID.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
      .IsTrue()
      .Because("an operator watching a stalled startup needs to know which session it is waiting for");

    await snapshot.CommitAsync();
    await run;

    await Assert.That(await _storedTypeAsync()).IsEqualTo("number");
    await Assert.That(await _indexCountAsync()).IsEqualTo("1");
  }

  /// <summary>
  /// A transaction that has written, in another database of the same server, is waited for too.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Transaction ids are server-wide. While a writer older than the rewrite is still running
  /// anywhere on the server, every new snapshot reaches back past the rewrite, the index build's
  /// own included, and the build treats the replaced rows as still visible. Nothing else is
  /// connected to the database being migrated, and the index fails anyway.
  /// </para>
  /// <para>
  /// This is what made the boundary tests fail only on a busy machine: other suites sharing the
  /// server held write transactions open in their own databases. A wait that looked only at this
  /// database found nothing to wait for and built the index into the same failure.
  /// </para>
  /// </remarks>
  [Test]
  public async Task AWriterInAnotherDatabaseOfTheServerIsWaitedForAsync() {
    // On this test's server: a writer on any other server is not one the fence can see or needs to.
    var other = await PerTestDatabaseFactory.CreateOnServerAsync(_server, "boundaryother");
    try {
      await using var holder = new NpgsqlConnection(other.ConnectionString);
      await holder.OpenAsync();
      await using var writer = await holder.BeginTransactionAsync();
      await using (var assign = new NpgsqlCommand("SELECT pg_current_xact_id()", holder, writer)) {
        await assign.ExecuteScalarAsync();
      }

      var log = new SignalingListLogger();
      var run = SchemaCommandBoundary.ApplyAsync(_connect, _perspectiveSchema(), 600, log);
      var waiting = log.WaitForAsync("older than");

      // Awaited when it finishes first, so a regression reports the apply's own failure.
      if (await Task.WhenAny(run, waiting).WaitAsync(_signalTimeout) == run) {
        await run;
      }

      await Assert.That(run.IsCompleted).IsFalse();
      await Assert.That(log.Entries.Any(e => e.Message.Contains(
          holder.ProcessID.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
        .IsTrue();

      await writer.CommitAsync();
      await run;

      await Assert.That(await _indexCountAsync()).IsEqualTo("1");
    } finally {
      await PerTestDatabaseFactory.DropFromServerAsync(_server, other.Name);
    }
  }

  /// <summary>
  /// An older snapshot that outlasts the budget ends the apply with an error naming it, before the
  /// index is attempted, and the committed rewrite stays.
  /// </summary>
  /// <remarks>
  /// The budget is the command timeout, two seconds here, and the snapshot is never released, so
  /// the budget is the only way out and the outcome cannot depend on scheduling. The rewrite having
  /// stayed is what lets the next attempt succeed once the snapshot is gone.
  /// </remarks>
  [Test]
  public async Task AnOlderSnapshotThatOutlastsTheBudgetIsReportedByNameAsync() {
    var (holder, snapshot) = await _holdOlderSnapshotAsync();
    await using var _ = holder;
    await using var __ = snapshot;

    var failure = await Assert.ThrowsAsync<TimeoutException>(
      async () => await SchemaCommandBoundary.ApplyAsync(_connect, _perspectiveSchema(), 2, logger: null));

    await Assert.That(failure!.Message)
      .Contains(holder.ProcessID.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    await Assert.That(await _storedTypeAsync()).IsEqualTo("number");
    await Assert.That(await _indexCountAsync()).IsEqualTo("0");
  }

  /// <summary>
  /// A piece that wrote nothing gives the next piece nothing to wait for, whatever is open.
  /// </summary>
  /// <remarks>
  /// Only a write leaves superseded row versions behind, so waiting after a piece that wrote nothing
  /// would stall a startup behind unrelated long transactions for no benefit.
  /// </remarks>
  [Test]
  public async Task APieceThatWroteNothingWaitsForNoOneAsync() {
    var (holder, snapshot) = await _holdOlderSnapshotAsync();
    await using var _ = holder;
    await using var __ = snapshot;
    var log = new SignalingListLogger();

    await SchemaCommandBoundary.ApplyAsync(
      _connect, $"SELECT 1;\n{SchemaCommandBoundary.MARKER}\nSELECT 2;", 600, log);

    await Assert.That(log.Entries.Any(e => e.Message.Contains("older than", StringComparison.Ordinal)))
      .IsFalse();
  }

  /// <summary>
  /// A script carrying no boundary is applied whole, so nothing else changes shape.
  /// </summary>
  [Test]
  public async Task AScriptWithoutABoundaryIsAppliedWholeAsync() {
    await SchemaCommandBoundary.ApplyAsync(
      _connectionString, "CREATE TABLE wh_per_plain (id uuid PRIMARY KEY);", 600);

    await Assert.That(await _scalarAsync(
      "SELECT count(*) FROM pg_tables WHERE tablename = 'wh_per_plain'")).IsEqualTo("1");
  }
}
