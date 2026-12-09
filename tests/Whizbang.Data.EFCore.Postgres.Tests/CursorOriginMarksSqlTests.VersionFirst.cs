// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2994: under stream order rule 2 two events of one origin that both carry an origin stream version are ordered by it,
/// whatever their commit sequences say. The receive chain's straggler test (migration 1201) and the rule that lets a
/// pending event below the cursor be applied without a rewind (<c>_wh_follows_origin_marks</c>, migration 1202) both read
/// the cursor's origin marks by that rule, and both are checked here against the replay itself
/// (<see cref="ReplayEventOrder"/>) over streams whose commit sequences are unrelated to their versions.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
public partial class CursorOriginMarksSqlTests {
  [Test]
  public async Task UnderRuleTwo_AnUpdateArrivingAfterItsCreatingEvent_IsNoStraggler_ThoughItsSequenceIsLowerAsync() {
    await using var s = await _scenarioAsync();
    await s.RuleTwoAsync();
    var created = await s.ReceiveAsync(s.Id(2), s.OriginA, 306_060, 1);
    await s.CompleteAsync(last: created, applied: [created]);

    _ = await s.ReceiveAsync(s.Id(1), s.OriginA, 298_355, 49);

    await Assert.That(await s.FlagAsync()).IsEqualTo((0, (Guid?)null))
      .Because("the update is origin version 49, after the creating event at version 1: applying it live is in order, "
        + "whatever the commit sequences stamped after the fact say");
  }

  [Test]
  public async Task UnderRuleOne_TheSameUpdate_IsDeclaredAStraggler_ByItsLowerSequenceAsync() {
    await using var s = await _scenarioAsync();
    var created = await s.ReceiveAsync(s.Id(2), s.OriginA, 306_060, 1);
    await s.CompleteAsync(last: created, applied: [created]);

    var update = await s.ReceiveAsync(s.Id(1), s.OriginA, 298_355, 49);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)update))
      .Because("rule 1 replays the update, the lower commit sequence, before the creating event");
  }

  [Test]
  public async Task UnderRuleTwo_ACreatingEventArrivingAfterItsUpdateWasApplied_IsDeclaredAStragglerAsync() {
    await using var s = await _scenarioAsync();
    await s.RuleTwoAsync();
    var update = await s.ReceiveAsync(s.Id(1), s.OriginA, 298_355, 49);
    await s.CompleteAsync(last: update, applied: [update]);

    var created = await s.ReceiveAsync(s.Id(2), s.OriginA, 306_060, 1);

    await Assert.That(await s.FlagAsync()).IsEqualTo((REWIND_REQUIRED, (Guid?)created))
      .Because("the creating event is origin version 1, before the applied update at version 49");
  }

  /// <summary>
  /// The perspective claim takes a stream's queued work by the stream version each row carries (migrations 922, 923),
  /// which is the version the receive chain stored the event at. So under rule 2 the claim hands the creating event to
  /// the perspective before the update, with no index and no query of its own to change.
  /// </summary>
  [Test]
  public async Task UnderRuleTwo_TheClaim_TakesTheCreatingEventBeforeItsUpdate_InTheOrderTheReceiveChainStoredThemAsync() {
    await using var s = await _scenarioAsync();
    await s.RuleTwoAsync();
    var created = await s.ReceiveAsync(s.Id(2), s.OriginA, 306_060, 1);
    var update = await s.ReceiveAsync(s.Id(1), s.OriginA, 298_355, 49);

    await Assert.That(await s.QueuedWorkInClaimOrderAsync()).IsEquivalentTo(new[] { created, update },
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(await s.ReplayOrderAsync(StreamOrderRule.VersionFirst)).IsEquivalentTo(new[] { created, update },
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the order the claim takes the work in is the order a replay folds it in");
  }

  /// <summary>
  /// The straggler test against the replay, by rule 2, over streams whose commit sequences are unrelated to their versions.
  /// Each event but the last is received and applied on its own; the last arrives late. A rewind the replay needs is never
  /// missed, and where every event carries both a version and a position the test declares exactly what the replay needs.
  /// </summary>
  [Test]
  public async Task UnderRuleTwo_TheMarks_DeclareWhenTheReplayNeedsIt_AndExactlyThatWhenEveryEventIsVersionedAsync() {
    var random = new Random(2994);
    int stragglers = 0, exact = 0, exactAgainstTheSequences = 0;
    var missed = new List<string>();
    for (var run = 0; run < 150; run++) {
      await using var s = await _scenarioAsync();
      if (run == 0) {
        await s.RuleTwoAsync();
      }
      var origins = random.Next(3) == 0 ? new[] { s.OriginA, s.OriginB } : [s.OriginA];
      var pure = run % 3 != 2;
      var count = random.Next(2, 6);
      var tails = Enumerable.Range(1, 9).OrderBy(_ => random.Next()).Take(count).ToArray();
      var positions = Enumerable.Range(1, count).OrderBy(_ => random.Next()).ToArray();
      var versions = Enumerable.Range(1, count).OrderBy(_ => random.Next()).ToArray();
      var events = tails.Select((tail, i) => (Id: s.Id(tail), Origin: origins[random.Next(origins.Length)],
        Position: pure || random.Next(4) > 0 ? positions[i] * 10L : 0L,
        Version: pure || random.Next(3) > 0 ? versions[i] : (long?)null)).ToArray();
      foreach (var (id, origin, position, version) in events[..^1]) {
        var stored = await s.ReceiveAsync(id, origin, position, version);
        await s.CompleteAsync(last: stored, applied: [stored]);
      }
      await s.ClearFlagAsync();
      var newcomer = events[^1];
      _ = await s.ReceiveAsync(newcomer.Id, newcomer.Origin, newcomer.Position, newcomer.Version);

      var declared = (await s.FlagAsync()).Flag == REWIND_REQUIRED;
      var order = await s.ReplayOrderAsync(StreamOrderRule.VersionFirst);
      var needed = events[..^1].Any(e => e.Origin == newcomer.Origin && order.IndexOf(e.Id) > order.IndexOf(newcomer.Id));
      var label = $"run {run}: {string.Join(", ", events.Select(e => $"{_idText(e.Id)[^1]}@{e.Position}v{e.Version}/{(e.Origin == s.OriginA ? "A" : "B")}"))}";
      if (pure) {
        await Assert.That(declared).IsEqualTo(needed).Because($"every event versioned and positioned: exactly the replay's need ({label})");
        exact++;
        var bySequence = await s.ReplayOrderAsync(StreamOrderRule.SequenceFirst);
        exactAgainstTheSequences += events[..^1].Any(e => e.Origin == newcomer.Origin && bySequence.IndexOf(e.Id) > bySequence.IndexOf(newcomer.Id)) != needed ? 1 : 0;
      } else if (needed && !declared) {
        missed.Add(label);
      }
      stragglers += needed ? 1 : 0;
    }
    await Assert.That(missed).IsEmpty().Because($"a needed rewind is never missed: {string.Join(" | ", missed.Take(5))}");
    await Assert.That(exact).IsGreaterThan(80);
    await Assert.That(exactAgainstTheSequences).IsGreaterThan(10)
      .Because("a positive control: in many of the exact runs rule 1's order, by the sequences, would have decided the other way");
    await Assert.That(stragglers).IsGreaterThan(20).Because("a positive control: the mix produces stragglers");
  }

  /// <summary>
  /// The rule that lets a pending event below the cursor be applied without a rewind, against the replay by rule 2, for
  /// every event of a random stream whose commit sequences are unrelated to its versions. It is sound: it never says an
  /// event follows when the replay puts it before an applied event of its origin, and an applied event never follows.
  /// Where every applied event of the origin is versioned and positioned, it says so for every versioned event that does.
  /// </summary>
  [Test]
  public async Task TheFollowsRule_UnderRuleTwo_AgreesWithTheReplay_ForEveryPendingEventOfTheCursorsOriginAsync() {
    var rng = new Random(29940);
    var (judged, followed, pureFollowed, pureConservative) = (0, 0, 0, 0);
    var unsound = new List<string>();
    for (var run = 0; run < 200; run++) {
      await using var s = await _scenarioAsync();
      if (run == 0) {
        await s.RuleTwoAsync();
      }
      var pure = run % 3 != 2;
      var count = rng.Next(3, 7);
      var tails = Enumerable.Range(1, 9).OrderBy(_ => rng.Next()).Take(count).ToArray();
      var positions = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var versions = Enumerable.Range(1, count).OrderBy(_ => rng.Next()).ToArray();
      var events = Enumerable.Range(0, count).Select(i => (Id: s.Id(tails[i]),
        Origin: rng.Next(4) == 0 ? s.OriginB : s.OriginA,
        Position: pure || rng.Next(4) > 0 ? positions[i] * 10L : 0L,
        Version: pure || rng.Next(3) > 0 ? versions[i] : (long?)null)).ToArray();
      foreach (var e in events.OrderBy(_ => rng.Next())) {
        _ = await s.ReceiveAsync(e.Id, e.Origin, e.Position, e.Version);
      }
      var appliedEvents = events.Where(_ => rng.Next(2) == 0).ToArray();
      if (appliedEvents.Length == 0) {
        appliedEvents = [events[rng.Next(count)]];
      }
      await s.ReportAsync(last: appliedEvents[^1].Id, applied: [.. appliedEvents.Select(e => e.Id)]);

      var order = await s.ReplayOrderAsync(StreamOrderRule.VersionFirst);
      foreach (var e in events) {
        var isApplied = appliedEvents.Any(a => a.Id == e.Id);
        var expected = !isApplied && appliedEvents.Where(a => a.Origin == e.Origin).All(a => order.IndexOf(a.Id) < order.IndexOf(e.Id));
        var follows = await s.FollowsAsync(e.Id);
        if (follows && !expected) {
          unsound.Add($"run {run}: {string.Join(", ", events.Select(x => $"{_idText(x.Id)[^1]}@{x.Position}/v{x.Version}/{(x.Origin == s.OriginA ? "A" : "B")}{(appliedEvents.Any(a => a.Id == x.Id) ? "*" : "")}"))}; judged {_idText(e.Id)[^1]}");
        }
        judged++;
        followed += expected ? 1 : 0;
        // Where the origin's applied events exist and are all versioned and positioned, the marks prove every follow.
        if (pure && expected && appliedEvents.Any(a => a.Origin == e.Origin)) {
          pureFollowed++;
          pureConservative += follows ? 0 : 1;
        }
      }
    }
    await Assert.That(unsound).IsEmpty()
      .Because($"the rule never says an event follows when the replay puts it before an applied event of its origin: {string.Join(" | ", unsound.Take(5))}");
    await Assert.That(pureConservative).IsEqualTo(0)
      .Because($"where every event is versioned and positioned it says so for every event that follows ({pureConservative} of {pureFollowed} judged not to)");
    await Assert.That(pureFollowed).IsGreaterThan(20).Because("a positive control: the mix produces events that follow");
    await Assert.That(judged - followed).IsGreaterThan(50).Because("and events that do not");
  }

  private sealed partial class Scenario {
    /// <summary>The stream's queued perspective work in the order the claim takes it: the stream version each row carries.</summary>
    public async Task<List<Guid>> QueuedWorkInClaimOrderAsync() {
      var ids = new List<Guid>();
      await using var cmd = new Npgsql.NpgsqlCommand(
        "SELECT event_id FROM wh_perspective_events WHERE stream_id = @s AND perspective_name = @p AND processed_at IS NULL ORDER BY stream_version",
        conn);
      cmd.Parameters.AddWithValue("s", Stream);
      cmd.Parameters.AddWithValue("p", PERSPECTIVE);
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        ids.Add(r.GetGuid(0));
      }
      return ids;
    }

    /// <summary>Puts stream order rule 2 in force, as the gate's latch does (migration 1200).</summary>
    public Task RuleTwoAsync() => _execAsync(
      "INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('stream_order_rule', '2', 'integer') ON CONFLICT DO NOTHING");
  }
}
