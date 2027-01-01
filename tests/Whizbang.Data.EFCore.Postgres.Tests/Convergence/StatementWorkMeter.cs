// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3087: measures the work each engine statement does per call, step by step, from <c>pg_stat_statements</c>: the shared
/// buffers it touched (hit or read), a count the database keeps for every completed statement whatever the machine's load.
/// The meter reads the view just before and just after each step, so what it attributes to a step is that step's own
/// statements, never the census the runner takes between cycles. A step's calls of one statement are judged by their mean,
/// the finest grain the view keeps, against the statement's bound (<see cref="BoundFor"/>), and a statement at or over its
/// bound is a finding.
/// </summary>
/// <remarks>
/// <para>
/// The bounds, each read from its store once, before the first cycle:
/// </para>
/// <list type="bullet">
/// <item><description><b>Every statement: one pass over its store's event table</b> (<c>wh_event_store</c>, in pages). A
/// statement whose call touches that much grows with the lane, which a lane of harness size never shows and a production
/// lane turns into a timeout.</description></item>
/// <item><description><b>The epoch-closing statement (<c>close_digest_epochs</c>): one epoch's fold</b>
/// (<see cref="EpochBound"/>): the epoch width times the buffers per event of the store (its event table and the two
/// indexes an epoch is read through, over the events it holds), plus <see cref="EPOCH_CLOSING_OVERHEAD"/>. Closing an
/// epoch has to read every event in it, so its call is not bounded by a lane pass but by an epoch: it closes one epoch per
/// call, and it runs once per epoch width of events, so its cost per event is constant however long the lane grows. A
/// closure that read more than one epoch per call, or read its epoch twice, is a finding.</description></item>
/// </list>
/// </remarks>
internal sealed class StatementWorkMeter : ConvergenceCapability {
  private const string SNAPSHOT = """
    SELECT s.dbid::bigint, s.queryid, s.calls, s.shared_blks_hit + s.shared_blks_read, left(regexp_replace(s.query, '\s+', ' ', 'g'), 160)
    FROM pg_stat_statements s
    WHERE s.dbid::bigint = ANY(@dbs) AND s.toplevel AND s.query NOT LIKE '%pg_stat_statements%'
    """;

  /// <summary>The statement whose bound is one epoch's fold rather than one lane pass.</summary>
  internal const string EPOCH_CLOSING_STATEMENT = "close_digest_epochs(";

  /// <summary>
  /// The fixed part of one closure call, in buffers: finding its lanes and their settled maxima (a few index probes
  /// each), the epoch's bucket rows and frontier, the heal queue's first rows, and the catalog pages a session reads to
  /// plan the closure's statements on its first call (<c>pg_stat_statements</c> counts them with the statement). Measured
  /// at production volume (#3087): an origin's first closure of a 100,000-event epoch read about 2,100 buffers beyond
  /// its table and index pages, most of them catalog pages, as a session that falls behind the invalidation queue reads
  /// about 1,570 (#1916). The constant leaves room for that and no more: a second epoch's fold, or a second read of the
  /// one epoch, is still over the bound.
  /// </summary>
  internal const long EPOCH_CLOSING_OVERHEAD = 2_500;

  /// <summary>The epoch width the closure uses when no store setting names one (its own default).</summary>
  private const long DEFAULT_EPOCH_WIDTH = 100_000;

  private readonly Dictionary<long, StoreSize> _stores = [];
  private readonly Dictionary<(string Step, long Query), Finding> _findings = [];
  private Dictionary<(long Db, long Query), (long Calls, long Buffers, string Text)> _before = [];
  private string? _connectionString;

  /// <summary>One statement over the bound in one step: its largest mean per call across the run.</summary>
  /// <param name="Step">The step that ran it.</param>
  /// <param name="Side">The store it ran on.</param>
  /// <param name="Calls">Its calls in the step where its mean was largest.</param>
  /// <param name="BuffersPerCall">That mean.</param>
  /// <param name="Bound">The statement's bound on that store, in buffers (<see cref="BoundFor"/>).</param>
  /// <param name="Statement">The statement, as the view normalized it.</param>
  internal sealed record Finding(string Step, string Side, long Calls, long BuffersPerCall, long Bound, string Statement) {
    /// <inheritdoc />
    public override string ToString() =>
      $"{Step} ({Side}): {BuffersPerCall} buffers per call over {Calls} call(s), bound {Bound}: {Statement}";
  }

  /// <inheritdoc />
  public override string Name => "statement-work-meter";

  /// <summary>The statements over the bound, by step, in the order first found.</summary>
  public IReadOnlyList<Finding> Findings => [.. _findings.Values];

  /// <summary>The bound for each store: one pass over its event table, in buffers.</summary>
  public IReadOnlyDictionary<string, long> Bounds => _stores.Values.ToDictionary(s => s.Side, s => s.Pages);

  /// <summary>The epoch-closing statement's bound for each store: one epoch's fold, in buffers.</summary>
  public IReadOnlyDictionary<string, long> EpochBounds => _stores.Values.ToDictionary(s => s.Side, EpochBound);

  /// <summary>One store's size, as the bounds read it.</summary>
  /// <param name="Side">The store.</param>
  /// <param name="Pages">Its event table's pages: one lane pass.</param>
  /// <param name="IndexPages">The pages of the two indexes an epoch is read through (the commit sequence and the lane).</param>
  /// <param name="Events">The events its event table holds.</param>
  /// <param name="EpochWidth">The widest epoch it closes: its width setting, or the closure's default, or a lane's pinned width.</param>
  internal sealed record StoreSize(string Side, long Pages, long IndexPages, long Events, long EpochWidth);

  /// <summary>The bound for <paramref name="statement"/> on <paramref name="store"/>: one epoch's fold for the
  /// epoch-closing statement, one lane pass for every other.</summary>
  internal static long BoundFor(string statement, StoreSize store) =>
    statement.Contains(EPOCH_CLOSING_STATEMENT, StringComparison.Ordinal) ? EpochBound(store) : store.Pages;

  /// <summary>One epoch's fold on <paramref name="store"/>: the epoch width times its buffers per event, rounded up,
  /// plus <see cref="EPOCH_CLOSING_OVERHEAD"/>.</summary>
  internal static long EpochBound(StoreSize store) {
    var events = Math.Max(store.Events, 1);
    return (((store.EpochWidth * (store.Pages + store.IndexPages)) + events - 1) / events) + EPOCH_CLOSING_OVERHEAD;
  }

  /// <inheritdoc />
  public override async Task PrepareAsync(ConvergencePair pair) {
    _connectionString = pair.Harness.Consumer.ConnectionString;
    foreach (var (side, store) in new[] { ("origin", pair.Harness.Origin), ("consumer", pair.Harness.Consumer) }) {
      await using var connection = new NpgsqlConnection(store.ConnectionString);
      await connection.OpenAsync();
      await using var size = new NpgsqlCommand("""
        CREATE EXTENSION IF NOT EXISTS pg_stat_statements;
        SELECT (SELECT oid FROM pg_database WHERE datname = current_database())::bigint,
               pg_relation_size('wh_event_store') / current_setting('block_size')::bigint,
               (pg_relation_size('idx_event_store_commit_sequence') + pg_relation_size('idx_event_store_origin_lane'))
                 / current_setting('block_size')::bigint,
               (SELECT count(*) FROM wh_event_store),
               GREATEST(COALESCE((SELECT s.setting_value::bigint FROM wh_settings s WHERE s.setting_key = 'integrity_epoch_width'), @width),
                        COALESCE((SELECT max(f.epoch_width) FROM wh_digest_epoch_frontiers f), 0))
        """, connection);
      size.Parameters.AddWithValue("width", DEFAULT_EPOCH_WIDTH);
      await using var reader = await size.ExecuteReaderAsync();
      await reader.ReadAsync();
      _stores[reader.GetInt64(0)] = new StoreSize(side, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }
  }

  /// <inheritdoc />
  public override async Task<bool> BeforeStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
    _before = await _snapshotAsync();
    return true;
  }

  /// <inheritdoc />
  public override async Task AfterStepAsync(ConvergencePair pair, int cycle, ConvergenceStep step) {
    foreach (var ((db, query), after) in await _snapshotAsync()) {
      var (calls, buffers, _) = _before.GetValueOrDefault((db, query));
      var (deltaCalls, deltaBuffers) = (after.Calls - calls, after.Buffers - buffers);
      if (deltaCalls <= 0) {
        continue;
      }
      var store = _stores[db];
      var bound = BoundFor(after.Text, store);
      var perCall = deltaBuffers / deltaCalls;
      if (perCall >= bound
          && (!_findings.TryGetValue((step.Name, query), out var known) || known.BuffersPerCall < perCall)) {
        _findings[(step.Name, query)] = new Finding(step.Name, store.Side, deltaCalls, perCall, bound, after.Text);
      }
    }
  }

  private async Task<Dictionary<(long Db, long Query), (long Calls, long Buffers, string Text)>> _snapshotAsync() {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync();
    await using var read = new NpgsqlCommand(SNAPSHOT, connection);
    read.Parameters.AddWithValue("dbs", _stores.Keys.ToArray());
    var snapshot = new Dictionary<(long Db, long Query), (long Calls, long Buffers, string Text)>();
    await using var reader = await read.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      snapshot[(reader.GetInt64(0), reader.GetInt64(1))] = (reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4));
    }
    return snapshot;
  }
}
