// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3087: measures the work each engine statement does per call, step by step, from <c>pg_stat_statements</c>: the shared
/// buffers it touched (hit or read), a count the database keeps for every completed statement whatever the machine's load.
/// The meter reads the view just before and just after each step, so what it attributes to a step is that step's own
/// statements, never the census the runner takes between cycles. A statement is a finding when a call touches at least as
/// many buffers as one pass over its store's event table (<c>wh_event_store</c>, its size read once, before the first
/// cycle): such a statement's cost grows with the lane, which a lane of harness size never shows and a production lane
/// turns into a timeout. A step's calls of one statement are judged by their mean, the finest grain the view keeps.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-production-volume-cell</docs>
internal sealed class StatementWorkMeter : ConvergenceCapability {
  private const string SNAPSHOT = """
    SELECT s.dbid::bigint, s.queryid, s.calls, s.shared_blks_hit + s.shared_blks_read, left(regexp_replace(s.query, '\s+', ' ', 'g'), 160)
    FROM pg_stat_statements s
    WHERE s.dbid::bigint = ANY(@dbs) AND s.toplevel AND s.query NOT LIKE '%pg_stat_statements%'
    """;

  private readonly Dictionary<long, (string Side, long Pages)> _stores = [];
  private readonly Dictionary<(string Step, long Query), Finding> _findings = [];
  private Dictionary<(long Db, long Query), (long Calls, long Buffers, string Text)> _before = [];
  private string? _connectionString;

  /// <summary>One statement over the bound in one step: its largest mean per call across the run.</summary>
  /// <param name="Step">The step that ran it.</param>
  /// <param name="Side">The store it ran on.</param>
  /// <param name="Calls">Its calls in the step where its mean was largest.</param>
  /// <param name="BuffersPerCall">That mean.</param>
  /// <param name="Bound">One pass over the store's event table, in buffers.</param>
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

  /// <inheritdoc />
  public override async Task PrepareAsync(ConvergencePair pair) {
    _connectionString = pair.Harness.Consumer.ConnectionString;
    foreach (var (side, store) in new[] { ("origin", pair.Harness.Origin), ("consumer", pair.Harness.Consumer) }) {
      await using var connection = new NpgsqlConnection(store.ConnectionString);
      await connection.OpenAsync();
      await using var size = new NpgsqlCommand("""
        CREATE EXTENSION IF NOT EXISTS pg_stat_statements;
        SELECT (SELECT oid FROM pg_database WHERE datname = current_database())::bigint,
               pg_relation_size('wh_event_store') / current_setting('block_size')::bigint
        """, connection);
      await using var reader = await size.ExecuteReaderAsync();
      await reader.ReadAsync();
      _stores[reader.GetInt64(0)] = (side, reader.GetInt64(1));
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
      var (side, pages) = _stores[db];
      var perCall = deltaBuffers / deltaCalls;
      if (perCall >= pages
          && (!_findings.TryGetValue((step.Name, query), out var known) || known.BuffersPerCall < perCall)) {
        _findings[(step.Name, query)] = new Finding(step.Name, side, deltaCalls, perCall, pages, after.Text);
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
