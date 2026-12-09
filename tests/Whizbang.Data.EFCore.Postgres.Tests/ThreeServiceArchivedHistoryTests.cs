// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2961: history that lives only in an archive, on either side of a pair (<see cref="ThreeServiceHarness"/>, A and C).
/// The ceiling a windowed answer is capped at (the settled head) and the window's fold must both still count what a cut
/// removed, and an empty answer is never taken as a full match while the origin announced history in the window.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1090_ArchivedHistoryStillSettlesItsWindow.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ThreeServiceArchivedHistoryTests : EFCoreTestBase {
  private const string TYPE = "ThreeService.Contracts.CaseOpened, ThreeService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int EVENTS = 30;

  /// <summary>
  /// The consumer's twin of #2961: C archives its own copy of a stream whole before its seal for A reached it (its cut
  /// gate off), while A keeps the stream live. C's fold of the window must still count its copy, as A's answer counts
  /// the stream, so the two agree, C's seal passes the stream, and A is never asked to resend what C chose to archive.
  /// </summary>
  [Test]
  public async Task AConsumerThatArchivedItsCopyBeforeSealing_AgreesWithTheOrigin_AndIsNotSentItAgainAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.WriteAndDeliverAsync(h.A, [h.C], _events(stream, EVENTS));
    var last = await ThreeServiceHarness.CountAsync(h.A.Store,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));
    await h.CheckpointAsync(h.A, h.C);
    await ThreeServiceHarness.ExecuteAsync(h.C.Store, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      """);
    await ThreeServiceHarness.ExecuteAsync(h.C.Store, "SELECT * FROM wh_archive_stream(@s, NULL, 'test://consumer-archive')", ("s", stream));
    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", stream))).IsEqualTo(0L).Because("precondition: C archived its copy whole");

    for (var cycle = 0; cycle < 3; cycle++) {
      await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
    }

    var ledger = await ThreeServiceHarness.LedgerAsync(h.C);
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.A)).IsEmpty()
      .Because($"C holds the whole stream, archived; nothing of it is missing; C's ledger: {ledger}");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.A)).IsGreaterThan(last)
      .Because($"both sides count the same stream, so C's seal for A passes it; C's ledger: {ledger}");
  }

  /// <summary>
  /// An origin that answers "nothing settled above" a window while its own checkpoint announced history in that window
  /// (here: events written moments ago, not settled yet; also an origin on a release before #2961 whose history lives
  /// only in an archive) has not shown the window matches. C, which holds nothing of A above its seal, must not remember
  /// a full match, or its audit skips A until the bound comes round while it misses everything A announced.
  /// </summary>
  [Test]
  public async Task AnEmptyAnswerBelowAnAnnouncedHead_IsNotRememberedAsAFullMatchAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    var ids = await h.WriteAsync(h.A, _events((Guid)TrackedGuid.New(), 3));
    await h.PublishAsync(h.A, ids);
    // Not settled yet at A: written "now" as far as the settle window is concerned.
    await ThreeServiceHarness.ExecuteAsync(h.A.Store,
      "UPDATE wh_event_store SET created_at = NOW() + INTERVAL '1 day' WHERE event_id = ANY(@ids)", ("ids", ids));
    await h.CheckpointAsync(h.A, h.C);
    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store,
      "SELECT COALESCE(MAX(last_commit_sequence), 0) FROM wh_integrity_known_origins WHERE origin_service_id = @o", ("o", h.A.Id)))
      .IsGreaterThan(0L).Because("precondition: A announced the history to C");

    await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(h.A.PublishedOf<Whizbang.Core.Messaging.IntegrityManifest>().Select(m => m.NothingSettledAbove))
      .IsEquivalentTo([true]).Because("precondition: A answered that nothing above the window's start is settled");
    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store,
      "SELECT COUNT(*) FROM wh_integrity_seals WHERE origin_service_id = @o AND match_sealed_through IS NOT NULL", ("o", h.A.Id)))
      .IsEqualTo(0L).Because("an empty answer below a head A announced is no evidence the window matches");
  }

  /// <summary>
  /// The control: an origin that announced nothing at or above the window's start, and answers that nothing above it is
  /// settled, has shown the window matches, and C remembers it as before (#2349), so its audits skip the idle origin.
  /// </summary>
  [Test]
  public async Task AnEmptyAnswerAboveEverythingAnnounced_IsStillRememberedAsAFullMatchAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    await h.WriteAndDeliverAsync(h.A, [h.C], _events((Guid)TrackedGuid.New(), 3));
    await h.CheckpointAsync(h.A, h.C);
    await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
    var seal = await ThreeServiceHarness.SealAsync(h.C, h.A);
    await Assert.That(seal).IsGreaterThan(0L).Because("precondition: the first audit matched and sealed the stream");

    await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(h.A.PublishedOf<Whizbang.Core.Messaging.IntegrityManifest>()[^1].NothingSettledAbove).IsTrue()
      .Because("precondition: the second answer said nothing above the seal is settled");
    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store,
      "SELECT COALESCE(MAX(match_sealed_through), -1) FROM wh_integrity_seals WHERE origin_service_id = @o", ("o", h.A.Id)))
      .IsEqualTo(seal).Because("A announced nothing at or above the seal, so the empty answer is a full match, remembered");
  }

  /// <summary>
  /// The control with no checkpoint recorded at all: C has heard nothing of A's head, so an empty answer above its seal
  /// is remembered as a full match, as before (#2349).
  /// </summary>
  [Test]
  public async Task AnEmptyAnswerFromAnOriginWhoseHeadWasNeverRecorded_IsStillRememberedAsAFullMatchAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    await h.WriteAndDeliverAsync(h.A, [h.C], _events((Guid)TrackedGuid.New(), 3));
    await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
    var seal = await ThreeServiceHarness.SealAsync(h.C, h.A);
    await Assert.That(seal).IsGreaterThan(0L).Because("precondition: the first audit matched and sealed the stream");
    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store,
      "SELECT COUNT(*) FROM wh_integrity_known_origins WHERE origin_service_id = @o AND last_commit_sequence IS NOT NULL", ("o", h.A.Id)))
      .IsEqualTo(0L).Because("precondition: no checkpoint of A's was recorded at C");

    await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(h.A.PublishedOf<Whizbang.Core.Messaging.IntegrityManifest>()[^1].NothingSettledAbove).IsTrue();
    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store,
      "SELECT COALESCE(MAX(match_sealed_through), -1) FROM wh_integrity_seals WHERE origin_service_id = @o", ("o", h.A.Id)))
      .IsEqualTo(seal).Because("nothing A announced reaches the window, so the empty answer is a full match, remembered");
  }

  private static ThreeServiceEmit[] _events(Guid stream, int count) =>
    [.. Enumerable.Range(0, count).Select(_ => new ThreeServiceEmit(stream, TYPE, PAYLOAD))];
}
