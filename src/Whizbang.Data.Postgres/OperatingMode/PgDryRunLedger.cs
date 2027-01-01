// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Data.Postgres.OperatingMode;

/// <summary>
/// The dry-run ledger in this database (#2714, migration 871): <see cref="Record"/> queues the entry and returns, and
/// one writer appends the queued entries to <c>wh_operating_dry_run_ledger</c> in batches, so a suppressed effect never
/// waits on the database. An entry that cannot be written is logged with what it was.
/// </summary>
/// <docs>operations/operating-mode/modes-and-capabilities#dry-run-ledger</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingFleetSqlTests.cs:DryRunLedger_AppendsEachEntry_WithNoPayloadAsync</tests>
public sealed partial class PgDryRunLedger : IDryRunLedger, IAsyncDisposable {
  private const int BATCH = 100;
  private readonly PgOperatingStateStore _store;
  private readonly ILogger _logger;
  private readonly Channel<DryRunEntry> _entries = Channel.CreateUnbounded<DryRunEntry>(new UnboundedChannelOptions { SingleReader = true });
  private readonly Lock _gate = new();
  private Task? _writer;

  /// <summary>Creates the ledger.</summary>
  /// <param name="store">Opens the connections.</param>
  /// <param name="logger">The logger.</param>
  public PgDryRunLedger(PgOperatingStateStore store, ILogger<PgDryRunLedger> logger) {
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(logger);
    _store = store;
    _logger = logger;
  }

  /// <summary>Raised after each batch is written or failed, with its size: the signal a test waits on.</summary>
  public event Action<int, Exception?> BatchWritten = static (_, _) => { };

  /// <inheritdoc />
  public void Record(DryRunEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (_entries.Writer.TryWrite(entry)) {
      lock (_gate) {
        _writer ??= Task.Run(_writeAsync, CancellationToken.None);
      }
    }
  }

  /// <inheritdoc />
  /// <remarks>Writes what is still queued, then stops.</remarks>
  public async ValueTask DisposeAsync() {
    _entries.Writer.TryComplete();
    Task? writer;
    lock (_gate) {
      writer = _writer;
    }
    if (writer is not null) {
      await writer.ConfigureAwait(false);
    }
  }

  private async Task _writeAsync() {
    var batch = new List<DryRunEntry>(BATCH);
    while (await _entries.Reader.WaitToReadAsync().ConfigureAwait(false)) {
      while (batch.Count < BATCH && _entries.Reader.TryRead(out var entry)) {
        batch.Add(entry);
      }
      Exception? failure = null;
      try {
        await _appendAsync(batch).ConfigureAwait(false);
      } catch (Exception ex) {
        failure = ex;
        foreach (var lost in batch) {
          LogNotWritten(_logger, ex, lost);
        }
      }
      BatchWritten(batch.Count, failure);
      batch.Clear();
    }
  }

  private async Task _appendAsync(List<DryRunEntry> batch) {
    await using var conn = await _store.OpenAsync(CancellationToken.None).ConfigureAwait(false);
    await using var cmd = new WhizbangNpgsqlCommand(
      "INSERT INTO wh_operating_dry_run_ledger (recorded_at, capability, target, outcome, tenant, service, instance_id, mode) "
      + "SELECT * FROM unnest(@recorded_at, @capability, @target, @outcome, @tenant, @service, @instance_id, @mode)", conn);
    cmd.Parameters.Add(new NpgsqlParameter("recorded_at", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = batch.Select(e => e.RecordedAt).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("capability", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => e.Capability).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("target", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => e.Target).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("outcome", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => e.Outcome.ToString()).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => (object?)e.Tenant ?? DBNull.Value).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("service", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => e.Service).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("instance_id", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = batch.Select(e => e.Instance).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("mode", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = batch.Select(e => e.Mode).ToArray() });
    _ = await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Dry-run ledger: an entry was not written: {Entry}")]
  static partial void LogNotWritten(ILogger logger, Exception exception, DryRunEntry entry);
}
