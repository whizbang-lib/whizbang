// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2865: before rule semantics 4 a reap could hand a superseding key's place to a copy of another lane, so a copy can
/// sit at a place taken from another lane's positions. The upgrade cannot tell such a place from one inherited within the
/// lane. Across two services (<see cref="TwoServiceHarness"/>), the audit, repair and maintenance cycle must still bring
/// the pair to clean: the origin answers where it counts the key (990), and the copy moves there.
/// </summary>
/// <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceInheritedPlaceTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.OrderPlaced, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int SUPERSEDING = 128;

  [Test]
  public async Task ACopyAtAPlaceInheritedFromAnotherLane_IsBroughtToCleanByTheAuditAndRepairAsync() {
    // Narrow windows, so the place it inherited and its own lie in different windows, as they do in a deployed history.
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE],
      configure: o => o.MaxAuditWindowSequences = 2);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, SUPERSEDING, "k-1", PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD));
    await h.DeliverAsync(ids);
    await h.CheckpointAsync();
    // The seed: the key's copy here counts at a place a pre-4 reap handed it from another lane's positions.
    var own = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT origin_commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", ids[0]));
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_event_store SET supersede_slot_at = @at, supersede_slot_type = event_type WHERE event_id = @id",
      ("at", own + 2), ("id", ids[0]));
    _ = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM _wh_heal_stream_digests(NULL, INTERVAL '0 seconds', false)");

    for (var cycle = 0; cycle < 8; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.AuditAsync(TwoServiceAudit.Streams, TYPE);
      // The maintenance cycle: its position fill also asks the origin for the places it has not confirmed (990).
      _ = await h.RunConsumerPositionFillAsync();
    }
    var head = await TwoServiceHarness.CountAsync(h.Origin, "SELECT MAX(commit_sequence) FROM wh_event_store");

    await Assert.That(await h.SealAsync()).IsGreaterThan(head).Because("the pair converges: every window is proven");
    var before = h.Tally();
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);
    await Assert.That(h.Tally()).IsEqualTo(before).Because("clean: a further audit finds nothing to report or repair");
  }

  /// <summary>
  /// #2865: a newer copy of a key a cut carried, stored before migration 989 recorded carried keys, is counted a second
  /// time: the lane's digest misses the key's slot (two equal slots cancel) while its count is one more than the origin's.
  /// The stream-level compare recognizes exactly that and records the carried key (991), and the pair converges to clean.
  /// </summary>
  [Test]
  public async Task ANewerCopyCountedTwiceBeforeCarriedKeysWereRecorded_IsBroughtToCleanByTheAuditAsync() {
    // Narrow windows, and a walk long enough to reach the origin's head in them (its positions run past 100).
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE],
      configure: o => {
        o.MaxAuditWindowSequences = 2;
        o.MaxAuditWindowsPerAudit = 200;
      });
    var stream = (Guid)TrackedGuid.New();
    var first = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, SUPERSEDING, "k-1", PAYLOAD),
      new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD));
    await h.DeliverAsync(first);
    // A cut removes only history whose window is sealed (the cut gate): the consumer's epochs close first.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '2', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours'");
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "SELECT close_digest_epochs(NOW(), 0, 1000)");
    // The consumer archives the copy (its lane's last), carrying the key; then, as before 989, forgets that it did.
    var version = await TwoServiceHarness.CountAsync(h.Consumer, "SELECT version FROM wh_event_store WHERE event_id = @id", ("id", first[0]));
    _ = await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_archive_stream(@s, @v, 'test://archive') WHERE archive_status = 'archived'", ("s", stream), ("v", version));
    await TwoServiceHarness.ExecuteAsync(h.Consumer, "DELETE FROM wh_carried_slots");
    var newer = await h.EmitAsync(new TwoServiceEmit(stream, TYPE, SUPERSEDING, "k-1", PAYLOAD),
      new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD));
    await h.DeliverAsync(newer);
    await h.CheckpointAsync();
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COALESCE(SUM(event_count), 0) FROM wh_stream_digests WHERE stream_id = @s", ("s", stream))).IsEqualTo(3L)
      .Because("precondition: the key is counted twice, by the carried copy and the newer one, beside the plain event");

    for (var cycle = 0; cycle < 8; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.AuditAsync(TwoServiceAudit.Streams, TYPE);
      _ = await h.RunConsumerPositionFillAsync();
    }
    var head = await TwoServiceHarness.CountAsync(h.Origin, "SELECT MAX(commit_sequence) FROM wh_event_store");

    await Assert.That(await h.SealAsync()).IsGreaterThan(head).Because("the pair converges: every window is proven");
    var before = h.Tally();
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);
    await Assert.That(h.Tally()).IsEqualTo(before).Because("clean: a further audit finds nothing to report or repair");
  }
}
