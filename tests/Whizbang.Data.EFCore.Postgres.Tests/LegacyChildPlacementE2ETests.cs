// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2962, end to end over two real Postgres stores and the real integrity receptors (<see cref="TwoServiceHarness"/>): a
/// receiver holds a composite's child under the id it derived before #2266, hashing its own build's rendering of the type at
/// a contract version neither side renders now. The origin stored the child under an id of its own whose first hop names the
/// inbound command, and never stored the composite. The origin answered the id unknown until the receiver stopped asking but
/// once a day; the next daily ask carries the type the receiver stores the event under, and the origin places it.
/// </summary>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class LegacyChildPlacementE2ETests : EFCoreTestBase {
  private const string DURABLE = "TwoService.Contracts.OrderPlaced, TwoService.Contracts";
  private const string OLDER_BUILD = "TwoService.Contracts.OrderPlaced, TwoService.Contracts, Version=1.65.0.0, Culture=neutral, PublicKeyToken=null";
  private const string PAYLOAD = """{"k":"v"}""";

  [Test]
  public async Task AChildHeldUnderItsPre2266Id_AnsweredUnknownThreeTimes_IsPlacedOnTheNextDailyAskAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var command = (Guid)TrackedGuid.New();
    var composite = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var copy = (await h.EmitAsync(new TwoServiceEmit(stream, DURABLE, 0, null, PAYLOAD, CompositeChildIdentity.ForChild(composite, 0, DURABLE))))[0];
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('ca', @command::text)))
      WHERE event_id = @id
      """, ("id", copy), ("command", command));
    await TwoServiceHarness.ExecuteAsync(h.Origin, "UPDATE wh_legacy_child_id_boundary SET written_before = NOW()");
    var held = _legacy(composite, 0, OLDER_BUILD);
    await Assert.That((await h.DeliverUnderAsync(copy, held, withSequence: false)).Single()).IsEqualTo(held);
    await h.CheckpointAsync();
    // Answered unknown three times, the last more than a day ago: the daily re-ask is due.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers)
      VALUES (@id, @origin, NOW() - INTERVAL '2 days', 3)
      """, ("id", held), ("origin", h.OriginId));

    var cycle = await h.RunConsumerPositionFillAsync();

    await Assert.That(cycle.Requested).IsEqualTo(1L);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COALESCE(origin_commit_sequence, -1) FROM wh_event_store WHERE event_id = @id", ("id", held)))
      .IsEqualTo(await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", copy)))
      .Because("the origin placed the held id at its own copy of the child, and the receiver filled that position");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_origin_position_unknown WHERE event_id = @id", ("id", held))).IsEqualTo(0L)
      .Because("a positioned event is no longer one its origin cannot place");
  }

  // The pre-#2266 layout: the composite's first 80 bits, the ordinal, and SHA-256 over the name exactly as the receiver wrote it.
  private static Guid _legacy(Guid composite, int ordinal, string name) {
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"whizbang.composite-child.v2\n{composite:N}\n{ordinal}\n{name}"));
    var id = new byte[16];
    composite.TryWriteBytes(id, bigEndian: true, out _);
    id[6] = (byte)(0x70 | (id[6] & 0x0F));
    id[8] = (byte)(0x80 | (id[8] & 0x3F));
    id[10] = (byte)(ordinal >> 4);
    id[11] = (byte)(((ordinal & 0x0F) << 4) | (hash[0] & 0x0F));
    Array.Copy(hash, 1, id, 12, 4);
    return new Guid(id, bigEndian: true);
  }
}
