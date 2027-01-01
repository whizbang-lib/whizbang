// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2949: a schedule occurrence claimed before #2599 carries the id its claim minted then,
/// <c>md5(schedule_id:occurrence)::uuid</c>, which is a UUIDv7 one time in sixteen. Dispatch refuses any other version
/// (<see cref="MessageId"/> is strict), so the drain dead-lettered such an occurrence on its first attempt, and every
/// recovery re-entered it under the same id and failed the same way, again and again.
/// </summary>
/// <remarks>
/// The fix settles such a dead letter instead of re-entering it: it can never be dispatched, so it is PermanentlyFailed
/// with the reason, the recovery service logs one line, and every later recovery of it re-enters nothing. A dead letter
/// whose id is a UUIDv7 is re-entered as before.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1038_AMessageWhoseIdIsNotTimeOrderedIsNotRecovered.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresDeadLetterRecoveryService.cs</code-under-test>
/// <docs>operations/dead-letter-queue/recovery</docs>
[Category("Integration")]
[Category("Shard3")]
public class PreTimeOrderedOccurrenceRecoveryTests : EFCoreTestBase {
  private const string SWEEP = "Whizbang.Core.Messaging.ScheduledIntegritySweep, Whizbang.Core";

  [Test]
  public async Task AnOccurrenceDeadLetteredWithAnIdThatIsNotAUuidV7_IsSettled_NotReEntered_AndStaysSettledAsync() {
    await using var conn = await _openAsync();
    var occurrenceId = await _preTimeOrderedOccurrenceIdAsync(conn);
    await Assert.That(() => MessageId.From(occurrenceId)).Throws<ArgumentException>()
      .Because("precondition: dispatch refuses the id, which is why the occurrence was dead-lettered");
    var deadLetterId = await _deadLetteredOccurrenceAsync(conn, occurrenceId);

    var first = await _recoverAsync(conn, deadLetterId);
    var second = await _recoverAsync(conn, deadLetterId);

    await Assert.That(first).IsFalse().Because("a message no release can dispatch is not re-entered");
    await Assert.That(second).IsFalse();
    await Assert.That(await _countAsync(conn, "SELECT COUNT(*) FROM wh_outbox WHERE message_id = @id", occurrenceId)).IsEqualTo(0L)
      .Because("re-entering it only dead-letters it again on the drain's first attempt");
    await Assert.That(await _countAsync(conn, "SELECT COUNT(*) FROM wh_dead_letters WHERE source_id = @id", occurrenceId)).IsEqualTo(1L)
      .Because("no recovery left a new dead letter behind it");
    await Assert.That(await _countAsync(conn, "SELECT recovery_status FROM wh_dead_letters WHERE dead_letter_id = @id", deadLetterId))
      .IsEqualTo(4L).Because("it is PermanentlyFailed, which no recovery path takes up again");
    await Assert.That(await _textAsync(conn, "SELECT operator_notes FROM wh_dead_letters WHERE dead_letter_id = @id", deadLetterId))
      .Contains("is not a UUIDv7").Because("the row says why it was settled");
  }

  [Test]
  public async Task AnOccurrenceDeadLetteredWithAUuidV7Id_IsReEnteredAsBeforeAsync() {
    await using var conn = await _openAsync();
    var occurrenceId = (Guid)TrackedGuid.New();
    var deadLetterId = await _deadLetteredOccurrenceAsync(conn, occurrenceId);

    var recovered = await _recoverAsync(conn, deadLetterId);

    await Assert.That(recovered).IsTrue();
    await Assert.That(await _countAsync(conn, "SELECT COUNT(*) FROM wh_outbox WHERE message_id = @id", occurrenceId)).IsEqualTo(1L)
      .Because("only an id dispatch refuses is settled; every other dead letter re-enters through its store");
  }

  [Test]
  public async Task TheRecoveryService_LogsOneLine_NamingTheDeadLetterAndTheIdAsync() {
    await using var conn = await _openAsync();
    var occurrenceId = await _preTimeOrderedOccurrenceIdAsync(conn);
    var deadLetterId = await _deadLetteredOccurrenceAsync(conn, occurrenceId);
    var logger = new WarningLogger();
    await using var dbContext = CreateDbContext();
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(dbContext);
    recovery.ReportCollisionsTo(null, logger);

    await Assert.That(await recovery.RecoverAsync(deadLetterId)).IsFalse();
    await Assert.That(await recovery.RecoverAsync(deadLetterId)).IsFalse();

    await Assert.That(logger.Warnings).Count().IsEqualTo(1)
      .Because($"the settling recovery logs it once; the next finds it settled and says nothing: {string.Join(" | ", logger.Warnings)}");
    await Assert.That(logger.Warnings[0]).Contains(deadLetterId.ToString());
    await Assert.That(logger.Warnings[0]).Contains(occurrenceId.ToString());
  }

  // ---------------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  /// <summary>An occurrence id as the claim minted it before #2599, md5(schedule:occurrence)::uuid, of a version other than 7.</summary>
  private static async Task<Guid> _preTimeOrderedOccurrenceIdAsync(NpgsqlConnection conn) {
    var schedule = (Guid)TrackedGuid.New();
    // Fifteen occurrences in sixteen give another version, so the first few always hold one.
    for (var occurrence = 0; occurrence < 64; occurrence++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT md5(@s::text || ':' || @o::text)::uuid";
      cmd.Parameters.AddWithValue("s", schedule);
      cmd.Parameters.AddWithValue("o", occurrence);
      var id = (Guid)(await cmd.ExecuteScalarAsync())!;
      if (id.Version != 7) {
        return id;
      }
    }
    throw new InvalidOperationException("no occurrence id of another version than 7 among 64");
  }

  /// <summary>Stores the occurrence in the outbox as the claim stored it, then dead-letters it as the drain did.</summary>
  private static async Task<Guid> _deadLetteredOccurrenceAsync(NpgsqlConnection conn, Guid occurrenceId) {
    await using (var store = conn.CreateCommand()) {
      store.CommandText = """
        INSERT INTO wh_outbox (message_id, stream_id, destination, message_type, envelope_type, event_data, metadata,
                               status, attempts, partition_number, is_event)
        VALUES (@id, @stream, '', @type, 'MessageEnvelope', jsonb_build_object('id', @id::text, 'hops', '[]'::jsonb, 'Payload', '{}'::jsonb),
                jsonb_build_object('scheduleId', @schedule::text, 'occurrence', 0, 'deliveryGuarantee', 0), 1, 10, 0, true)
        """;
      store.Parameters.AddWithValue("id", occurrenceId);
      store.Parameters.AddWithValue("stream", (Guid)TrackedGuid.New());
      store.Parameters.AddWithValue("type", SWEEP);
      store.Parameters.AddWithValue("schedule", (Guid)TrackedGuid.New());
      await store.ExecuteNonQueryAsync();
    }
    var deadLetterId = (Guid)TrackedGuid.New();
    await using var move = conn.CreateCommand();
    move.CommandText = "SELECT move_to_dead_letters(@dlq, 'wh_outbox', @msg, 5, @err, @inst, 'gen-1')";
    move.Parameters.AddWithValue("dlq", deadLetterId);
    move.Parameters.AddWithValue("msg", occurrenceId);
    move.Parameters.AddWithValue("err", $"MessageId requires UUIDv7 but received version {occurrenceId.Version} (Parameter 'value')");
    move.Parameters.AddWithValue("inst", (Guid)TrackedGuid.New());
    await move.ExecuteScalarAsync();
    return deadLetterId;
  }

  private static async Task<bool> _recoverAsync(NpgsqlConnection conn, Guid deadLetterId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_recover_dead_letter(@id, 10000)";
    cmd.Parameters.AddWithValue("id", deadLetterId);
    return await cmd.ExecuteScalarAsync() is true;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(id), id);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(id), id);
    return await cmd.ExecuteScalarAsync() as string ?? string.Empty;
  }

  private sealed class WarningLogger : ILogger {
    public List<string> Warnings { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (logLevel >= LogLevel.Warning) {
        Warnings.Add(formatter(state, exception));
      }
    }
  }
}
