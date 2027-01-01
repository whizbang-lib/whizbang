// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The Postgres <see cref="IReceivedStreamResequencer"/> (#1629): walks the store a window of streams at a time with
/// <c>wh_received_stream_order_window</c> (migration 555), plans each out-of-order stream with
/// <c>wh_received_stream_order</c>, the one SQL implementation of the replay's rule that the window marks a stream by
/// (#3132), and applies the plan with <c>wh_resequence_stream_by_rule</c>, which also rewinds the stream's perspectives from
/// the first event it moved, keeping the snapshots below it (#3134).
/// </summary>
/// <remarks>
/// A batch is one transaction: it tries the streams' locks (<c>wh_try_lock_streams</c>, never waiting), reads the
/// streams it holds again under those locks, plans from that read and applies. A crash rolls the batch back whole, and a
/// re-run finds the streams it did not finish still out of order. A dry run reads without locks and writes nothing.
/// </remarks>
/// <param name="openConnection">Opens a connection to the service's database.</param>
/// <param name="schema">The service's schema, or null for the connection's search path.</param>
/// <param name="logger">Records the run and each batch.</param>
/// <docs>operations/infrastructure/resequencing-received-streams</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs</tests>
public sealed partial class PostgresReceivedStreamResequencer(
  Func<CancellationToken, ValueTask<NpgsqlConnection>> openConnection,
  string? schema = null,
  ILogger<PostgresReceivedStreamResequencer>? logger = null) : IReceivedStreamResequencer {

  private readonly string _prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";

  // A singleton the scheduled step reaches from a maintenance-lane scope: there it opens on the lane (#2910).
  private readonly Func<CancellationToken, ValueTask<NpgsqlConnection>> _openConnection =
    PostgresArchiveConnection.OnTheAmbientLane(openConnection);

  /// <inheritdoc />
  public async Task<ReceivedStreamResequenceReport> ResequenceAsync(
      ReceivedStreamResequenceRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    request.Validate();
    if (logger is not null) {
      LogStarting(logger, request.RunId, request.DryRun, request.RequestedBy, request.Reason);
    }
    await using var connection = await _openConnection(cancellationToken).ConfigureAwait(false);

    var run = new RunState(request);
    while (await _nextBatchAsync(connection, run, cancellationToken).ConfigureAwait(false)) {
      run.BatchIndex++;
    }

    var report = new ReceivedStreamResequenceReport(
      request.RunId, request.DryRun, run.Examined, run.Resequenced, run.Skipped, run.ResumeAfter) {
      RewindCapReached = run.CapReached,
    };
    if (logger is not null) {
      LogRun(logger, request.RunId, request.DryRun, run.Examined, run.Resequenced.Count, run.Resequenced.Sum(s => s.Moves.Count),
        run.Skipped.Count, run.ResumeAfter);
    }
    return report;
  }

  /// <summary>Where a run stands: the walk's position, and what it has done and left alone so far.</summary>
  private sealed class RunState(ReceivedStreamResequenceRequest request) {
    public ReceivedStreamResequenceRequest Request { get; } = request;
    public Guid After { get; set; } = request.StartAfterStreamId ?? Guid.Empty;
    public int Examined { get; set; }
    public int BatchIndex { get; set; }
    public Guid? ResumeAfter { get; set; }
    public List<StreamResequence> Resequenced { get; } = [];
    public List<StreamLeftAlone> Skipped { get; } = [];
    // #2994: the run stopped at a stream that would have passed its bound on rewinds, and where it resumes.
    public bool CapReached { get; set; }
    public Guid ResumeAtCap { get; set; }
    public int Rewinds => Resequenced.Sum(s => s.PerspectivesRewound);

    /// <summary>The streams the next window reads: the batch size, or what is left of the run's bound.</summary>
    public int NextWindow => Request.MaxStreams is { } max ? Math.Min(Request.BatchSize, max - Examined) : Request.BatchSize;
  }

  /// <summary>
  /// Reads the next window and handles its out-of-order streams. Returns whether the run goes on: false once the store is
  /// walked, or once the run's bound is reached (recording where to resume).
  /// </summary>
  private async Task<bool> _nextBatchAsync(NpgsqlConnection connection, RunState run, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    var window = run.NextWindow;
    var streams = await _windowAsync(connection, run.After, window, cancellationToken).ConfigureAwait(false);
    if (streams.Count == 0) {
      return false;
    }
    run.Examined += streams.Count;
    run.ResumeAtCap = run.After;
    run.After = streams[^1].StreamId;
    run.Skipped.AddRange(streams.Where(s => s.OutOfOrder && s.Skip is not null).Select(s => new StreamLeftAlone(s.StreamId, s.Skip!.Value)));
    var candidates = streams.Where(s => s.OutOfOrder && s.Skip is null).Select(s => s.StreamId).ToArray();
    if (candidates.Length > 0) {
      await _handleCandidatesAsync(connection, run, candidates, cancellationToken).ConfigureAwait(false);
    }
    if (run.CapReached) {
      // #2994: the next run starts at the stream that would have passed the bound.
      run.ResumeAfter = run.ResumeAtCap;
      return false;
    }
    if (streams.Count < window) {
      return false;
    }
    if (run.Request.MaxStreams is { } limit && run.Examined >= limit) {
      run.ResumeAfter = run.After;
      return false;
    }
    return true;
  }

  /// <summary>Plans (a dry run) or re-sequences one window's out-of-order streams, and records the outcome.</summary>
  private async Task _handleCandidatesAsync(
      NpgsqlConnection connection, RunState run, Guid[] candidates, CancellationToken cancellationToken) {
    var (done, left) = run.Request.DryRun
      ? await _planDryAsync(connection, run.Request, candidates, cancellationToken).ConfigureAwait(false)
      : await _applyBatchAsync(connection, run, candidates, cancellationToken).ConfigureAwait(false);
    run.Resequenced.AddRange(done);
    run.Skipped.AddRange(left);
    if (logger is not null) {
      LogBatch(logger, run.Request.RunId, run.BatchIndex, run.Request.DryRun, done.Count, left.Count);
    }
  }

  /// <summary>One stream of a window: whether it is out of its origins' order, and why it is left alone if it is.</summary>
  private readonly record struct WindowStream(Guid StreamId, bool OutOfOrder, ResequenceSkipReason? Skip);

  private async Task<List<WindowStream>> _windowAsync(
      NpgsqlConnection connection, Guid after, int window, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT stream_id, out_of_order, skip_reason FROM {_prefix}wh_received_stream_order_window($1, $2)", connection);
    command.Parameters.AddWithValue(after);
    command.Parameters.AddWithValue(window);
    var streams = new List<WindowStream>(window);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      streams.Add(new WindowStream(reader.GetGuid(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : Enum.Parse<ResequenceSkipReason>(reader.GetString(2))));
    }
    return streams;
  }

  /// <summary>
  /// A dry run: each stream's plan from a read without locks, what applying it would rewind, and the streams the guard
  /// would hold (#3133).
  /// </summary>
  private async Task<(List<StreamResequence> Done, List<StreamLeftAlone> Left)> _planDryAsync(
      NpgsqlConnection connection, ReceivedStreamResequenceRequest request, Guid[] streams, CancellationToken cancellationToken) {
    var rule = await StreamOrderGate.RuleAsync(connection, null, _prefix, cancellationToken).ConfigureAwait(false);
    // #3250: the guard's evidence is read before the plans, as a declaring run reads it.
    var guards = await _guardAsync(connection, null, streams, cancellationToken).ConfigureAwait(false);
    var plans = await _plansAsync(connection, null, streams, rule, cancellationToken).ConfigureAwait(false);
    var result = new List<StreamResequence>(plans.Count);
    var held = new List<StreamLeftAlone>();
    foreach (var (stream, would) in await _wouldRewindAsync(connection, null, plans, cancellationToken).ConfigureAwait(false)) {
      if (_holds(request, guards[stream])) {
        held.Add(_held(stream, guards[stream]));
      } else {
        result.Add(new StreamResequence(stream, plans[stream], would.Rewinds, would.Snapshots) {
          Repeats = guards[stream].NextRepeats,
          RewoundPerspectives = would.Perspectives,
        });
      }
    }
    return (result, held);
  }

  /// <summary>
  /// What the convergence guard (#3133) decides a stream's re-sequence from: the received events it holds now, the repeat
  /// a re-sequence now would be, whether it is already held, and (#3250) the digest of its received events' origin
  /// positions, which the record keeps so a position filled before the next pass is new evidence.
  /// </summary>
  private readonly record struct GuardState(long ReceivedEvents, int NextRepeats, bool AlreadyHeld, long PositionsDigest);

  /// <summary>
  /// #3133: the guard's state of each stream (<c>wh_received_stream_resequence_guard_with_positions</c>, migration
  /// 1570). Read before the streams are planned (#3250): a position filled between this read and the plan is planned, and
  /// recorded as new evidence for the next pass, never absorbed into this pass's record.
  /// </summary>
  private async Task<Dictionary<Guid, GuardState>> _guardAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid[] streams, CancellationToken cancellationToken) {
    var guards = new Dictionary<Guid, GuardState>(streams.Length);
    if (streams.Length == 0) {
      return guards;
    }
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT stream_id, received_events, next_repeats, held, positions_digest FROM {_prefix}wh_received_stream_resequence_guard_with_positions($1)",
      connection, transaction);
    command.Parameters.Add(new NpgsqlParameter { Value = streams, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      guards[reader.GetGuid(0)] = new GuardState(reader.GetInt64(1), reader.GetInt32(2), reader.GetBoolean(3), reader.GetInt64(4));
    }
    return guards;
  }

  /// <summary>#3133: whether the run holds a stream: its repeat would pass the run's bound, when it has one.</summary>
  private static bool _holds(ReceivedStreamResequenceRequest request, GuardState guard) =>
    request.MaxRepeatsWithoutNewEvents is { } bound && guard.NextRepeats > bound;

  private static StreamLeftAlone _held(Guid stream, GuardState guard) =>
    new(stream, ResequenceSkipReason.Held) { NewlyHeld = !guard.AlreadyHeld };

  /// <summary>
  /// #3133: records the batch's re-sequences and holds on the streams' ledger rows
  /// (<c>wh_record_received_stream_resequences_with_positions</c>, migration 1570), one statement in the batch's transaction.
  /// </summary>
  private async Task _recordAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, List<StreamResequence> done, List<StreamLeftAlone> held,
      Dictionary<Guid, GuardState> guards, CancellationToken cancellationToken) {
    await using var record = new WhizbangNpgsqlCommand(
      $"SELECT {_prefix}wh_record_received_stream_resequences_with_positions($1, $2, $3, $4, $5, $6, now())", connection, transaction);
    record.Parameters.Add(new NpgsqlParameter { Value = done.Select(s => s.StreamId).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    record.Parameters.Add(new NpgsqlParameter { Value = done.Select(s => s.Moves.Count).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
    record.Parameters.Add(new NpgsqlParameter { Value = done.Select(s => guards[s.StreamId].ReceivedEvents).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
    record.Parameters.Add(new NpgsqlParameter { Value = done.Select(s => guards[s.StreamId].PositionsDigest).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
    record.Parameters.Add(new NpgsqlParameter { Value = done.Select(s => s.Repeats).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
    record.Parameters.Add(new NpgsqlParameter { Value = held.Select(s => s.StreamId).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    await record.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>What re-sequencing one stream rewinds and removes (<see cref="_wouldRewindAsync"/>).</summary>
  private readonly record struct WouldRewind(int Rewinds, int Snapshots, IReadOnlyList<string> Perspectives);

  /// <summary>
  /// What re-sequencing each stream rewinds and removes: its cursors of the perspectives that read an event at or after the
  /// lowest version its plan moves (<c>_wh_resequence_rewinds</c>, #3464), by name (#3256), and (#3134) those perspectives'
  /// snapshots at that version or above, or with no version, the ones the apply removes.
  /// </summary>
  private async Task<SortedDictionary<Guid, WouldRewind>> _wouldRewindAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, Dictionary<Guid, IReadOnlyList<ResequencedEvent>> plans,
      CancellationToken cancellationToken) {
    var counts = new SortedDictionary<Guid, WouldRewind>();
    if (plans.Count == 0) {
      return counts;
    }
    await using var command = new WhizbangNpgsqlCommand(
      // #3464: the perspectives the apply rewinds, by its own rule: those that read an event at or after the first moved one.
      $"WITH rewinds AS MATERIALIZED (SELECT r.stream_id, r.perspective_name FROM {_prefix}_wh_resequence_rewinds($1, $2) r) "
      + $"SELECT t.s, ARRAY(SELECT c.perspective_name::text FROM {_prefix}wh_perspective_cursors c "
      + "JOIN rewinds r ON r.stream_id = c.stream_id AND r.perspective_name = c.perspective_name WHERE c.stream_id = t.s ORDER BY c.perspective_name), "
      + $"(SELECT count(*)::int FROM {_prefix}wh_perspective_snapshots sn "
      + "JOIN rewinds r ON r.stream_id = sn.stream_id AND r.perspective_name = sn.perspective_name WHERE sn.stream_id = t.s "
      + "AND (sn.snapshot_version IS NULL OR sn.snapshot_version >= t.first_moved)) FROM unnest($1, $2) AS t(s, first_moved)",
      connection, transaction);
    command.Parameters.Add(new NpgsqlParameter { Value = plans.Keys.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    command.Parameters.Add(new NpgsqlParameter {
      Value = plans.Values.Select(moves => moves.Min(m => m.ToVersion)).ToArray(),
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint,
    });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var perspectives = reader.GetFieldValue<string[]>(1);
      counts[reader.GetGuid(0)] = new WouldRewind(perspectives.Length, reader.GetInt32(2), perspectives);
    }
    return counts;
  }

  /// <summary>One batch, in one transaction: the locks it can take, a read under them, the plans applied.</summary>
  private async Task<(List<StreamResequence> Done, List<StreamLeftAlone> Left)> _applyBatchAsync(
      NpgsqlConnection connection, RunState run, Guid[] streams, CancellationToken cancellationToken) {
    var done = new List<StreamResequence>();
    var left = new List<StreamLeftAlone>();
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

    var locked = new HashSet<Guid>();
    await using (var lockCommand = new WhizbangNpgsqlCommand($"SELECT s FROM {_prefix}wh_try_lock_streams($1) AS s", connection, transaction)) {
      lockCommand.Parameters.Add(new NpgsqlParameter { Value = streams, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
      await using var reader = await lockCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        locked.Add(reader.GetGuid(0));
      }
    }
    left.AddRange(streams.Where(s => !locked.Contains(s)).Select(s => new StreamLeftAlone(s, ResequenceSkipReason.Busy)));

    // #2994: planned by the stream order rule in force, which the apply checks again under each stream's lock.
    var rule = await StreamOrderGate.RuleAsync(connection, transaction, _prefix, cancellationToken).ConfigureAwait(false);
    // #3133: read under the streams' locks, so no received event can arrive between the guard's read and its record.
    // #3250: and before the plans, so the digest it records holds no position the plans did not read.
    var guards = await _guardAsync(connection, transaction, [.. locked], cancellationToken).ConfigureAwait(false);
    var plans = await _plansAsync(connection, transaction, [.. locked], rule, cancellationToken).ConfigureAwait(false);
    // #3256: read for every declaring batch, so each stream it re-sequences names the perspectives it rewinds.
    var wouldRewind = await _wouldRewindAsync(connection, transaction, plans, cancellationToken).ConfigureAwait(false);
    var held = new List<StreamLeftAlone>();
    foreach (var (stream, moves) in plans.OrderBy(p => p.Key)) {
      // A held stream rewinds nothing, so it takes nothing of the cap.
      if (_holds(run.Request, guards[stream])) {
        run.ResumeAtCap = stream;
        held.Add(_held(stream, guards[stream]));
        continue;
      }
      if (run.Request.MaxRewinds is not null && _passesTheCap(run, done, wouldRewind[stream].Rewinds)) {
        run.CapReached = true;
        break;
      }
      run.ResumeAtCap = stream;
      if (await _applyAsync(connection, transaction, stream, moves, rule, cancellationToken).ConfigureAwait(false) is { } applied) {
        done.Add(applied with {
          Repeats = guards[stream].NextRepeats,
          RewoundPerspectives = applied.PerspectivesRewound > 0 ? wouldRewind[stream].Perspectives : [],
        });
      } else {
        left.Add(new StreamLeftAlone(stream, ResequenceSkipReason.Changed));
      }
    }
    if (done.Count + held.Count > 0) {
      await _recordAsync(connection, transaction, done, held, guards, cancellationToken).ConfigureAwait(false);
    }
    left.AddRange(held);

    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return (done, left);
  }

  /// <summary>
  /// Applies one stream's plan (<c>wh_resequence_stream_by_rule</c>), naming the rule it was planned by (#2994). Null when the
  /// stream no longer matches the plan, or the rule in force is no longer the plan's: nothing was written, and a re-run
  /// plans it again.
  /// </summary>
  private async Task<StreamResequence?> _applyAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, Guid stream, IReadOnlyList<ResequencedEvent> moves,
      StreamOrderRule rule, CancellationToken cancellationToken) {
    await using var apply = new WhizbangNpgsqlCommand(
      $"SELECT outcome, perspectives_rewound, snapshots_removed FROM {_prefix}wh_resequence_stream_by_rule($1, $2, $3, $4, now(), $5)",
      connection, transaction);
    apply.Parameters.AddWithValue(stream);
    apply.Parameters.Add(new NpgsqlParameter { Value = moves.Select(m => m.EventId).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    apply.Parameters.Add(new NpgsqlParameter { Value = moves.Select(m => checked((int)m.FromVersion)).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
    apply.Parameters.Add(new NpgsqlParameter { Value = moves.Select(m => checked((int)m.ToVersion)).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer });
    apply.Parameters.AddWithValue((int)rule);
    await using var reader = await apply.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return reader.GetString(0) == "resequenced"
      ? new StreamResequence(stream, moves, reader.GetInt32(1), reader.GetInt32(2))
      : null;
  }

  /// <summary>
  /// #2994: whether re-sequencing a stream that rewinds <paramref name="rewinds"/> perspectives would pass the run's
  /// bound. The first stream a run re-sequences is always taken, so one read by more perspectives than the bound cannot
  /// stop the walk for good; a bound of zero or less takes none.
  /// </summary>
  private static bool _passesTheCap(RunState run, List<StreamResequence> done, int rewinds) {
    var cap = run.Request.MaxRewinds!.Value;
    var declared = run.Rewinds + done.Sum(s => s.PerspectivesRewound);
    var first = run.Resequenced.Count == 0 && done.Count == 0;
    return cap <= 0 || (declared + rewinds > cap && !first);
  }

  /// <summary>
  /// The plan of each stream that needs one: the moves of the one order, <c>wh_received_stream_order</c> (#3132), the
  /// function the window marks a stream by. A stream is therefore planned exactly when the window would mark it, and a
  /// stream the window marks is one the plan moves.
  /// </summary>
  private async Task<Dictionary<Guid, IReadOnlyList<ResequencedEvent>>> _plansAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid[] streams, StreamOrderRule rule,
      CancellationToken cancellationToken) {
    var plans = new Dictionary<Guid, List<ResequencedEvent>>();
    if (streams.Length > 0) {
      await using var read = new WhizbangNpgsqlCommand(
        "SELECT s.stream_id, o.event_id, o.stored_version, o.ordered_version FROM unnest($1) AS s(stream_id) "
        + $"CROSS JOIN LATERAL {_prefix}wh_received_stream_order(s.stream_id, $2) o "
        + "WHERE o.ordered_version <> o.stored_version ORDER BY s.stream_id, o.ordered_version",
        connection, transaction);
      read.Parameters.Add(new NpgsqlParameter { Value = streams, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
      read.Parameters.AddWithValue(rule == StreamOrderRule.VersionFirst);
      await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var stream = reader.GetGuid(0);
        if (!plans.TryGetValue(stream, out var moves)) {
          plans[stream] = moves = [];
        }
        moves.Add(new ResequencedEvent(reader.GetGuid(1), reader.GetInt64(2), reader.GetInt64(3)));
      }
    }
    return plans.ToDictionary(p => p.Key, p => (IReadOnlyList<ResequencedEvent>)p.Value);
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Received stream re-sequence {RunId} started (dry run: {DryRun}); requested by {RequestedBy}: {Reason}")]
  static partial void LogStarting(ILogger logger, Guid runId, bool dryRun, string requestedBy, string reason);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Received stream re-sequence {RunId} batch {BatchIndex} (dry run: {DryRun}): {Resequenced} stream(s) re-sequenced, {LeftAlone} left for a re-run")]
  static partial void LogBatch(ILogger logger, Guid runId, int batchIndex, bool dryRun, int resequenced, int leftAlone);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property of the run's outcome.")]
  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Received stream re-sequence {RunId} (dry run: {DryRun}): {Examined} stream(s) examined, {Resequenced} re-sequenced ({Moved} event(s) moved, their perspectives rewound from the first event each moved), {LeftAlone} left alone; resume after {ResumeAfter}")]
  static partial void LogRun(ILogger logger, Guid runId, bool dryRun, int examined, int resequenced, int moved, int leftAlone, Guid? resumeAfter);
}
