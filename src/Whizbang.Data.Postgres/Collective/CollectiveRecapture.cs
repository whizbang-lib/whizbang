// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Decides recorded collective applies again under today's options and code (#3028 addendum A.6): an explicit pass,
/// dry-runnable, bounded and resumable.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Delta.</strong> The pass walks the model's records in id order, <see cref="CollectiveDefaults.RecaptureBatchSize"/>
/// a page and at most <see cref="CollectiveDefaults.MaxBatchesPerCycle"/> pages a cycle. Each record is replayed in memory
/// from its stream's start (<see cref="IPerspectiveRunner.DecideCollectivesAgainAsync"/>), deciding each apply of the pass
/// again at its cut under the target options, and the old and new decisions are compared: added (reached now and not
/// before), dropped (reached before and not now), unchanged, or frozen (the record's history is gone, so its decision is
/// final). A dry run stops there and writes nothing. Otherwise each page, in one transaction, flags a rewind of each record
/// whose decision changed from its lowest changed cut, adds the page's counts and moves the pass's stored cursor, so a pass
/// interrupted anywhere resumes from its cursor and counts each record once.
/// </para>
/// <para>
/// <strong>Rewinds.</strong> The flagged-rewind drain rewinds the records under its own budget. A rewind of a record the
/// delta has passed reads the pass's applies with the record's stamps and decides them again under the target: the
/// collective folds at its cut and its stamp is written, or nothing folds and its stamp is deleted, with the row, in one
/// statement. "Not folded" is how a dropped record loses the setters, whatever their kind.
/// </para>
/// <para>
/// <strong>Finish.</strong> When the delta passes the last record, the applies take the target options and fingerprints in
/// one statement, and the pass is closed once no rewind flag of the model's perspectives remains.
/// </para>
/// <para>
/// An apply recorded absent for a record (archived, evicted, or soft-deleted under <c>Defer</c>) is decided at its return
/// point by the catch-up that phase 4 adds; until then the pass decides it at the record's commit-order cut like any other
/// (#3028 P4 extension point: <see cref="_decideRowAsync"/>).
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveOptionsRecaptureTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only identifiers quoted by PgIdentifier are formatted in; every value is a bound parameter.")]
public sealed partial class CollectiveRecapture : ICollectiveRecapture {
  private readonly IServiceProvider _services;
  private readonly PostgresArchiveConnection _database;
  private readonly IReadOnlyList<CollectiveApplyEntry> _entries;
  private readonly CollectiveDefaults _defaults;
  private readonly PerspectiveMetrics? _metrics;
  private readonly ILogger _logger;

  /// <summary>Creates the recapture over the scope's services and the service's database.</summary>
  /// <param name="services">The scope's services: the runners, the event store, the dispatcher.</param>
  /// <param name="database">The service's database.</param>
  /// <param name="entries">The host's collective apply handlers.</param>
  public CollectiveRecapture(IServiceProvider services, PostgresArchiveConnection database, IReadOnlyList<CollectiveApplyEntry> entries) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(database);
    ArgumentNullException.ThrowIfNull(entries);
    _services = services;
    _database = database;
    _entries = entries;
    _defaults = services.GetService<CollectiveDefaults>() ?? CollectiveDefaults.Default;
    _metrics = services.GetService<PerspectiveMetrics>();
    _logger = services.GetService<ILogger<CollectiveRecapture>>() ?? NullLogger<CollectiveRecapture>.Instance;
  }

  /// <inheritdoc/>
  /// <remarks>
  /// Runs the delta to its end, cycle by cycle, each cycle bounded. A pass of the model already open with the same applies
  /// is resumed from its cursor; one open with other applies refuses the request, since one model has one pass at a time.
  /// A dry run counts and writes nothing, not even a pass.
  /// </remarks>
  public async Task<CollectiveRecaptureResult> RunAsync(
      Type modelType, IReadOnlyList<Guid>? applies, bool dryRun, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(modelType);
    cancellationToken.ThrowIfCancellationRequested();
    var model = TypeNameFormatter.FormatClrTypeName(modelType);
    var perspectives = _perspectivesOf(modelType);
    var records = await _appliesAsync(model, applies, cancellationToken).ConfigureAwait(false);
    var (targets, refused) = await _targetsAsync(modelType, records, cancellationToken).ConfigureAwait(false);
    records.RemoveAll(r => !targets.ContainsKey(r.ApplyId));
    if (records.Count == 0) {
      return new CollectiveRecaptureResult(0, 0, 0, 0) { Refused = refused };
    }
    if (dryRun) {
      return await _dryRunAsync(model, perspectives, records, targets, cancellationToken).ConfigureAwait(false) with { Refused = refused };
    }
    // A pass whose delta is done closes once its rewinds have run, so a later request for other applies is not refused.
    await _tryFinishAsync(passId: null, model, perspectives, cancellationToken).ConfigureAwait(false);
    var pass = await _openPassAsync(model, records, targets, cancellationToken).ConfigureAwait(false);
    while (pass.DeltaDoneAt is null) {
      pass = await RunCycleAsync(pass.PassId, cancellationToken).ConfigureAwait(false);
    }
    await _tryFinishAsync(pass.PassId, model, perspectives, cancellationToken).ConfigureAwait(false);
    return pass.Counts with { Refused = refused };
  }

  /// <summary>
  /// Moves every open pass of this database on by one cycle, and closes each whose delta is done once its rewinds have run:
  /// the maintenance step's body (<see cref="CollectiveOpenPassesStep"/>), so a pass an operator started completes and
  /// closes without being asked again, within the same per-cycle budget.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many passes were open.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs:AnInterruptedPass_IsResumedAndClosedByTheMaintenanceStep_ACycleAtATimeAsync</tests>
  public async Task<int> ContinueOpenPassesAsync(CancellationToken cancellationToken = default) {
    var open = new List<long>();
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new WhizbangNpgsqlCommand(
        $"SELECT pass_id FROM {_table("wh_collective_recaptures")} WHERE finished_at IS NULL ORDER BY pass_id", connection);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        open.Add(reader.GetInt64(0));
      }
    }
    foreach (var passId in open) {
      var pass = await RunCycleAsync(passId, cancellationToken).ConfigureAwait(false);
      await _tryFinishAsync(passId, pass.Model, pass.Perspectives, cancellationToken).ConfigureAwait(false);
    }
    return open.Count;
  }

  /// <summary>
  /// Runs one cycle of an open pass: at most <see cref="CollectiveDefaults.MaxBatchesPerCycle"/> pages of its delta, then,
  /// when the delta passed the last record, the applies take the target options. Returns the pass as it then stands.
  /// </summary>
  /// <param name="passId">The pass.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pass after the cycle.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs:TheDelta_HoldsOnePageAtATime_AndResumesAtItsCursorAsync</tests>
  public async Task<CollectiveRecapturePass> RunCycleAsync(long passId, CancellationToken cancellationToken = default) {
    var pass = await _readPassAsync(passId, cancellationToken).ConfigureAwait(false);
    var request = await _requestAsync(pass, cancellationToken).ConfigureAwait(false);
    for (var page = 0; page < _defaults.MaxBatchesPerCycle && pass.DeltaDoneAt is null; page++) {
      var rows = await _pageAsync(pass.Perspectives, pass.Cursor, cancellationToken).ConfigureAwait(false);
      var delta = await _decidePageAsync(rows, pass.Perspectives, request, cancellationToken).ConfigureAwait(false);
      pass = await _commitPageAsync(pass, rows, delta, cancellationToken).ConfigureAwait(false);
    }
    return pass;
  }

  /// <summary>The perspectives whose rows are <paramref name="modelType"/>'s records.</summary>
  private List<string> _perspectivesOf(Type modelType) {
    var registry = _services.GetRequiredService<IPerspectiveRunnerRegistry>();
    var perspectives = _perspectivesOf(registry, TypeNameFormatter.FormatClrTypeName(modelType));
    return perspectives.Count > 0
      ? perspectives
      : throw new InvalidOperationException(
        $"No perspective of this host keeps {TypeNameFormatter.DisplayName(modelType)} records, so there is nothing to recapture.");
  }

  /// <summary>
  /// The perspectives the registry lists for <paramref name="model"/> (a CLR name, as stamps record it): the registry names
  /// a model fully qualified, with a nested type's parts joined by a dot.
  /// </summary>
  private static List<string> _perspectivesOf(IPerspectiveRunnerRegistry registry, string model) {
    var qualified = "global::" + model.Replace('+', '.');
    return [.. registry.GetRegisteredPerspectives()
      .Where(p => string.Equals(p.ModelType, qualified, StringComparison.Ordinal))
      .Select(static p => p.ClrTypeName)
      .Order(StringComparer.Ordinal)];
  }

  // ===== The applies and their targets =====

  /// <summary>One recorded apply a pass decides again.</summary>
  private sealed record ApplyRecord(long ApplyId, Guid CollectiveId, string EntryKey, string? Tenant, string? Options, short? Coverage);

  /// <summary>
  /// The completed, stamped applies of <paramref name="model"/> a recapture decides again: those of
  /// <paramref name="collectiveIds"/>, or every one. An apply recorded before stamping is the legacy settling pass's.
  /// </summary>
  private async Task<List<ApplyRecord>> _appliesAsync(string model, IReadOnlyList<Guid>? collectiveIds, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT p.apply_id, p.event_id, p.entry_key, p.tenant, p.options::text, p.coverage FROM {_table("wh_collective_apply_progress")} p "
      + $"JOIN {_table("wh_collective_models")} m ON m.model_key = p.model_key "
      + "WHERE m.model_name = @model_name AND p.stamped AND p.completed AND NOT p.abandoned "
      + "AND (@ids::uuid[] IS NULL OR p.event_id = ANY(@ids::uuid[])) ORDER BY p.apply_id", connection);
    command.Parameters.Add(new NpgsqlParameter("model_name", NpgsqlDbType.Text) { Value = model });
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
      Value = collectiveIds is null ? DBNull.Value : collectiveIds.ToArray(),
    });
    var records = new List<ApplyRecord>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      records.Add(new ApplyRecord(
        reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2),
        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3),
        await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4),
        await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt16(5)));
    }
    return records;
  }

  /// <summary>What one apply is decided again under: today's options with their fingerprints, and today's rendering.</summary>
  private sealed record ApplyTarget(ResolvedCollectiveOptions? Options, string OptionsJson, short Coverage, byte[] OptionsFingerprint,
      CollectiveSpecFingerprints? Rendered);

  /// <summary>
  /// The options each apply resolves today, field by field, with its handler's attribute and today's defaults, and the
  /// fingerprints the driver renders for it. An apply whose handler this release no longer has keeps its recorded options;
  /// a replay decides it as reaching nothing.
  /// </summary>
  private async Task<(Dictionary<long, ApplyTarget> Targets, List<CollectiveRecaptureRefusal> Refused)> _targetsAsync(
      Type modelType, List<ApplyRecord> records, CancellationToken cancellationToken) {
    var collectives = await _collectivesAsync(modelType, records, cancellationToken).ConfigureAwait(false);
    var dispatcher = _services.GetService<ICollectiveDispatcher>();
    var session = _services.GetService<ICollectiveSessionAccessor>()?.GetSession(_services);
    var targets = new Dictionary<long, ApplyTarget>(records.Count);
    var refused = new List<CollectiveRecaptureRefusal>();
    foreach (var record in records) {
      var entry = _entries.FirstOrDefault(e => e.ModelType == modelType && string.Equals(e.EntryKey, record.EntryKey, StringComparison.Ordinal));
      if (entry is null || !collectives.TryGetValue(record.CollectiveId, out var collective)) {
        targets[record.ApplyId] = new ApplyTarget(null, record.Options ?? "{}", record.Coverage ?? 0, [], null);
        continue;
      }
      var handler = _services.GetRequiredService(entry.HandlerType);
      // E23: an apply whose predicate reads a sibling decided against the sibling as it was; that cannot be decided again.
      var (spec, reason) = CollectiveSiblingReads.Inspect(entry, handler, collective);
      if (reason is not null) {
        refused.Add(new CollectiveRecaptureRefusal(record.CollectiveId, record.EntryKey, reason));
        LogRefused(_logger, record.ApplyId, record.EntryKey, record.CollectiveId, reason);
        continue;
      }
      var options = _defaults.Resolve(entry, (spec as ICollectiveSpecSetters)?.UntypedOptions);
      var rendered = dispatcher is null || session is null
        ? null
        : await dispatcher.FingerprintAsync(entry, collective, session, cancellationToken).ConfigureAwait(false);
      targets[record.ApplyId] = new ApplyTarget(options, options.ToJson(), options.Coverage, options.Fingerprint(), rendered);
    }
    return (targets, refused);
  }

  /// <summary>
  /// The stored collectives the applies ran, read by id from the hot store, and through the archive for those of a stream
  /// archived whole (#3028 D12).
  /// </summary>
  private async Task<Dictionary<Guid, ICollectiveEvent>> _collectivesAsync(
      Type modelType, List<ApplyRecord> records, CancellationToken cancellationToken) {
    var found = new Dictionary<Guid, ICollectiveEvent>();
    if (records.Count == 0) {
      return found;
    }
    var types = _entries.Where(e => e.ModelType == modelType).Select(static e => e.EventType).Distinct().ToList();
    var wanted = records.Select(static r => r.CollectiveId).ToHashSet();
    var hot = await CollectiveStamps.StreamsAsync(_database, [.. wanted], cancellationToken).ConfigureAwait(false);
    await _readCollectivesAsync([.. hot.Values.Distinct()], types, wanted, found, cancellationToken).ConfigureAwait(false);
    var typeNames = types.ConvertAll(TypeNameFormatter.FormatClrTypeName);
    foreach (var tenant in records.Where(r => !found.ContainsKey(r.CollectiveId)).Select(static r => r.Tenant).Distinct().ToList()) {
      var archived = await ArchivedCollectiveStreams.ListAsync(_database, typeNames, tenant, cancellationToken).ConfigureAwait(false);
      await _readCollectivesAsync([.. archived.Readable], types, wanted, found, cancellationToken).ConfigureAwait(false);
    }
    return found;
  }

  /// <summary>Reads <paramref name="streams"/>, hot or archived, and keeps the collectives of <paramref name="wanted"/>.</summary>
  private async Task _readCollectivesAsync(
      List<Guid> streams, List<Type> types, HashSet<Guid> wanted, Dictionary<Guid, ICollectiveEvent> found, CancellationToken cancellationToken) {
    var eventStore = _services.GetRequiredService<IEventStore>();
    var choice = RebuildArchivedDataAccessor.Current;
    RebuildArchivedDataAccessor.Current = RebuildArchivedData.IncludeAll;
    try {
      foreach (var stream in streams) {
        await foreach (var envelope in eventStore.ReadPolymorphicAsync(stream, null, types, cancellationToken).ConfigureAwait(false)) {
          if (wanted.Contains(envelope.MessageId.Value) && envelope.Payload is ICollectiveEvent collective) {
            found[envelope.MessageId.Value] = collective;
          }
        }
      }
    } finally {
      RebuildArchivedDataAccessor.Current = choice;
    }
  }

  // ===== The delta =====

  /// <summary>What one page of the delta found: its counts and the rewinds it flags.</summary>
  private sealed class PageDelta {
    public long Added { get; set; }
    public long Dropped { get; set; }
    public long Unchanged { get; set; }
    public long Frozen { get; set; }
    public List<(Guid Stream, string Perspective, Guid? Trigger)> Rewinds { get; } = [];
  }

  /// <summary>The next page of the model's records after <paramref name="after"/>, in id order.</summary>
  private async Task<List<Guid>> _pageAsync(IReadOnlyList<string> perspectives, Guid? after, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT DISTINCT stream_id FROM {_table("wh_perspective_cursors")} WHERE perspective_name = ANY(@p) "
      + "AND (@after_row::uuid IS NULL OR stream_id > @after_row::uuid) ORDER BY stream_id LIMIT @n", connection);
    command.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = perspectives.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("after_row", NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Integer) { Value = _defaults.RecaptureBatchSize });
    var rows = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      rows.Add(reader.GetGuid(0));
    }
    return rows;
  }

  /// <summary>Decides each record of a page again, in memory, and classifies each decision of the request's applies.</summary>
  private async Task<PageDelta> _decidePageAsync(
      List<Guid> rows, IReadOnlyList<string> perspectives, CollectiveRedecisionRequest request, CancellationToken cancellationToken) {
    var delta = new PageDelta();
    await using var scope = _services.CreateAsyncScope();
    var registry = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>();
    foreach (var row in rows) {
      foreach (var perspective in perspectives) {
        await _decideRowAsync(registry.GetRunner(perspective, scope.ServiceProvider)!, row, perspective, request, delta, cancellationToken)
          .ConfigureAwait(false);
      }
    }
    _count(delta);
    return delta;
  }

  /// <summary>
  /// Decides one record again and adds it to <paramref name="delta"/>. #3028 P4 extension point: an apply the record was
  /// absent for (an absence episode, or a soft delete under <c>Defer</c>) is decided here at its commit-order cut; phase 4
  /// moves it to the episode's return point.
  /// </summary>
  private static async Task _decideRowAsync(
      IPerspectiveRunner runner, Guid row, string perspective, CollectiveRedecisionRequest request, PageDelta delta,
      CancellationToken cancellationToken) {
    CollectiveRowRedecision? decided;
    using (CollectiveRedecisionScope.Begin(request)) {
      decided = await runner.DecideCollectivesAgainAsync(row, perspective, cancellationToken).ConfigureAwait(false);
    }
    if (decided is null) {
      delta.Frozen++;
      return;
    }
    Guid? trigger = null;
    var changed = false;
    foreach (var decision in decided.Decisions.Where(d => request.Applies.ContainsKey(d.ApplyId))) {
      if (decision.Reached == decision.WasReached) {
        delta.Unchanged++;
        continue;
      }
      if (decision.Reached) {
        delta.Added++;
      } else {
        delta.Dropped++;
      }
      // The first changed decision in fold order has the lowest cut: the rewind starts below it.
      if (!changed) {
        trigger = decision.AnchorEventId;
        changed = true;
      }
    }
    if (changed) {
      delta.Rewinds.Add((row, perspective, trigger));
    }
  }

  /// <summary>Counts a page's decisions in <c>whizbang.collective.recapture.rows</c>.</summary>
  private void _count(PageDelta delta) {
    if (_metrics is null) {
      return;
    }
    foreach (var (result, count) in new[] { ("added", delta.Added), ("dropped", delta.Dropped), ("unchanged", delta.Unchanged), ("frozen", delta.Frozen) }) {
      if (count > 0) {
        _metrics.CollectiveRecaptureRows.Add(count, new KeyValuePair<string, object?>("result", result));
      }
    }
  }

  /// <summary>A dry run: every page decided and counted, nothing written, the cursor kept in memory.</summary>
  private async Task<CollectiveRecaptureResult> _dryRunAsync(
      string model, IReadOnlyList<string> perspectives, List<ApplyRecord> records, Dictionary<long, ApplyTarget> targets,
      CancellationToken cancellationToken) {
    var request = new CollectiveRedecisionRequest(model, _requestApplies(records, targets), Legacy: false);
    long added = 0, dropped = 0, unchanged = 0, frozen = 0;
    Guid? cursor = null;
    while (true) {
      var rows = await _pageAsync(perspectives, cursor, cancellationToken).ConfigureAwait(false);
      var delta = await _decidePageAsync(rows, perspectives, request, cancellationToken).ConfigureAwait(false);
      (added, dropped, unchanged, frozen) = (added + delta.Added, dropped + delta.Dropped, unchanged + delta.Unchanged, frozen + delta.Frozen);
      if (rows.Count < _defaults.RecaptureBatchSize) {
        break;
      }
      cursor = rows[^1];
    }
    LogPassCounted(_logger, model, added, dropped, unchanged, frozen);
    return new CollectiveRecaptureResult(added, dropped, unchanged, frozen);
  }

  private static Dictionary<long, CollectiveRedecisionTarget> _requestApplies(List<ApplyRecord> records, Dictionary<long, ApplyTarget> targets) =>
    records.ToDictionary(static r => r.ApplyId, r => new CollectiveRedecisionTarget(
      r.CollectiveId, r.EntryKey, CollectiveCoverageBits.SoftDeletedRows(targets[r.ApplyId].Coverage)));

  // ===== The pass =====

  /// <summary>
  /// The open pass of the model with these applies, or a new one recording each apply's target. A pass open with other
  /// applies refuses the request.
  /// </summary>
  private async Task<CollectiveRecapturePass> _openPassAsync(
      string model, List<ApplyRecord> records, Dictionary<long, ApplyTarget> targets, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"WITH m AS (SELECT {_table("wh_collective_model_key")}(@model_name) AS model_key), "
      + $"open AS (SELECT r.pass_id, ARRAY(SELECT a.apply_id FROM {_table("wh_collective_recapture_applies")} a WHERE a.pass_id = r.pass_id "
      + $"ORDER BY a.apply_id) AS applies FROM {_table("wh_collective_recaptures")} r, m WHERE r.model_key = m.model_key AND r.finished_at IS NULL FOR UPDATE OF r), "
      + $"made AS (INSERT INTO {_table("wh_collective_recaptures")} (model_key) SELECT model_key FROM m WHERE NOT EXISTS (SELECT 1 FROM open) RETURNING pass_id), "
      + $"targets AS (INSERT INTO {_table("wh_collective_recapture_applies")} "
      + "(pass_id, apply_id, target_coverage, target_options, target_options_fp, target_predicate_fp, target_setters_fp) "
      + "SELECT made.pass_id, t.apply_id, t.coverage, t.options::jsonb, t.options_fp, NULLIF(t.predicate_fp, ''::bytea), NULLIF(t.setters_fp, ''::bytea) "
      + "FROM made CROSS JOIN unnest(@applies, @coverages, @options, @options_fps, @predicate_fps, @setters_fps) "
      + "AS t(apply_id, coverage, options, options_fp, predicate_fp, setters_fp) RETURNING 1) "
      + "SELECT COALESCE((SELECT pass_id FROM made), (SELECT pass_id FROM open)), (SELECT applies FROM open)", connection, transaction);
    var ordered = records.OrderBy(static r => r.ApplyId).ToList();
    command.Parameters.Add(new NpgsqlParameter("model_name", NpgsqlDbType.Text) { Value = model });
    command.Parameters.Add(new NpgsqlParameter("applies", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = ordered.ConvertAll(static r => r.ApplyId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("coverages", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = ordered.ConvertAll(r => targets[r.ApplyId].Coverage).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("options", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = ordered.ConvertAll(r => targets[r.ApplyId].OptionsJson).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("options_fps", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = ordered.ConvertAll(r => targets[r.ApplyId].OptionsFingerprint).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("predicate_fps", NpgsqlDbType.Array | NpgsqlDbType.Bytea) {
      Value = ordered.ConvertAll(r => targets[r.ApplyId].Rendered?.Predicate ?? []).ToArray(),
    });
    command.Parameters.Add(new NpgsqlParameter("setters_fps", NpgsqlDbType.Array | NpgsqlDbType.Bytea) {
      Value = ordered.ConvertAll(r => targets[r.ApplyId].Rendered?.Setters ?? []).ToArray(),
    });
    long passId;
    long[]? openApplies;
    await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)) {
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      passId = reader.GetInt64(0);
      openApplies = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<long[]>(1);
    }
    if (openApplies?.SequenceEqual(ordered.Select(static r => r.ApplyId)) == false) {
      throw new InvalidOperationException(
        $"A recapture of {model} is already open (pass {passId}) for other applies; one model has one recapture at a time. "
        + "Run that one again to resume it, or wait until it finishes.");
    }
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return await _readPassAsync(passId, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Reads a pass: its model's perspectives, cursor, counts and state.</summary>
  private async Task<CollectiveRecapturePass> _readPassAsync(long passId, CancellationToken cancellationToken) {
    string model;
    CollectiveRecapturePass pass;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new WhizbangNpgsqlCommand(
        "SELECT m.model_name, r.cursor_row_id, r.delta_done_at, r.finished_at, r.added, r.dropped, r.unchanged, r.frozen "
        + $"FROM {_table("wh_collective_recaptures")} r JOIN {_table("wh_collective_models")} m ON m.model_key = r.model_key "
        + "WHERE r.pass_id = @pass_id", connection);
      command.Parameters.Add(new NpgsqlParameter("pass_id", NpgsqlDbType.Bigint) { Value = passId });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        throw new InvalidOperationException($"Recapture pass {passId} does not exist.");
      }
      model = reader.GetString(0);
      pass = new CollectiveRecapturePass(
        passId, model, [],
        await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : reader.GetGuid(1),
        await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(2),
        await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(3),
        new CollectiveRecaptureResult(reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7)));
    }
    return pass with { Perspectives = _perspectivesOf(_services.GetRequiredService<IPerspectiveRunnerRegistry>(), model) };
  }

  /// <summary>The request a pass's replays carry: its applies, each with the collective, handler and target treatment.</summary>
  private async Task<CollectiveRedecisionRequest> _requestAsync(CollectiveRecapturePass pass, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT a.apply_id, p.event_id, p.entry_key, a.target_coverage FROM {_table("wh_collective_recapture_applies")} a "
      + $"JOIN {_table("wh_collective_apply_progress")} p ON p.apply_id = a.apply_id WHERE a.pass_id = @pass_id", connection);
    command.Parameters.Add(new NpgsqlParameter("pass_id", NpgsqlDbType.Bigint) { Value = pass.PassId });
    var applies = new Dictionary<long, CollectiveRedecisionTarget>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      applies[reader.GetInt64(0)] = new CollectiveRedecisionTarget(
        reader.GetGuid(1), reader.GetString(2), CollectiveCoverageBits.SoftDeletedRows(reader.GetInt16(3)));
    }
    return new CollectiveRedecisionRequest(pass.Model, applies, Legacy: false);
  }

  /// <summary>
  /// Commits one page in one transaction: the rewinds of its changed records flagged from their lowest cut (the stream's
  /// first event when the cut is before every event), its counts added and the cursor moved, compare-and-set on the cursor
  /// the page started after. A page another runner committed first commits nothing here. When the page is the last, the
  /// applies take the target options and fingerprints, and the delta is marked done, in the same transaction.
  /// </summary>
  private async Task<CollectiveRecapturePass> _commitPageAsync(
      CollectiveRecapturePass pass, List<Guid> rows, PageDelta delta, CancellationToken cancellationToken) {
    var last = rows.Count < _defaults.RecaptureBatchSize;
    await using (var connection = await _database.Open(cancellationToken).ConfigureAwait(false)) {
      await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
      await using var command = new WhizbangNpgsqlCommand(
        $"WITH moved AS (UPDATE {_table("wh_collective_recaptures")} SET cursor_row_id = COALESCE(@to::uuid, cursor_row_id), "
        + "added = added + @a, dropped = dropped + @d, unchanged = unchanged + @u, frozen = frozen + @f, "
        + "delta_done_at = CASE WHEN @last THEN NOW() END "
        + "WHERE pass_id = @pass_id AND delta_done_at IS NULL AND cursor_row_id IS NOT DISTINCT FROM @from::uuid RETURNING pass_id), "
        + $"took AS (UPDATE {_table("wh_collective_apply_progress")} p SET options = a.target_options, coverage = a.target_coverage, "
        + "options_fp = a.target_options_fp, predicate_fp = COALESCE(a.target_predicate_fp, p.predicate_fp), "
        + "setters_fp = COALESCE(a.target_setters_fp, p.setters_fp) "
        + $"FROM {_table("wh_collective_recapture_applies")} a WHERE @last AND a.pass_id = (SELECT pass_id FROM moved) AND p.apply_id = a.apply_id RETURNING 1) "
        + "SELECT EXISTS (SELECT 1 FROM moved), (SELECT count(*) FROM took)", connection, transaction);
      command.Parameters.Add(new NpgsqlParameter("pass_id", NpgsqlDbType.Bigint) { Value = pass.PassId });
      command.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.Uuid) { Value = (object?)pass.Cursor ?? DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.Uuid) { Value = rows.Count > 0 ? rows[^1] : DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter("last", NpgsqlDbType.Boolean) { Value = last });
      command.Parameters.Add(new NpgsqlParameter("a", NpgsqlDbType.Bigint) { Value = delta.Added });
      command.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Bigint) { Value = delta.Dropped });
      command.Parameters.Add(new NpgsqlParameter("u", NpgsqlDbType.Bigint) { Value = delta.Unchanged });
      command.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Bigint) { Value = delta.Frozen });
      var moved = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
      if (moved && delta.Rewinds.Count > 0) {
        await _flagRewindsAsync(connection, transaction, delta.Rewinds, cancellationToken).ConfigureAwait(false);
      }
      await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
    var after = await _readPassAsync(pass.PassId, cancellationToken).ConfigureAwait(false);
    if (after.DeltaDoneAt is not null && pass.DeltaDoneAt is null) {
      var counts = after.Counts;
      LogPassCounted(_logger, after.Model, counts.Added, counts.Dropped, counts.Unchanged, counts.Frozen);
    }
    return after;
  }

  /// <summary>
  /// Flags the page's rewinds through the one function every rewind flag goes through, each from its lowest changed cut. A
  /// cut whose event is no longer in the hot store (archived with the stream's prefix, D12), or that is before every event,
  /// cannot be a trigger there: the record's snapshots at or above that event's archived version are deleted, so the rewind
  /// starts below the cut and reads the archived events through the archive, and the stream's first hot event is the
  /// trigger. A stream with no hot event at all is archived whole and its record is absent (#3028 P4 extension point: an
  /// absence episode decides it at its return), so it is not flagged.
  /// </summary>
  private async Task _flagRewindsAsync(
      Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, List<(Guid Stream, string Perspective, Guid? Trigger)> rewinds,
      CancellationToken cancellationToken) {
    var events = _table("wh_event_store");
    Guid[]? streams = null;
    string[]? perspectives = null;
    Guid[]? triggers = null;
    await using (var resolve = new WhizbangNpgsqlCommand(
        "WITH t AS (SELECT r.sid, r.pname, r.trig, r.ord, "
        + $"EXISTS (SELECT 1 FROM {events} e WHERE e.event_id = r.trig AND e.stream_id = r.sid) AS hot, "
        + $"(SELECT e.event_id FROM {events} e WHERE e.stream_id = r.sid ORDER BY e.version LIMIT 1) AS first_hot "
        + "FROM unnest(@streams, @perspectives, @triggers) WITH ORDINALITY AS r(sid, pname, trig, ord)), "
        + $"cold AS (DELETE FROM {_table("wh_perspective_snapshots")} sn USING t WHERE NOT t.hot AND t.first_hot IS NOT NULL "
        + "AND sn.stream_id = t.sid AND sn.perspective_name = t.pname AND (sn.snapshot_version IS NULL OR sn.snapshot_version >= "
        + $"COALESCE((SELECT a.version FROM {_table("wh_event_archive")} a WHERE a.event_id = t.trig), 0)) RETURNING 1) "
        + "SELECT array_agg(t.sid ORDER BY t.ord), array_agg(t.pname ORDER BY t.ord), "
        + "array_agg(CASE WHEN t.hot THEN t.trig ELSE t.first_hot END ORDER BY t.ord), (SELECT count(*) FROM cold) "
        + "FROM t WHERE t.hot OR t.first_hot IS NOT NULL", connection, transaction)) {
      resolve.Parameters.Add(new NpgsqlParameter("streams", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = rewinds.ConvertAll(static r => r.Stream).ToArray() });
      resolve.Parameters.Add(new NpgsqlParameter("perspectives", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rewinds.ConvertAll(static r => r.Perspective).ToArray() });
      resolve.Parameters.Add(new NpgsqlParameter("triggers", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = rewinds.ConvertAll(static r => r.Trigger).ToArray() });
      await using var reader = await resolve.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
      if (!await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)) {
        streams = reader.GetFieldValue<Guid[]>(0);
        perspectives = reader.GetFieldValue<string[]>(1);
        triggers = reader.GetFieldValue<Guid[]>(2);
      }
    }
    if (streams is null) {
      return;
    }
    await using var flag = new WhizbangNpgsqlCommand(
      $"SELECT {_table("_wh_rewind_perspectives_from")}(@streams, @perspectives, @triggers, NOW())", connection, transaction);
    flag.Parameters.Add(new NpgsqlParameter("streams", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = streams });
    flag.Parameters.Add(new NpgsqlParameter("perspectives", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = perspectives! });
    flag.Parameters.Add(new NpgsqlParameter("triggers", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = triggers! });
    await flag.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Closes the model's pass whose delta is done (<paramref name="passId"/>, or whichever is open) once no rewind flag of
  /// the model's perspectives remains: its rewinds, which decide its applies again under the target, have all run.
  /// Idempotent.
  /// </summary>
  private async Task _tryFinishAsync(long? passId, string model, IReadOnlyList<string> perspectives, CancellationToken cancellationToken) {
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"UPDATE {_table("wh_collective_recaptures")} r SET finished_at = NOW() FROM {_table("wh_collective_models")} m "
      + "WHERE m.model_key = r.model_key AND m.model_name = @model_name AND (@pass_id::bigint IS NULL OR r.pass_id = @pass_id::bigint) "
      + "AND r.delta_done_at IS NOT NULL AND r.finished_at IS NULL "
      + $"AND NOT EXISTS (SELECT 1 FROM {_table("wh_perspective_cursors")} c WHERE c.perspective_name = ANY(@p) AND (c.status & 32) <> 0)",
      connection);
    command.Parameters.Add(new NpgsqlParameter("pass_id", NpgsqlDbType.Bigint) { Value = (object?)passId ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter("model_name", NpgsqlDbType.Text) { Value = model });
    command.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = perspectives.ToArray() });
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private string _table(string name) => PgIdentifier.Qualify(_database.Schema, name);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Collective recapture refuses apply {ApplyId} ({EntryKey}, collective {CollectiveId}): {Reason}. Its recorded decisions stand (#3028 addendum A.6)")]
  static partial void LogRefused(ILogger logger, long applyId, string entryKey, Guid collectiveId, string reason);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Collective recapture of {ModelName}: {Added} added, {Dropped} dropped, {Unchanged} unchanged, {Frozen} frozen (#3028 addendum A.6)")]
  static partial void LogPassCounted(ILogger logger, string modelName, long added, long dropped, long unchanged, long frozen);
}

/// <summary>A recapture pass as stored (#3028 addendum A.6).</summary>
/// <param name="PassId">The pass.</param>
/// <param name="Model">The model's CLR name.</param>
/// <param name="Perspectives">The perspectives whose rows are the model's records.</param>
/// <param name="Cursor">The last record the delta passed, or null before its first page.</param>
/// <param name="DeltaDoneAt">When the delta passed the last record, or null.</param>
/// <param name="FinishedAt">When the pass closed, or null.</param>
/// <param name="Counts">The records added, dropped, unchanged and frozen so far.</param>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
public sealed record CollectiveRecapturePass(
  long PassId, string Model, IReadOnlyList<string> Perspectives, Guid? Cursor, DateTimeOffset? DeltaDoneAt, DateTimeOffset? FinishedAt,
  CollectiveRecaptureResult Counts);
