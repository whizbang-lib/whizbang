// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Tests.Performance;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3165: the receive chain's straggler test (<c>_wh_emit_received_events</c>) is a filter on the inbox path. It never
/// misses a straggler, and when an origin's commit sequences run against its versions it flags events the replay would
/// not move, each an extra rewind. Every event it flags is confirmed against the one order (<c>wh_received_stream_order</c>,
/// migration 1431), so a received event is declared a straggler exactly when the replay puts it before an event of its
/// origin that its perspective applied; an event it does not flag reads nothing more than before.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1431_AFlaggedStragglerIsConfirmedByTheOneOrder.sql</code-under-test>
public partial class CursorOriginMarksSqlTests {
  /// <summary>The definition before the confirmation: the screen alone decides.</summary>
  private const string SCREEN_DEFINITION = "1355_CollectiveHistoryChangesReadTheSharedRules";

  /// <summary>The definition with the confirmation (#3165).</summary>
  private const string CONFIRMING_DEFINITION = "1431_AFlaggedStragglerIsConfirmedByTheOneOrder";

  /// <summary>
  /// The issue's case, under rule 2 on a cursor whose marks were never computed whole: the newcomer is origin version 5,
  /// after the applied version 4, and its commit sequence 10 is below the applied 11. The replay folds it after the applied
  /// event, so applying it live is in order.
  /// </summary>
  [Test]
  public async Task UnderRuleTwo_AnEventAfterTheAppliedVersion_WithALowerSequence_IsNoStraggler_OnAnIncompleteCursorAsync() {
    await using var s = await _scenarioAsync();
    await s.RuleTwoAsync();
    var applied = await s.ReceiveAsync(s.Id(1), s.OriginA, 11, 4);
    await s.CursorAsync(applied);   // another writer's cursor: its marks are not complete

    _ = await s.ReceiveAsync(s.Id(2), s.OriginA, 10, 5);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null))
      .Because("rule 2 orders the two by their versions, 4 then 5; the sequences, inverted against them, decide nothing");
  }

  /// <summary>
  /// The same inversion on complete marks, where an applied event of the origin carries no version (so the marks' exact
  /// rule 2 test does not apply): U (sequence 3, no version) and A (sequence 11, version 4) were applied; the newcomer is
  /// version 5 at sequence 10. Rule 2 places U before A by its sequence and the newcomer after A by its version.
  /// </summary>
  [Test]
  public async Task UnderRuleTwo_AnEventAfterTheAppliedVersion_WithALowerSequence_IsNoStraggler_OnCompleteMarksAsync() {
    await using var s = await _scenarioAsync();
    await s.RuleTwoAsync();
    var unversioned = await s.ReceiveAsync(s.Id(1), s.OriginA, 3, (long?)null);
    await s.CompleteAsync(last: unversioned, applied: [unversioned]);
    var applied = await s.ReceiveAsync(s.Id(2), s.OriginA, 11, 4);
    await s.CompleteAsync(last: applied, applied: [applied]);

    _ = await s.ReceiveAsync(s.Id(3), s.OriginA, 10, 5);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null))
      .Because("the replay folds U, A, then the newcomer: nothing its perspective applied comes after it");
  }

  /// <summary>A flagged event the order does move is still a straggler: the confirmation never loses a real one.</summary>
  [Test]
  public async Task UnderRuleTwo_AnEventBeforeTheAppliedVersion_IsStillDeclared_OnAnIncompleteCursorAsync() {
    await using var s = await _scenarioAsync();
    await s.RuleTwoAsync();
    var applied = await s.ReceiveAsync(s.Id(1), s.OriginA, 11, 4);
    await s.CursorAsync(applied);

    var late = await s.ReceiveAsync(s.Id(2), s.OriginA, 12, 3);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)late))
      .Because("origin version 3 comes before the applied version 4, whatever the sequences say");
  }

  /// <summary>
  /// The straggler verdict against the replay (<see cref="ReplayEventOrder"/>), under each rule, over streams whose commit
  /// sequences are unrelated to their versions, with events missing a version, a position or both, from one origin or two,
  /// on complete marks and on a cursor whose marks were never computed whole. Each event but the last is received and
  /// applied on its own; the last arrives late, and is received twice: under 1355's definition in a transaction that is
  /// rolled back, which says what the screen alone flags, and then under 1431's. 1431's verdict is exactly "the screen
  /// flagged it and the replay needs it", every run: a flag the replay would not act on is dropped, and nothing the screen
  /// did not flag is added. On complete marks the screen never misses, so the verdict is exactly the replay's need.
  /// </summary>
  /// <remarks>
  /// An incomplete cursor's screen compares a newcomer with its origin's last applied event by stored version alone, so it
  /// can miss a straggler whose order the stored versions do not show (under rule 1, a newcomer without a sequence whose
  /// version precedes an earlier applied event's). That screen is 1355's, unchanged here; the misses are printed, and the
  /// runs whose fold is not the replay's (an earlier receipt was a straggler applied without its rewind) are not judged.
  /// </remarks>
  [Test]
  [Arguments(StreamOrderRule.SequenceFirst, true)]
  [Arguments(StreamOrderRule.SequenceFirst, false)]
  [Arguments(StreamOrderRule.VersionFirst, true)]
  [Arguments(StreamOrderRule.VersionFirst, false)]
  public async Task TheVerdict_IsTheScreensFlagConfirmedByTheReplay_UnderEachRule_WhateverTheMarksAsync(StreamOrderRule rule, bool completeMarks) {
    var random = new Random(3165 + ((int)rule * 10) + (completeMarks ? 1 : 0));
    int stragglers = 0, inverted = 0, judged = 0, dropped = 0;
    var wrong = new List<string>();
    var missedByTheScreen = new List<string>();
    for (var run = 0; run < 120; run++) {
      await using var s = await _scenarioAsync();
      if (run == 0 && rule == StreamOrderRule.VersionFirst) {
        await s.RuleTwoAsync();
      }
      var origins = random.Next(3) == 0 ? new[] { s.OriginA, s.OriginB } : [s.OriginA];
      var count = random.Next(2, 6);
      var tails = Enumerable.Range(1, 9).OrderBy(_ => random.Next()).Take(count).ToArray();
      var positions = Enumerable.Range(1, count).OrderBy(_ => random.Next()).ToArray();
      var versions = Enumerable.Range(1, count).OrderBy(_ => random.Next()).ToArray();
      var events = tails.Select((tail, i) => (Id: s.Id(tail), Origin: origins[random.Next(origins.Length)],
        Position: random.Next(4) > 0 ? positions[i] * 10L : 0L,
        Version: random.Next(4) > 0 ? versions[i] : (long?)null)).ToArray();
      var foldIsTheReplay = true;
      for (var i = 0; i < events.Length - 1; i++) {
        var stored = await s.ReceiveAsync(events[i].Id, events[i].Origin, events[i].Position, events[i].Version);
        foldIsTheReplay &= (await s.FlagAsync()).Flag == 0;
        if (i == 0 && !completeMarks) {
          await s.CursorAsync(stored);   // another writer's cursor: its marks stay incomplete
          await s.ExecuteAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_id = @e", stored);
        } else {
          await s.CompleteAsync(last: stored, applied: [stored]);
        }
      }
      await s.ClearFlagAsync();
      var newcomer = events[^1];
      var screened = await s.ScreenFlagsAsync(newcomer.Id, newcomer.Origin, newcomer.Position, newcomer.Version);
      await s.InstallAsync(CONFIRMING_DEFINITION);
      _ = await s.ReceiveAsync(newcomer.Id, newcomer.Origin, newcomer.Position, newcomer.Version);

      var declared = (await s.FlagAsync()).Flag == REWIND_REQUIRED;
      var order = await s.ReplayOrderAsync(rule);
      var needed = events[..^1].Any(e => e.Origin == newcomer.Origin && order.IndexOf(e.Id) > order.IndexOf(newcomer.Id));
      if (!completeMarks && !foldIsTheReplay) {
        continue;
      }
      judged++;
      var label = $"run {run}: {string.Join(", ", events.Select(e => $"{_idText(e.Id)[^1]}@{e.Position}v{e.Version}/{(e.Origin == s.OriginA ? "A" : "B")}"))}";
      if (declared != (screened && needed) || (completeMarks && declared != needed)) {
        wrong.Add($"{label} screened {screened} declared {declared} needed {needed}");
      }
      if (needed && !screened) {
        missedByTheScreen.Add(label);
      }
      dropped += screened && !needed ? 1 : 0;
      stragglers += needed ? 1 : 0;
      inverted += events[..^1].Any(e => e.Origin == newcomer.Origin && e.Version is { } v && newcomer.Version is { } nv
        && e.Position > 0 && newcomer.Position > 0 && (v < nv) != (e.Position < newcomer.Position)) ? 1 : 0;
    }
    Console.WriteLine($"judged {judged}, stragglers {stragglers}, flags dropped {dropped}, missed by the screen: {missedByTheScreen.Count} ({string.Join(" | ", missedByTheScreen)})");
    await Assert.That(wrong).IsEmpty().Because($"the verdict is the screen's flag confirmed by the replay: {string.Join(" | ", wrong.Take(5))}");
    await Assert.That(judged).IsGreaterThan(40).Because("most runs are judged");
    await Assert.That(stragglers).IsGreaterThan(10).Because("a positive control: the mix produces stragglers");
    await Assert.That(dropped).IsGreaterThan(5).Because("a positive control: the screen flags events the replay does not move");
    await Assert.That(inverted).IsGreaterThan(10).Because("a positive control: many newcomers' sequences run against their versions");
  }

  /// <summary>
  /// The hot path for an event the filter does not flag is unchanged (#3165): one receipt of a newcomer after every applied
  /// event of a 60-event stream reads, row for row, what it read under 1355's definition. A flagged one that the order does
  /// not move (under rule 2, its sequence runs against its version) is no longer declared, and the confirmation reads the
  /// stream's received events once and each one's origin by its key.
  /// </summary>
  [Test]
  public async Task AnUnflaggedReceipt_ReadsWhatItReadBeforeTheConfirmation_AndAFlaggedOneReadsTheStreamOnceAsync() {
    await using var s = await _scenarioAsync();
    await s.RuleTwoAsync();
    // One applied event without a version (the lowest id), so the marks' exact rule 2 test does not apply and the screen
    // judges by the sequences too, as in the issue's case.
    var unversioned = await s.ReceiveAsync(s.Id(0), s.OriginA, 3, (long?)null);
    await s.CompleteAsync(last: unversioned, applied: [unversioned]);
    for (var i = 1; i <= 60; i++) {
      var stored = await s.ReceiveAsync(s.Id(i), s.OriginA, i * 10L, i);
      await s.CompleteAsync(last: stored, applied: [stored]);
    }
    var unflagged = await s.LeaseForEmitAsync(s.Id(70), s.OriginA, 700, 70);
    // The first measurement in a fresh schema reads differently from every later one; it is taken and discarded.
    _ = await s.MeasureEmitAsync(unflagged, CONFIRMING_DEFINITION);
    var (beforeRows, beforeDeclared) = await s.MeasureEmitAsync(unflagged, SCREEN_DEFINITION);
    var (afterRows, afterDeclared) = await s.MeasureEmitAsync(unflagged, CONFIRMING_DEFINITION);
    // Stored for good, so the flagged one below is not held behind it in the inbox.
    await s.EmitAsync(unflagged);
    await s.CompleteAsync(last: s.Id(70), applied: [s.Id(70)]);
    // Inverted sequences: flagged by the screen (sequence 5 is below the applied 700), not moved by the order (version 71).
    var flagged = await s.LeaseForEmitAsync(s.Id(71), s.OriginA, 5, 71);
    _ = await s.MeasureEmitAsync(flagged, CONFIRMING_DEFINITION);
    var (screenedRows, screenedDeclared) = await s.MeasureEmitAsync(flagged, SCREEN_DEFINITION);
    var (confirmedRows, confirmedDeclared) = await s.MeasureEmitAsync(flagged, CONFIRMING_DEFINITION);
    Console.WriteLine($"unflagged under 1355: {beforeRows}\nunflagged under 1431: {afterRows}\n"
      + $"flagged under 1355: {screenedRows} (declared {screenedDeclared})\nflagged under 1431: {confirmedRows} (declared {confirmedDeclared})");

    await Assert.That(afterRows.Total).IsEqualTo(beforeRows.Total)
      .Because($"an unflagged receipt reads exactly what it did: before {beforeRows}, after {afterRows}");
    await Assert.That(beforeDeclared || afterDeclared).IsFalse().Because("precondition: the newcomer is in order");
    await Assert.That(screenedDeclared).IsTrue().Because("positive control: the screen alone flags the inverted newcomer");
    await Assert.That(confirmedDeclared).IsFalse().Because("the order does not move it, so it is not declared");
    // 63 received events: the 60, the unversioned one and the two newcomers. The associations are a configuration table,
    // read once for the perspective's event types.
    var associations = await s.CountAsync("SELECT count(*) FROM wh_message_associations");
    long added(string relation) => _rowsOf(confirmedRows, relation) - _rowsOf(screenedRows, relation);
    await Assert.That(added("wh_event_store")).IsGreaterThan(0).And.IsLessThanOrEqualTo(3 * 63)
      .Because($"the order reads the stream's received events once, and the origin and the cursor's event by key: {screenedRows}, then {confirmedRows}");
    await Assert.That(added("wh_message_associations")).IsLessThanOrEqualTo(associations)
      .Because("the perspective's event types are read once");
    await Assert.That(confirmedRows.Total - screenedRows.Total).IsLessThanOrEqualTo((3 * 63) + associations + 4)
      .Because($"nothing else is read: {screenedRows}, then {confirmedRows}");
  }

  private static long _rowsOf(RowsReadResult result, string relation) =>
    result.ByRelation.Where(r => r.Relation == relation).Sum(r => r.Rows);

  private sealed partial class Scenario {
    public async Task<long> CountAsync(string sql) => (long)(await _scalarAsync(sql))!;

    public async Task ExecuteAsync(string sql, Guid eventId) => await _execAsync(sql, ("e", eventId));

    /// <summary>
    /// Stores one delivery in the inbox and leases it to an instance of its own, ready for the store pass; returns the
    /// instance.
    /// </summary>
    public async Task<Guid> LeaseForEmitAsync(Guid eventId, Guid origin, long position, long version) {
      var instance = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
      var inbox = $$"""
        [{"MessageId": "{{eventId}}", "HandlerName": "H", "MessageType": "{{EVENT_TYPE}}", "EnvelopeType": "MessageEnvelope",
          "Envelope": {"p": {"Probe": 1}, "h": []}, "Metadata": {}, "Scope": null, "StreamId": "{{Stream}}", "IsEvent": true,
          "Flags": 0, "SourceServiceId": "{{origin}}", "SourceCommitSequence": {{position}}, "SourceStreamVersion": {{version}}}]
        """;
      await _execAsync("SELECT * FROM store_inbox_messages(@p::jsonb, @i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("p", inbox), ("i", instance));
      await _execAsync("UPDATE wh_inbox_state SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @e",
        ("i", instance), ("e", eventId));
      return instance;
    }

    /// <summary>Installs <paramref name="migration"/>'s definitions, as the migration does.</summary>
    public async Task InstallAsync(string migration) {
      var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
        $"Whizbang.Data.Postgres.Migrations.{migration}.sql") ?? throw new InvalidOperationException($"{migration} is not embedded");
      using var reader = new StreamReader(stream);
      await _execAsync(Whizbang.Data.Postgres.MigrationConstants.Apply(
        (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Whether 1355's screen alone flags a delivery: received under that definition in a transaction that is rolled back,
    /// so nothing of it stays.
    /// </summary>
    public async Task<bool> ScreenFlagsAsync(Guid eventId, Guid origin, long position, long? version) {
      await InstallAsync(SCREEN_DEFINITION);
      await using var transaction = await conn.BeginTransactionAsync();
      _ = await ReceiveAsync(eventId, origin, position, version);
      var flagged = (await FlagAsync()).Flag == REWIND_REQUIRED;
      await transaction.RollbackAsync();
      return flagged;
    }

    /// <summary>
    /// Installs <paramref name="migration"/>'s definition, then measures one store pass for <paramref name="instance"/>,
    /// rolled back, after a vacuum; and whether the pass declared a straggler.
    /// </summary>
    public async Task<(RowsReadResult Rows, bool Declared)> MeasureEmitAsync(Guid instance, string migration) {
      await InstallAsync(migration);
      await ClearFlagAsync();
      await _execAsync("VACUUM (ANALYZE)");
      var declared = false;
      var rows = await RowsRead.MeasureAsync(conn, async () => {
        await using (var cmd = new NpgsqlCommand("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", conn)) {
          cmd.Parameters.AddWithValue("i", instance);
          _ = await cmd.ExecuteScalarAsync();
        }
        declared = (await FlagAsync()).Flag == REWIND_REQUIRED;
      }, commit: false, CancellationToken.None);
      return (rows, declared);
    }

    /// <summary>Runs the store pass for <paramref name="instance"/> and keeps it, as the claim's pass does.</summary>
    public async Task EmitAsync(Guid instance) {
      await _execAsync("SELECT _emit_event_store_chain_for_inbox(@i, NOW() + INTERVAL '5 minutes', NOW(), 4)", ("i", instance));
      await _execAsync("SELECT stamp_pending_commit_sequences()");
    }
  }
}
