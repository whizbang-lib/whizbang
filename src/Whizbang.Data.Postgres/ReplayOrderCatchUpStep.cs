// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

// Transitional (#2810): remove before 1.0, with ReplayOrderCatchUpOptions, ReplayOrderCatchUp and migration 917's objects.

/// <summary>What one replay-order catch-up pass did (#2810, transitional).</summary>
/// <param name="Batches">The batches it walked.</param>
/// <param name="Walked">Cursors it walked.</param>
/// <param name="OutOfOrder">Cursors it found applied out of replay order.</param>
/// <param name="Declared">Rewinds it declared (none in a dry run).</param>
/// <param name="Remaining">Cursors the walk has still to read after this pass.</param>
/// <param name="Status"><c>completed</c> (the walk read its last cursor in this pass), <c>caught-up</c> (it had completed
/// before), <c>budget</c> (the pass's batches were spent), <c>rewind-cap</c> (the pass declared its most rewinds) or
/// <c>skipped (...)</c>.</param>
/// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs</tests>
public readonly record struct ReplayOrderCatchUpResult(int Batches, int Walked, int OutOfOrder, int Declared, long Remaining, string Status);

/// <summary>
/// #2810, TRANSITIONAL (removed before 1.0): the one-time catch-up pass that finds read models whose cursor applied its
/// stream in an order other than the replay order, and declares a rewind for each. Read models applied before the
/// ordering fixes can hold rows built in arrival order, and nothing else revisits a settled stream.
/// </summary>
/// <remarks>
/// <para>
/// The pass walks the cursors by key from a durable mark (migration 917), <see cref="ReplayOrderCatchUpOptions.BatchCursors"/>
/// at a time, each batch its own transaction holding the progress row, so a second instance waits instead of repeating a
/// batch and the walk resumes across restarts. A cursor whose origin marks are complete (#2788) was replayed or
/// straggler-checked under the current rule and is not read. For each other cursor it reads the events its perspective
/// applied (of the types it reads, at or below the cursor) in stream order, the order the live apply folded them in, and
/// compares that with <see cref="ReplayEventOrder"/>'s order; the first event whose place differs is the trigger.
/// </para>
/// <para>
/// In <see cref="ReplayOrderCatchUpMode.Declare"/> (the default: it repairs on first deploy) it declares each rewind the way every writer does
/// (<c>_wh_rewind_perspectives_from</c>), at most <see cref="ReplayOrderCatchUpOptions.MaxRewindsPerPass"/> a pass, stopping
/// at the cursor that would exceed the cap and resuming there. In <see cref="ReplayOrderCatchUpMode.DryRun"/> it only
/// counts and logs, per perspective. Changing the mode restarts the walk. Once the walk has read
/// every cursor in a mode it does nothing more in that mode. It runs in the maintenance cycle, so it is housekeeping-gated
/// and runs on the maintainer turn; <c>whizbang.perspective.replay_order_catch_up.remaining</c> says how much is left.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed partial class ReplayOrderCatchUpStep : IMaintenanceStep {
  private const string COMPLETED = "completed";
  private const string CAUGHT_UP = "caught-up";
  private const string BUDGET = "budget";
  private const string REWIND_CAP = "rewind-cap";

  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs what each pass found and declared.</param>
  public ReplayOrderCatchUpStep(ILogger logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:FromServices_AndItsArguments_AreCheckedAsync</tests>
  public static ReplayOrderCatchUpStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new ReplayOrderCatchUpStep(services.GetService<ILogger<ReplayOrderCatchUpStep>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public string Name => "replay-order-catch-up";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    await CatchUpAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs one pass and says what it did.</summary>
  /// <param name="services">The maintenance cycle's services: <see cref="PerspectiveWorkerOptions"/> and, when the pass
  /// runs, the database through <see cref="PostgresArchiveConnection"/>; the <see cref="PerspectiveMetrics"/> when the host
  /// has them.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the pass did.</returns>
  public async Task<ReplayOrderCatchUpResult> CatchUpAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var options = (services.GetService<IOptions<PerspectiveWorkerOptions>>()?.Value ?? new PerspectiveWorkerOptions()).ReplayOrderCatchUp;
    if (options.Mode == ReplayOrderCatchUpMode.Off) {
      return new ReplayOrderCatchUpResult(0, 0, 0, 0, 0, "skipped (turned off)");
    }
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    var metrics = services.GetService<PerspectiveMetrics>();
    var pass = new Pass(prefix, options);
    var status = BUDGET;
    while (pass.Batches < options.MaxBatchesPerPass) {
      var batchStatus = await _batchAsync(database, pass, cancellationToken).ConfigureAwait(false);
      if (batchStatus is not null) {
        status = batchStatus;
        break;
      }
    }
    metrics?.UpdateReplayOrderCatchUpRemaining(pass.Remaining);
    if (pass.OutOfOrder > 0) {
      metrics?.ReplayOrderCatchUpOutOfOrder.Add(pass.OutOfOrder);
    }
    if (pass.Declared > 0) {
      metrics?.ReplayOrderCatchUpDeclared.Add(pass.Declared);
    }
    var mode = _modeName(options.Mode);
    foreach (var (perspective, count) in pass.ByPerspective) {
      LogOutOfOrder(_logger, mode, count, perspective);
    }
    if (status == COMPLETED) {
      LogWalkCompleted(_logger, mode, pass.Totals.Walked, pass.Totals.OutOfOrder, pass.Totals.Declared,
        pass.Totals.ByPerspective);
    }
    return new ReplayOrderCatchUpResult(pass.Batches, pass.Walked, pass.OutOfOrder, pass.Declared, pass.Remaining, status);
  }

  private static string _modeName(ReplayOrderCatchUpMode mode) => mode == ReplayOrderCatchUpMode.Declare ? "declare" : "dry-run";

  private sealed class Pass(string prefix, ReplayOrderCatchUpOptions options) {
    public string Prefix { get; } = prefix;
    public ReplayOrderCatchUpOptions Options { get; } = options;
    public bool Declares => Options.Mode == ReplayOrderCatchUpMode.Declare;
    public int Batches { get; set; }
    public int Walked { get; set; }
    public int OutOfOrder { get; set; }
    public int Declared { get; set; }
    public long Remaining { get; set; }
    public SortedDictionary<string, int> ByPerspective { get; } = new(StringComparer.Ordinal);
    public (long Walked, long OutOfOrder, long Declared, string ByPerspective) Totals { get; set; }
  }

  private sealed record Cursor(Guid StreamId, string Perspective, long? ThroughVersion);

  // One batch, one transaction. Returns null when the walk may continue in this pass, else the pass's status.
  private static async Task<string?> _batchAsync(PostgresArchiveConnection database, Pass pass, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    var mode = _modeName(pass.Options.Mode);
    bool completed;
    long total, walkedBefore;
    await using (var begin = new WhizbangNpgsqlCommand(
      $"SELECT completed, cursors_total, cursors_walked FROM {pass.Prefix}wh_replay_order_catch_up_begin($1)", connection, transaction)) {
      begin.Parameters.AddWithValue(mode);
      await using var reader = await begin.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      (completed, total, walkedBefore) = (reader.GetBoolean(0), reader.GetInt64(1), reader.GetInt64(2));
    }
    if (completed) {
      pass.Remaining = 0;
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
      return CAUGHT_UP;
    }
    var cursors = await _cursorsAsync(connection, transaction, pass, cancellationToken).ConfigureAwait(false);
    if (cursors.Count == 0) {
      await _advanceAsync(connection, transaction, pass, new Advance(null, 0, 0, 0, [], Completed: true), cancellationToken).ConfigureAwait(false);
      pass.Totals = await _totalsAsync(connection, transaction, pass, cancellationToken).ConfigureAwait(false);
      pass.Remaining = 0;
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
      return COMPLETED;
    }
    var events = await _eventsAsync(connection, transaction, pass, cursors, cancellationToken).ConfigureAwait(false);
    // #2994: the replay order is the stream order rule in force's.
    var rule = await StreamOrderGate.RuleAsync(connection, transaction, pass.Prefix, cancellationToken).ConfigureAwait(false);
    var room = pass.Declares ? Math.Max(0, pass.Options.MaxRewindsPerPass) - pass.Declared : int.MaxValue;
    var (walked, outOfOrder) = (0, 0);
    var byPerspective = new Dictionary<string, int>(StringComparer.Ordinal);
    var rewinds = new List<(Guid Stream, string Perspective, Guid Trigger)>();
    Cursor? last = null;
    string? status = null;
    for (var i = 0; i < cursors.Count; i++) {
      var cursor = cursors[i];
      var trigger = events.TryGetValue(i + 1, out var applied) ? ReplayOrderCatchUp.FirstOutOfPlace(applied, rule) : null;
      if (trigger is Guid t) {
        if (rewinds.Count >= room) {
          status = REWIND_CAP;
          break;
        }
        outOfOrder++;
        byPerspective[cursor.Perspective] = byPerspective.GetValueOrDefault(cursor.Perspective) + 1;
        if (pass.Declares) {
          rewinds.Add((cursor.StreamId, cursor.Perspective, t));
        }
      }
      walked++;
      last = cursor;
    }
    if (rewinds.Count > 0) {
      await using var declare = new WhizbangNpgsqlCommand(
        $"SELECT {pass.Prefix}_wh_rewind_perspectives_from($1, $2, $3, now())", connection, transaction);
      declare.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = rewinds.Select(r => r.Stream).ToArray() });
      declare.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = rewinds.Select(r => r.Perspective).ToArray() });
      declare.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = rewinds.Select(r => r.Trigger).ToArray() });
      await declare.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    await _advanceAsync(connection, transaction, pass, new Advance(last, walked, outOfOrder, rewinds.Count, byPerspective, Completed: false),
      cancellationToken).ConfigureAwait(false);
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    pass.Batches++;
    pass.Walked += walked;
    pass.OutOfOrder += outOfOrder;
    pass.Declared += rewinds.Count;
    foreach (var (perspective, count) in byPerspective) {
      pass.ByPerspective[perspective] = pass.ByPerspective.GetValueOrDefault(perspective) + count;
    }
    pass.Remaining = Math.Max(0, total - walkedBefore - walked);
    return status;
  }

  private static async Task<List<Cursor>> _cursorsAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Pass pass, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT stream_id, perspective_name, through_version FROM {pass.Prefix}wh_replay_order_catch_up_cursors($1)", connection, transaction);
    command.Parameters.AddWithValue(Math.Max(1, pass.Options.BatchCursors));
    var cursors = new List<Cursor>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      cursors.Add(new Cursor(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2)));
    }
    return cursors;
  }

  // Each cursor's applied events in stream order, keyed by the cursor's ordinal (from 1). A cursor with no last event has
  // no position to read up to and is passed as version 0, so it reads none.
  private static async Task<Dictionary<int, List<ReplayOrderCatchUp.StoredEvent>>> _eventsAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Pass pass, List<Cursor> cursors, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT cursor_ordinal, event_id, origin_service_id, origin_commit_sequence, origin_stream_version, composite_id FROM {pass.Prefix}wh_replay_order_catch_up_events($1, $2, $3)",
      connection, transaction);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = cursors.Select(c => c.StreamId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = cursors.Select(c => c.Perspective).ToArray() });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = cursors.Select(c => c.ThroughVersion ?? 0).ToArray() });
    var events = new Dictionary<int, List<ReplayOrderCatchUp.StoredEvent>>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var ordinal = reader.GetInt32(0);
      if (!events.TryGetValue(ordinal, out var list)) {
        events[ordinal] = list = [];
      }
      list.Add(new ReplayOrderCatchUp.StoredEvent(
        reader.GetGuid(1),
        reader.IsDBNull(2) ? Guid.Empty : reader.GetGuid(2),
        reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
        reader.IsDBNull(4) ? null : reader.GetInt64(4)) {
        // #3216 (1513): a composite's child without a position is placed by its composite, as the replay places it.
        CompositeId = reader.IsDBNull(5) ? null : reader.GetGuid(5),
      });
    }
    return events;
  }

  // What one batch moves the walk by: the last cursor it walked (null keeps the mark) and its counts.
  private sealed record Advance(Cursor? Last, int Walked, int OutOfOrder, int Declared, Dictionary<string, int> ByPerspective, bool Completed);

  private static async Task _advanceAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Pass pass, Advance advance, CancellationToken cancellationToken) {
    var (last, walked, outOfOrder, declared, byPerspective, completed) = advance;
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT {pass.Prefix}wh_replay_order_catch_up_advance($1, $2, $3, $4, $5, $6::jsonb, $7)", connection, transaction);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)last?.StreamId ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)last?.Perspective ?? DBNull.Value });
    command.Parameters.AddWithValue(walked);
    command.Parameters.AddWithValue(outOfOrder);
    command.Parameters.AddWithValue(declared);
    command.Parameters.AddWithValue(_countsJson(byPerspective));
    command.Parameters.AddWithValue(completed);
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private static string _countsJson(Dictionary<string, int> byPerspective) {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream)) {
      writer.WriteStartObject();
      foreach (var (perspective, count) in byPerspective) {
        writer.WriteNumber(perspective, count);
      }
      writer.WriteEndObject();
    }
    return System.Text.Encoding.UTF8.GetString(stream.ToArray());
  }

  private static async Task<(long, long, long, string)> _totalsAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Pass pass, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT cursors_walked, out_of_order, declared, by_perspective::text FROM {pass.Prefix}wh_replay_order_catch_up WHERE singleton",
      connection, transaction);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3));
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Replay-order catch-up ({Mode}): {Count} cursor(s) of {Perspective} applied their stream in an order other than "
            + "the replay order (#2810, transitional)")]
  static partial void LogOutOfOrder(ILogger logger, string mode, int count, string perspective);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Replay-order catch-up ({Mode}) has walked every cursor: {Walked} walked, {OutOfOrder} out of replay order, "
            + "{Declared} rewinds declared; per perspective {ByPerspective}. A dry run declares nothing: set "
            + "Whizbang:Workers:Perspective:ReplayOrderCatchUp:Mode to Declare (the default) to rewind them (#2810, transitional)")]
  static partial void LogWalkCompleted(ILogger logger, string mode, long walked, long outOfOrder, long declared, string byPerspective);
}
