// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// A protected event type that is also superseding (#2435). A copy that gave up its body to a newer copy of its key holds
/// no protected content: nothing of it can be re-sealed and no subject can be read from it, and the newest whole copy of
/// its key carries both. The reads that walk protected bodies pass over it rather than fail on its missing content.
/// </summary>
/// <docs>fundamentals/events/body-locator#protected-events</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/RestoredSubjectIds.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class SupersededMarkerProtectionTests {
  private const int SUPERSEDING = 128;
  private static readonly string _type = TypeNameFormatter.Format(typeof(MemberRegistered));

  [Test]
  [Timeout(180_000)]
  public async Task ReadEvents_OfASubjectWithAConvertedCopy_ReturnsTheWholeCopy_AndPassesOverTheMarkerAsync(CancellationToken cancellationToken) {
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var member = (Guid)TrackedGuid.New();
    await using var connection = await _openAsync(databases, cancellationToken);
    var (older, newer) = await _convertedPairAsync(connection, member, cancellationToken);
    await _executeAsync(connection, "UPDATE wh_event_store SET subject_ids = ARRAY[@m]::uuid[] WHERE stream_id = @m", cancellationToken, ("m", member));
    var store = new PostgresSubjectErasureStore(_opener(databases.ConnectionString), "public");

    var documents = await store.ReadEventsAsync([member], cancellationToken);

    await Assert.That(documents.Select(d => d.Id.Id)).IsEquivalentTo([newer])
      .Because("a converted copy has no content to re-seal: the newest whole copy of its key carries the subject's data");
    await Assert.That(documents.Single().Json).Contains(member.ToString());
    await Assert.That(documents.Select(d => d.Id.Id)).DoesNotContain(older);
  }

  [Test]
  [Timeout(180_000)]
  public async Task Fill_OnARestoredStreamWithAConvertedCopy_NamesTheWholeCopysSubjects_AndLeavesTheMarkerAsync(CancellationToken cancellationToken) {
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var member = (Guid)TrackedGuid.New();
    await using var connection = await _openAsync(databases, cancellationToken);
    var (older, newer) = await _convertedPairAsync(connection, member, cancellationToken);
    // As a restore leaves events whose metadata named no subject: the store reads them from the payload.
    await _executeAsync(connection, "UPDATE wh_event_store SET subject_ids = NULL WHERE stream_id = @m", cancellationToken, ("m", member));

    await RestoredSubjectIds.FillAsync(connection, null, string.Empty, member, cancellationToken);

    await Assert.That(await _subjectsAsync(connection, newer, cancellationToken)).IsEquivalentTo([member])
      .Because("the whole copy names its subject, so the erasure cascade reaches the stream");
    await Assert.That(await _subjectsAsync(connection, older, cancellationToken)).IsNull()
      .Because("a converted copy has no payload to read a subject from, and holds nothing of the subject's to erase");
  }

  // Two copies of one key of the protected type, the older converted by the reaper under EnvelopeOnly.
  private static async Task<(Guid Older, Guid Newer)> _convertedPairAsync(NpgsqlConnection connection, Guid member, CancellationToken ct) {
    var older = await _appendAsync(connection, member, ct);
    var newer = await _appendAsync(connection, member, ct);
    await _executeAsync(connection, "INSERT INTO wh_supersede_layouts (event_type, layout) VALUES (@t, 3)", ct, ("t", _type));
    await _executeAsync(connection, "SELECT stamp_pending_commit_sequences(1000)", ct);
    await using (var reap = new NpgsqlCommand("SELECT rows_affected FROM wh_reap_superseded_events(5000)", connection)) {
      await Assert.That(Convert.ToInt64(await reap.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(1L)
        .Because("precondition: the older copy is converted");
    }
    return (older, newer);
  }

  private static async Task<Guid> _appendAsync(NpgsqlConnection connection, Guid member, CancellationToken ct) {
    var id = (Guid)TrackedGuid.New();
    // The subject id under both casings a serializer may write it with; the protected members are left out.
    var payload = $$"""{"MemberId":"{{member}}","memberId":"{{member}}","Region":"north"}""";
    var metadata = $$"""{"MessageId":"{{id}}","Hops":[],"sk":""}""";
    await _executeAsync(connection,
      "SELECT wh_append_event(@id, @s, @s, split_part(@t, ',', 1), @t, @p::jsonb, @m::jsonb, NULL, NOW(), @f)", ct,
      ("id", id), ("s", member), ("t", _type), ("p", payload), ("m", metadata), ("f", SUPERSEDING));
    return id;
  }

  private static async Task<Guid[]?> _subjectsAsync(NpgsqlConnection connection, Guid eventId, CancellationToken ct) {
    await using var command = new NpgsqlCommand("SELECT subject_ids FROM wh_event_store WHERE event_id = @e", connection);
    command.Parameters.AddWithValue("e", eventId);
    return await command.ExecuteScalarAsync(ct) as Guid[];
  }

  private static async Task _executeAsync(NpgsqlConnection connection, string sql, CancellationToken ct, params (string Name, object Value)[] parameters) {
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) {
      // Drained: run for its effect, every row read so a failure surfaces.
    }
  }

  private static async Task<NpgsqlConnection> _openAsync(ProtectedDrainDatabases databases, CancellationToken ct) =>
    await _opener(databases.ConnectionString)(ct);

  private static Func<CancellationToken, ValueTask<NpgsqlConnection>> _opener(string connectionString) => async ct => {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    return connection;
  };
}
