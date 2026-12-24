// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3293, across two services (<see cref="TwoServiceHarness"/>): an origin's sealed epoch holds more (tenant, type) buckets
/// than one manifest chunk carries (<c>MaxDigestsPerManifest</c>). The origin shortens a type-level window only to an epoch
/// boundary, so the epoch's answer goes out in several chunks, and the consumer certified only a one-chunk answer: its seal
/// stopped at the epoch's start for good, with no stop, pin or log line saying why.
/// </summary>
/// <remarks>
/// <para>
/// Design choice (chunk assembly keyed by the answer, not a split by type subsets): every chunk of such an answer names the
/// answer (<c>AnswerId</c>), its place in it and the count, and the consumer certifies the window once every chunk of that
/// one answer matched, recorded in its store so any instance may compare any chunk. It is the simpler of the two shapes
/// the issue offered: the origin and the window stay as they are, the consumer keeps no plan of type subsets, and a type
/// with more tenants than one chunk holds is covered too. It is safe on a rolling deploy: an origin that predates it names
/// no answer and a consumer that predates it ignores the fields, so either way the window is certified only from one chunk,
/// as before.
/// </para>
/// <para>
/// The control is an epoch under the bound, which seals as it always did.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1640_AnAnswerInSeveralChunksIsAssembled.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceChunkedEpochTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.ShiftPublished, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int MAX_DIGESTS = 3;

  [Test]
  public async Task AnEpochHoldingMoreBucketsThanOneChunk_IsCertifiedFromItsChunks_AndTheSealPassesItAsync() {
    await using var h = await _harnessAsync(MAX_DIGESTS);
    var (last, _) = await _historyAsync(h, tenantsInTheFirstEpoch: 8);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(await h.SealAsync()).IsGreaterThan(last)
      .Because("every chunk of the first epoch's answer matched, so the epoch is certified and the walk goes on past it; " +
               $"stops: {await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_seal_stops")}");
    await Assert.That(await _stopAsync(h)).IsNull().Because("nothing stops a seal that passed the epoch");
  }

  [Test]
  public async Task AnEpochUnderTheBound_SealsInOneChunk_AsBeforeAsync() {
    await using var h = await _harnessAsync(maxDigests: 50);
    var (last, _) = await _historyAsync(h, tenantsInTheFirstEpoch: 8);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(await h.SealAsync()).IsGreaterThan(last).Because("control: an answer in one chunk seals, as it always did");
  }

  [Test]
  public async Task AnOriginThatPredatesAssembly_LeavesTheSealAtTheEpoch_AndTheStopSaysWhyAsync() {
    await using var h = await _harnessAsync(MAX_DIGESTS);
    h.OriginPredatesChunkAssembly = true;
    var (_, epochEnd) = await _historyAsync(h, tenantsInTheFirstEpoch: 8);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(await h.SealAsync()).IsEqualTo(0L)
      .Because("mixed versions: chunks that name no answer cannot be assembled, so the window is certified from one chunk only, as before");
    await Assert.That(await _stopAsync(h)).IsEqualTo((IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK, 0L, epochEnd))
      .Because("the seal stop names the real cause and the epoch it stands at, where before nothing was recorded");
  }

  [Test]
  public async Task AChunkThatGenuinelyDiffers_KeepsTheEpochUncertified_UntilItIsRepairedAsync() {
    await using var h = await _harnessAsync(MAX_DIGESTS);
    var (last, _) = await _historyAsync(h, tenantsInTheFirstEpoch: 8, lostTenant: 5);

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
    var sealAfterTheLoss = await h.SealAsync();
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(sealAfterTheLoss).IsEqualTo(0L)
      .Because("one chunk did not match: the answer is never complete, so the epoch is not certified though the other chunks matched");
    await Assert.That(await h.SealAsync()).IsGreaterThan(last)
      .Because("the drill-down repaired the lost event, and the next answer's chunks all match");
  }

  private async Task<TwoServiceHarness> _harnessAsync(int maxDigests) =>
    await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE],
      configure: o => o.MaxDigestsPerManifest = maxDigests);

  /// <summary>
  /// The origin's history: one event per tenant (one (tenant, type) bucket each), sealed into the first epoch, whose width
  /// is set to end just past them, then a few events of one tenant above it so it closes; all delivered to the consumer but
  /// the lost tenant's, and the consumer told the origin's head. Returns the last position emitted and the epoch's end.
  /// </summary>
  private static async Task<(long Last, long EpochEnd)> _historyAsync(TwoServiceHarness h, int tenantsInTheFirstEpoch, int? lostTenant = null) {
    var first = new List<Guid>();
    for (var t = 0; t < tenantsInTheFirstEpoch; t++) {
      first.AddRange(await h.EmitAsync(new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD, Tenant: $"tenant-{t}")));
    }
    var epochEnd = 1 + await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", first.ToArray()));
    var stream = (Guid)TrackedGuid.New();
    var filler = await h.EmitAsync([.. Enumerable.Range(0, 3).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    var lost = lostTenant is int l ? first[l] : (Guid?)null;
    await h.DeliverAsync([.. first.Where(id => id != lost), .. filler]);
    await TwoServiceHarness.ExecuteAsync(h.Origin, $"""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '{epochEnd}', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
      SELECT close_digest_epochs(NOW(), 0, 1000);
      """);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT COUNT(DISTINCT scope_tenant) FROM wh_digest_epochs WHERE epoch_id = 0")).IsGreaterThan((long)MAX_DIGESTS)
      .Because("precondition: the first sealed epoch holds more buckets than one chunk carries");
    await h.CheckpointAsync();
    var last = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", (Guid[])[.. first, .. filler]));
    return (last, epochEnd);
  }

  private static async Task<(string Reason, long From, long Until)?> _stopAsync(TwoServiceHarness h) {
    await using var conn = new Npgsql.NpgsqlConnection(h.Consumer.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT reason, stop_from, stop_until FROM wh_integrity_seal_stops WHERE origin_service_id = @o AND reason IS NOT NULL";
    cmd.Parameters.AddWithValue("o", h.OriginId);
    await using var reader = await cmd.ExecuteReaderAsync();
    return await reader.ReadAsync() ? (reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)) : null;
  }
}
