// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Npgsql;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.BackendMemory;

/// <summary>
/// What a PostgreSQL backend that serves W! holds in memory, and what drives it: the per-backend caches (compiled
/// PL/pgSQL functions, the plans cached per statement inside them, the relation and catalog caches) after the hot path,
/// a maintenance pass and an integrity sweep, each on a backend of its own and all on one; what each reset frees and
/// costs; and how the cost scales with the number of tables. A measurement, not a gate: it runs only when asked for by
/// name, and writes one report.
/// </summary>
/// <remarks>
/// The report goes to standard output and to the file <c>WHIZBANG_MEASURE_REPORT</c> names (by default
/// <c>backend-memory.txt</c> beside the test assembly).
/// </remarks>
[Category("Benchmark")]
[NotInParallel("backend-memory-measurement")] // a measurement: other cases' load on the server would skew it
public class BackendMemoryMeasureTests : EFCoreTestBase {
  private const int HOT_ITERATIONS = 20;
  private readonly StringBuilder _report = new();
  private IReadOnlyList<KeyValuePair<string, string>> _sources = [];

  [Test]
  [Explicit]
  [Timeout(30 * 60 * 1000)]
  public async Task Measure_BackendMemoryAsync(CancellationToken cancellationToken) {
    await _catalogAsync(cancellationToken);

    // 1. Everything on one backend, read after each group.
    await using (var all = await BackendMemorySession.OpenAsync(ConnectionString, cancellationToken: cancellationToken)) {
      var baseline = await all.ReadAsync(cancellationToken);
      _line("== everything on one backend");
      _summary("baseline", baseline, baseline);
      await all.Workload.HotPathAsync(HOT_ITERATIONS, cancellationToken);
      var hot = await all.ReadAsync(cancellationToken);
      _summary("after hot path", hot, baseline);
      await all.Workload.MaintenanceAsync(all.Connection, cancellationToken);
      var maintenance = await all.ReadAsync(cancellationToken);
      _summary("after maintenance", maintenance, hot);
      await all.Workload.IntegrityAsync(cancellationToken);
      var integrity = await all.ReadAsync(cancellationToken);
      _summary("after integrity", integrity, maintenance);
      _top(integrity);
      _failures(all.Workload);

      // 2. Resets on the warm backend: what each frees, and what the next hot iteration pays to rebuild.
      _line("== resets after everything");
      var before = integrity;
      foreach (var reset in new[] { "DISCARD PLANS", "DISCARD ALL" }) {
        await all.ExecuteAsync(reset, cancellationToken);
        var after = await all.ReadAsync(cancellationToken);
        _summary($"after {reset}", after, before);
        before = after;
      }
      var rebuild = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
      await all.Workload.HotPathAsync(1, cancellationToken);
      rebuild.Stop();
      var rebuilt = await all.ReadAsync(cancellationToken);
      _summary($"after one hot iteration ({rebuild.Elapsed.TotalMilliseconds:F0} ms)", rebuilt, before);
    }

    // 3. Each group on a backend of its own.
    await _aloneAsync("hot path alone", (s, ct) => s.Workload.HotPathAsync(HOT_ITERATIONS, ct), cancellationToken, take: 25);
    await _timedHotAsync("hot path timing, plan_cache_mode=auto", null, cancellationToken);
    await _timedHotAsync("hot path timing, plan_cache_mode=force_custom_plan", "SET plan_cache_mode = force_custom_plan", cancellationToken);
    await _aloneAsync("hot path alone, plan_cache_mode=force_custom_plan", (s, ct) => s.Workload.HotPathAsync(HOT_ITERATIONS, ct),
      cancellationToken, "SET plan_cache_mode = force_custom_plan");
    await _aloneAsync("hot path x5 alone", (s, ct) => s.Workload.HotPathAsync(HOT_ITERATIONS * 5, ct), cancellationToken);
    await _aloneAsync("maintenance alone", (s, ct) => s.Workload.MaintenanceAsync(s.Connection, ct), cancellationToken);
    await _aloneAsync("integrity alone", (s, ct) => s.Workload.IntegrityAsync(ct), cancellationToken);

    // 3b. The maintenance lane: three heavy cycles on one held backend, against each cycle on a backend of its own.
    await using (var lane = await BackendMemorySession.OpenAsync(ConnectionString, cancellationToken: cancellationToken)) {
      _line("== maintenance lane held across cycles (no recycle)");
      var start = await lane.ReadAsync(cancellationToken);
      var previous = start;
      for (var cycle = 1; cycle <= 3; cycle++) {
        await lane.Workload.MaintenanceAsync(lane.Connection, cancellationToken);
        await lane.Workload.IntegrityAsync(cancellationToken);
        var now = await lane.ReadAsync(cancellationToken);
        _summary($"cycle {cycle}", now, previous);
        previous = now;
      }
    }

    // 4. Plan cache modes.
    foreach (var mode in new[] { "force_generic_plan", "force_custom_plan" }) {
      await _aloneAsync($"everything, plan_cache_mode={mode}", async (s, ct) => {
        await s.Workload.HotPathAsync(HOT_ITERATIONS, ct);
        await s.Workload.MaintenanceAsync(s.Connection, ct);
        await s.Workload.IntegrityAsync(ct);
      }, cancellationToken, $"SET plan_cache_mode = {mode}");
    }

    // 5. The per-call cost of each reset, on a warm backend, against a no-op round trip.
    await using (var timing = await BackendMemorySession.OpenAsync(ConnectionString, cancellationToken: cancellationToken)) {
      await timing.Workload.HotPathAsync(2, cancellationToken);
      _line("== per-call cost (200 calls each, warm hot-path backend)");
      foreach (var statement in new[] { "SELECT 1", "DISCARD PLANS", "DISCARD ALL" }) {
        var clock = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
        for (var i = 0; i < 200; i++) {
          await timing.ExecuteAsync(statement, cancellationToken);
        }
        clock.Stop();
        _line($"  {statement,-14} {clock.Elapsed.TotalMilliseconds * 1000 / 200,8:F0} us/call");
      }
      // What the hot path pays after a reset: a warm iteration, then one after DISCARD ALL.
      var warm = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
      await timing.Workload.HotPathAsync(1, cancellationToken);
      warm.Stop();
      await timing.ExecuteAsync("DISCARD ALL", cancellationToken);
      var cold = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
      await timing.Workload.HotPathAsync(1, cancellationToken);
      cold.Stop();
      _line($"  hot iteration warm {warm.Elapsed.TotalMilliseconds:F1} ms, after DISCARD ALL {cold.Elapsed.TotalMilliseconds:F1} ms");
    }

    // 6. Upper bounds: every W! function compiled, every relation opened.
    await using (var bound = await BackendMemorySession.OpenAsync(ConnectionString, cancellationToken: cancellationToken)) {
      _line("== upper bounds on a fresh backend");
      var start = await bound.ReadAsync(cancellationToken);
      await bound.ExecuteAsync("""
        DO $$ DECLARE f oid; BEGIN
          FOR f IN SELECT p.oid FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace JOIN pg_language l ON l.oid = p.prolang
                   WHERE n.nspname = 'public' AND l.lanname = 'plpgsql' LOOP
            PERFORM plpgsql_validator(f);
          END LOOP; END $$
        """, cancellationToken);
      var compiled = await bound.ReadAsync(cancellationToken);
      _summary("every plpgsql function validated", compiled, start);
      await bound.ExecuteAsync("""
        DO $$ DECLARE r record; BEGIN
          FOR r IN SELECT c.oid::regclass AS rel FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                   WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p') LOOP
            EXECUTE format('SELECT 1 FROM %s LIMIT 0', r.rel);
          END LOOP; END $$
        """, cancellationToken);
      var opened = await bound.ReadAsync(cancellationToken);
      _summary("every table planned", opened, compiled);
    }

    // 7. Scaling with the number of tables: perspective-shaped tables, each with the indexes a perspective table has.
    await _tableScalingAsync(cancellationToken);

    var text = _report.ToString();
    Console.WriteLine(text);
    var path = Environment.GetEnvironmentVariable("WHIZBANG_MEASURE_REPORT")
      ?? Path.Combine(AppContext.BaseDirectory, "backend-memory.txt");
    await File.WriteAllTextAsync(path, text, cancellationToken);
  }

  /// <summary>
  /// The hot path alone, statement by statement, and its warm iteration time; with <c>WHIZBANG_MEMORY_EXPERIMENT</c>
  /// naming a SQL file, that file is applied to the database first, so a rewrite of a function is measured against
  /// the same workload.
  /// </summary>
  [Test]
  [Explicit]
  [Timeout(30 * 60 * 1000)]
  public async Task Measure_HotPathStatementsAsync(CancellationToken cancellationToken) {
    var experiment = Environment.GetEnvironmentVariable("WHIZBANG_MEMORY_EXPERIMENT");
    if (!string.IsNullOrEmpty(experiment)) {
      await using var ddl = new NpgsqlConnection(ConnectionString);
      await ddl.OpenAsync(cancellationToken);
      await using var cmd = new NpgsqlCommand(await File.ReadAllTextAsync(experiment, cancellationToken), ddl);
      await cmd.ExecuteNonQueryAsync(cancellationToken);
      _line($"== experiment applied: {Path.GetFileName(experiment)}");
    }
    await _catalogAsync(cancellationToken);
    await _aloneAsync("hot path alone", (s, ct) => s.Workload.HotPathAsync(HOT_ITERATIONS, ct), cancellationToken, take: 25);
    for (var run = 0; run < 3; run++) {
      await _timedHotAsync($"hot path timing run {run + 1}", null, cancellationToken);
    }
    var text = _report.ToString();
    Console.WriteLine(text);
    var path = Environment.GetEnvironmentVariable("WHIZBANG_MEASURE_REPORT")
      ?? Path.Combine(AppContext.BaseDirectory, "backend-memory-hot.txt");
    await File.WriteAllTextAsync(path, text, cancellationToken);
  }

  /// <summary>
  /// The per-call time and the backend memory of each probe statement in <c>WHIZBANG_MEMORY_PROBES</c> (lines of
  /// <c>label|sql|session settings</c>), before and after the SQL file <c>WHIZBANG_MEMORY_EXPERIMENT</c> names is
  /// applied, in one run, so a rewrite is priced on the same machine and database as the definition it replaces.
  /// </summary>
  [Test]
  [Explicit]
  [Timeout(30 * 60 * 1000)]
  public async Task Measure_StatementCostAsync(CancellationToken cancellationToken) {
    var probes = (await File.ReadAllLinesAsync(Environment.GetEnvironmentVariable("WHIZBANG_MEMORY_PROBES")!, cancellationToken))
      .Where(l => l.Contains('|', StringComparison.Ordinal)).Select(l => l.Split('|')).ToList();
    var experiment = Environment.GetEnvironmentVariable("WHIZBANG_MEMORY_EXPERIMENT");
    for (var round = 0; round < 2; round++) {
      _line(round == 0 ? "== before" : $"== after {Path.GetFileName(experiment)}");
      if (round == 1) {
        await using var ddl = new NpgsqlConnection(ConnectionString);
        await ddl.OpenAsync(cancellationToken);
        await using var apply = new NpgsqlCommand(await File.ReadAllTextAsync(experiment!, cancellationToken), ddl);
        await apply.ExecuteNonQueryAsync(cancellationToken);
      }
      foreach (var probe in probes) {
        await using var session = await BackendMemorySession.OpenAsync(ConnectionString,
          string.IsNullOrWhiteSpace(probe[2]) ? null : probe[2], cancellationToken);
        var start = await session.ReadAsync(cancellationToken);
        for (var i = 0; i < 10; i++) {
          await session.ExecuteAsync(probe[1], cancellationToken);
        }
        var samples = new List<double>();
        for (var i = 0; i < 300; i++) {
          var clock = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
          await session.ExecuteAsync(probe[1], cancellationToken);
          samples.Add(clock.Elapsed.TotalMilliseconds * 1000);
        }
        samples.Sort();
        var end = await session.ReadAsync(cancellationToken);
        _line(string.Create(CultureInfo.InvariantCulture,
          $"  {probe[0],-48} p50={samples[150],7:F0}us p90={samples[270],7:F0}us mean={samples.Average(),7:F0}us " +
          $"backend+={_mb(end.TotalBytes - start.TotalBytes)} plans={_mb(end.PlanBytes)}/{end.CachedStatements}stmt"));
      }
    }
    var text = _report.ToString();
    Console.WriteLine(text);
    await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "backend-memory-cost.txt"), text, cancellationToken);
  }

  private async Task _timedHotAsync(string label, string? options, CancellationToken cancellationToken) {
    await using var session = await BackendMemorySession.OpenAsync(ConnectionString, options, cancellationToken);
    await session.Workload.HotPathAsync(3, cancellationToken);
    var clock = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
    await session.Workload.HotPathAsync(HOT_ITERATIONS * 2, cancellationToken);
    clock.Stop();
    _line(string.Create(CultureInfo.InvariantCulture,
      $"== {label}: {clock.Elapsed.TotalMilliseconds / (HOT_ITERATIONS * 2),7:F1} ms per warm hot-path iteration"));
  }

  private async Task _aloneAsync(string label, Func<BackendMemorySession, CancellationToken, Task> work,
      CancellationToken cancellationToken, string? options = null, int take = 8) {
    await using var session = await BackendMemorySession.OpenAsync(ConnectionString, options, cancellationToken);
    var start = await session.ReadAsync(cancellationToken);
    await work(session, cancellationToken);
    var end = await session.ReadAsync(cancellationToken);
    _line($"== {label}");
    _summary(label, end, start);
    _top(end, take);
    _failures(session.Workload);
  }

  private async Task _tableScalingAsync(CancellationToken cancellationToken) {
    _line("== table scaling (perspective-shaped tables: pk + 3 jsonb/gin/btree indexes)");
    var created = 0;
    foreach (var target in new[] { 0, 50, 200 }) {
      await using (var ddl = new NpgsqlConnection(ConnectionString)) {
        await ddl.OpenAsync(cancellationToken);
        for (; created < target; created++) {
          await using var cmd = new NpgsqlCommand($"""
            CREATE TABLE wh_per_memory_{created} (id uuid PRIMARY KEY, data jsonb NOT NULL, metadata jsonb NOT NULL,
              scope jsonb NOT NULL, created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, version int NOT NULL);
            CREATE INDEX ON wh_per_memory_{created} USING gin (scope);
            CREATE INDEX ON wh_per_memory_{created} (created_at);
            CREATE INDEX ON wh_per_memory_{created} ((data->>'name'));
            """, ddl);
          await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
      }
      await using var session = await BackendMemorySession.OpenAsync(ConnectionString, cancellationToken: cancellationToken);
      var start = await session.ReadAsync(cancellationToken);
      for (var i = 0; i < target; i++) {
        // What a perspective upsert and a lens read plan against the table.
        await session.ExecuteAsync($$"""
          INSERT INTO wh_per_memory_{{i}} (id, data, metadata, scope, created_at, updated_at, version)
          VALUES (gen_random_uuid(), '{"name":"x"}', '{}', '{"t":"tenant-1"}', now(), now(), 1)
          ON CONFLICT (id) DO UPDATE SET data = EXCLUDED.data, version = wh_per_memory_{{i}}.version + 1;
          SELECT count(*) FROM wh_per_memory_{{i}} WHERE scope @> '{"t":"tenant-1"}' AND data->>'name' = 'x';
          """, cancellationToken);
      }
      var end = await session.ReadAsync(cancellationToken);
      var delta = end.TotalBytes - start.TotalBytes;
      _line(string.Create(CultureInfo.InvariantCulture,
        $"  tables={target,4} delta={_mb(delta)} per_table={(target == 0 ? 0 : delta / target / 1024.0),6:F1} kB CacheMemoryContext+={_mb(end.BytesOf("CacheMemoryContext") - start.BytesOf("CacheMemoryContext"))} index_info={end.CountOf("index info")}"));
    }
  }

  private async Task _catalogAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    _line("== catalog scale (public schema)");
    await using (var cmd = new NpgsqlCommand("""
        SELECT (SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public'),
               (SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace JOIN pg_language l ON l.oid = p.prolang
                 WHERE n.nspname = 'public' AND l.lanname = 'plpgsql'),
               (SELECT coalesce(sum(length(prosrc)), 0) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public'),
               (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public'),
               (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND relkind IN ('r','p')),
               (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND relkind IN ('i','I')),
               (SELECT count(*) FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                 WHERE n.nspname = 'public' AND a.attnum > 0),
               current_setting('server_version')
        """, conn)) {
      await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
      await r.ReadAsync(cancellationToken);
      _line($"  server={r.GetString(7)} functions={r.GetInt64(0)} plpgsql={r.GetInt64(1)} source={_mb(r.GetInt64(2))} " +
        $"relations={r.GetInt64(3)} tables={r.GetInt64(4)} indexes={r.GetInt64(5)} attributes={r.GetInt64(6)}");
    }
    _line("  largest functions by source:");
    var sources = new List<KeyValuePair<string, string>>();
    await using (var cmd = new NpgsqlCommand("""
        SELECT p.proname, p.prosrc FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE n.nspname = 'public' ORDER BY length(p.prosrc) DESC
        """, conn)) {
      await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
      while (await r.ReadAsync(cancellationToken)) {
        sources.Add(new(r.GetString(0), r.GetString(1)));
      }
    }
    foreach (var s in sources.Take(15)) {
      _line($"    {s.Key,-52} {s.Value.Length / 1024.0,7:F1} kB");
    }
    _sources = sources;
    _line("  functions that create temporary tables:");
    foreach (var s in sources.Where(s => s.Value.Contains("CREATE TEMP", StringComparison.OrdinalIgnoreCase))) {
      _line($"    {s.Key}");
    }
    await using (var cmd = new NpgsqlCommand("""
        SELECT p.provolatile, count(*), count(*) FILTER (WHERE p.proconfig IS NOT NULL),
               string_agg(DISTINCT array_to_string(p.proconfig, ','), ' | ')
        FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public' GROUP BY 1
        """, conn)) {
      await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
      while (await r.ReadAsync(cancellationToken)) {
        _line($"  volatility={r.GetChar(0)} functions={r.GetInt64(1)} with_set_clause={r.GetInt64(2)} settings={(r.IsDBNull(3) ? "" : r.GetString(3))}");
      }
    }
  }

  private void _summary(string label, BackendMemorySnapshot now, BackendMemorySnapshot from) {
    var proc = now.Process;
    _line(string.Create(CultureInfo.InvariantCulture,
      $"  {label,-48} total={_mb(now.TotalBytes)} (+{_mb(now.TotalBytes - from.TotalBytes)}) " +
      $"cache={_mb(now.BytesOf("CacheMemoryContext"))} plpgsql={_mb(now.BytesOf(BackendMemorySnapshot.PLPGSQL_FUNCTION))}/{now.CountOf(BackendMemorySnapshot.PLPGSQL_FUNCTION)}fn " +
      $"plans={_mb(now.PlanBytes)}/{now.CachedStatements}stmt " +
      $"index_info={_mb(now.BytesOf("index info"))}/{now.CountOf("index info")} " +
      $"rss_anon={proc.GetValueOrDefault("RssAnon")}kB rss_shmem={proc.GetValueOrDefault("RssShmem")}kB pte={proc.GetValueOrDefault("VmPTE")}kB pid={now.Pid}"));
  }

  private void _top(BackendMemorySnapshot snapshot, int take = 15) {
    _line("    top contexts by name:");
    foreach (var (name, bytes) in snapshot.ByName().Take(take)) {
      _line($"      {name,-40} {_mb(bytes)}");
    }
    _line("    top compiled functions:");
    foreach (var (name, bytes) in snapshot.CompiledFunctions().OrderByDescending(p => p.Value).Take(take)) {
      _line($"      {name,-52} {bytes / 1024.0,8:F1} kB");
    }
    if (take > 20) {
      var all = snapshot.Statements(_sources);
      _line($"    statements: {all.Count}, under 8 kB: {all.Count(x => x.Bytes < 8192)} ({all.Where(x => x.Bytes < 8192).Sum(x => x.Bytes) / 1024.0:F0} kB), " +
        $"8-64 kB: {all.Count(x => x.Bytes is >= 8192 and < 65536)} ({all.Where(x => x.Bytes is >= 8192 and < 65536).Sum(x => x.Bytes) / 1024.0:F0} kB), " +
        $"64 kB and over: {all.Count(x => x.Bytes >= 65536)} ({all.Where(x => x.Bytes >= 65536).Sum(x => x.Bytes) / 1024.0:F0} kB)");
      _line("    top statements:");
      foreach (var (owner, text, bytes) in all.Take(45)) {
        var flat = string.Join(' ', text.Split((char[])['\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        _line($"      {bytes / 1024.0,7:F1} kB {owner,-44} len={text.Length,6} {(flat.Length > 110 ? flat[..110] : flat)}");
      }
      _line("    (client) statements:");
      foreach (var (_, text, bytes) in all.Where(x => x.Owner == "(client)").Take(12)) {
        var flat = string.Join(' ', text.Split((char[])['\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        _line($"      {bytes / 1024.0,7:F1} kB {(flat.Length > 150 ? flat[..150] : flat)}");
      }
    }
    _line("    top plan owners (kB, statements):");
    var statements = snapshot.StatementsByFunction(_sources);
    foreach (var (name, bytes) in snapshot.PlanBytesByFunction(_sources).OrderByDescending(p => p.Value).Take(take)) {
      _line($"      {name,-52} {bytes / 1024.0,8:F1} kB {statements.GetValueOrDefault(name),5}");
    }
  }

  private void _failures(BackendMemoryWorkload workload) {
    foreach (var failure in workload.Failures.Distinct().Take(20)) {
      _line($"    step failed: {failure}");
    }
  }

  private void _line(string text) => _report.AppendLine(text);

  private static string _mb(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:F2}MB");
}
