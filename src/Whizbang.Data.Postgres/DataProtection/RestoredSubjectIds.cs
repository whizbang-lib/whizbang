// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Names a restored stream's subjects again (#2980): each restored protected event whose row carries no
/// <c>subject_ids</c> gets the subject ids its payload names, read as the write path reads them, so the erasure cascade
/// reaches a stream that came back from the archive. Both archive stores call it as their restore completes. A copy that
/// gave up its body to a newer copy of its key (#2435) has no payload to read a subject from and is left as it is: the
/// newest whole copy of its key, in the same stream, names the subject.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs:ARestoredArchivedStream_NamesItsSubjectsAgain_SoTheCascadeReachesItAsync</tests>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/SupersededMarkerProtectionTests.cs:Fill_OnARestoredStreamWithAConvertedCopy_NamesTheWholeCopysSubjects_AndLeavesTheMarkerAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only the schema prefix is formatted in, quoted by the caller; every value is a bound parameter.")]
internal static class RestoredSubjectIds {
  /// <summary>Fills the subjects of <paramref name="streamId"/>'s protected events that carry none; returns how many.</summary>
  internal static async Task<int> FillAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string prefix, Guid streamId, CancellationToken cancellationToken) {
    List<Type> protectedEvents = [.. ProtectedTypes.Types().Where(static t => !ProtectedTypes.IsDocument(t))];
    var lookup = EventTypeMatchingHelper.BuildTypeLookup(protectedEvents);
    List<(Guid EventId, Guid[] Subjects)> named = [];
    await using (var read = new WhizbangNpgsqlCommand($"""
        SELECT es.event_id, es.event_type, eb.event_data::text
        FROM {prefix}wh_event_store es JOIN {prefix}wh_event_body eb ON eb.event_id = es.event_id
        WHERE es.stream_id = $1 AND es.subject_ids IS NULL AND eb.event_data IS NOT NULL
        """, connection, transaction)) {
      read.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = streamId });
      await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        if (EventTypeMatchingHelper.TryResolveType(lookup, reader.GetString(1), out var type)) {
          using var payload = JsonDocument.Parse(reader.GetString(2));
          Guid[] subjects = [.. ProtectedTypes.SubjectIdsOf(type, payload.RootElement).Distinct()];
          if (subjects.Length > 0) {
            named.Add((reader.GetGuid(0), subjects));
          }
        }
      }
    }
    foreach (var (eventId, subjects) in named) {
      await using var write = new WhizbangNpgsqlCommand(
        $"UPDATE {prefix}wh_event_store SET subject_ids = $2 WHERE event_id = $1", connection, transaction);
      write.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = eventId });
      write.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = subjects });
      await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return named.Count;
  }
}
