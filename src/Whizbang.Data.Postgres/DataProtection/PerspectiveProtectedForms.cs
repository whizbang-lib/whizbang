// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The stored form of each protected member of this service's perspective tables (#3186, migration 1561), kept in step
/// with what the service writes. A member whose storage changed (on the member, or through
/// <c>Whizbang:DataProtection:DefaultProjectionStorage</c>) converts: it is queried as ciphertext (opened on read, never
/// projected, filtered or ordered by the database) until a whole rebuild of its perspective has rewritten every row, and
/// that rebuild is queued here, on the service's background rebuild queue, as soon as every live instance writes the new
/// form.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ReconcileAsync"/> runs at start (<see cref="PerspectiveProtectedFormsStartupStep"/>, before the instance
/// serves) and on a slow interval after (<see cref="PerspectiveProtectedFormsWorker"/>): it declares the forms this
/// instance writes, records or changes each member's form, queues the rebuild of each table that is due, and reloads what
/// the query guards read (<see cref="ProtectedPayloadLeases.Conversions"/>). The interval is what lets a change wait out a
/// mixed fleet: the rebuild of a table is queued once the last instance writing another form is gone, and an instance
/// started before a change toward ciphertext learns of it within one interval.
/// </para>
/// <para>
/// As the rebuilder's <see cref="IPerspectiveRewriteSettlement"/>, it reads each unsettled member's generation before a
/// whole rebuild replays anything, and settles those still at that generation once the rebuild has rewritten every row.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/PerspectiveProtectedFormsTests.cs</tests>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ProtectedStorageChangeTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
internal sealed partial class PerspectiveProtectedForms : IPerspectiveRewriteSettlement {
  /// <summary>How often a running instance reconciles again.</summary>
  internal static readonly TimeSpan DEFAULT_INTERVAL = TimeSpan.FromSeconds(30);

  /// <summary>How long a queued rebuild that ended without settling waits before another is queued.</summary>
  internal static readonly TimeSpan DEFAULT_RETRY_AFTER = TimeSpan.FromMinutes(5);

  private readonly Setup _setup;
  private readonly string _prefix;
  private readonly ILogger _logger;

  /// <summary>Creates the forms over the service's database.</summary>
  /// <param name="setup">Where the forms are kept, who this instance is, and how a rebuild is queued.</param>
  internal PerspectiveProtectedForms(Setup setup) {
    ArgumentNullException.ThrowIfNull(setup);
    _setup = setup;
    _prefix = setup.Schema is null ? string.Empty : SqlText.Identifier(setup.Schema) + ".";
    _logger = setup.Logger ?? NullLogger.Instance;
  }

  /// <summary>
  /// Where the forms are kept and what they serve: the service's database and schema, this instance, the leases whose
  /// default storage this instance writes and whose conversions the query guards read, the perspectives this instance
  /// runs, how a rebuild is queued (null when the service queues none), and how long an ended rebuild waits to be queued
  /// again.
  /// </summary>
  internal sealed record Setup(
    Func<CancellationToken, ValueTask<NpgsqlConnection>> Open,
    string? Schema,
    Guid InstanceId,
    ProtectedPayloadLeases Leases,
    Func<IReadOnlyList<(string Perspective, string Table, Type Model)>> Perspectives,
    Func<OperationRequest, CancellationToken, Task<bool>>? Enqueue,
    TimeSpan RetryAfter,
    ILogger? Logger = null);

  /// <summary>What one reconcile did.</summary>
  /// <param name="Members">The protected members this instance writes.</param>
  /// <param name="Unsettled">The members queried as ciphertext because their rows are not settled in this instance's form.</param>
  /// <param name="Queued">The rebuilds queued.</param>
  internal sealed record Outcome(int Members, int Unsettled, int Queued);

  /// <summary>
  /// Declares the forms this instance writes, records or changes each member's form, queues each rebuild that is due, and
  /// reloads what the query guards read.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What it did.</returns>
  internal async Task<Outcome> ReconcileAsync(CancellationToken cancellationToken) {
    var written = Written();
    List<(string Table, Guid Operation)> due = [];
    await using (var connection = await _setup.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new WhizbangNpgsqlCommand(
        $"SELECT table_name, operation_id FROM {_prefix}wh_protected_forms_reconcile($1, $2, $3, $4, $5)", connection);
      command.Parameters.AddWithValue(_setup.InstanceId);
      command.Parameters.AddWithValue(written.Select(static w => w.Table).ToArray());
      command.Parameters.AddWithValue(written.Select(static w => w.Member).ToArray());
      command.Parameters.AddWithValue(written.Select(static w => (short)w.Form).ToArray());
      command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Interval, Value = _setup.RetryAfter });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        due.Add((reader.GetString(0), reader.GetGuid(1)));
      }
    }
    var queued = 0;
    foreach (var (table, operation) in due) {
      queued += await _queueAsync(table, operation, cancellationToken).ConfigureAwait(false);
    }
    var unsettled = await RefreshAsync(cancellationToken).ConfigureAwait(false);
    return new Outcome(written.Count, unsettled, queued);
  }

  /// <summary>
  /// Reloads which protected members are not settled in the form this instance writes, from the recorded forms, into the
  /// conversions the query guards read.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many members are unsettled.</returns>
  internal async Task<int> RefreshAsync(CancellationToken cancellationToken) {
    var models = _models();
    var unsettled = new List<(Type Model, string Member)>();
    await using (var connection = await _setup.Open(cancellationToken).ConfigureAwait(false)) {
      await using var command = new WhizbangNpgsqlCommand(
        $"SELECT table_name, member_name, form, settled_at IS NOT NULL FROM {_prefix}wh_perspective_protected_forms", connection);
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        var name = reader.GetString(1);
        if (models.TryGetValue(reader.GetString(0), out var model) && ProtectedTypes.MemberOf(model, name) is { } member
            && (!reader.GetBoolean(3) || reader.GetInt16(2) != (short)_formOf(member))) {
          unsettled.Add((model, name));
        }
      }
    }
    _setup.Leases.Conversions.Replace(unsettled);
    return unsettled.Count;
  }

  /// <inheritdoc />
  public async ValueTask<Func<CancellationToken, ValueTask>?> BeginAsync(string perspectiveName, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(perspectiveName);
    var waiting = new List<(string Table, string[] Members, short[] Forms, int[] Generations)>();
    foreach (var target in _setup.Perspectives().Where(t => t.Perspective == perspectiveName)) {
      var rewritten = await _unsettledAsync(target, cancellationToken).ConfigureAwait(false);
      if (rewritten.Count > 0) {
        waiting.Add((target.Table, [.. rewritten.Select(static r => r.Member)], [.. rewritten.Select(static r => r.Form)],
          [.. rewritten.Select(static r => r.Generation)]));
      }
    }
    if (waiting.Count == 0) {
      return null;
    }
    return async ct => {
      foreach (var (table, members, forms, generations) in waiting) {
        await using var connection = await _setup.Open(ct).ConfigureAwait(false);
        await using var command = new WhizbangNpgsqlCommand($"SELECT {_prefix}wh_protected_forms_settle($1, $2, $3, $4, $5)", connection);
        command.Parameters.AddWithValue(_setup.InstanceId);
        command.Parameters.AddWithValue(table);
        command.Parameters.AddWithValue(members);
        command.Parameters.AddWithValue(forms);
        command.Parameters.AddWithValue(generations);
        var settled = (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        LogSettled(_logger, perspectiveName, table, settled, members.Length);
      }
      await RefreshAsync(ct).ConfigureAwait(false);
    };
  }

  /// <summary>
  /// Each protected member of every perspective model this process registers, with its table and the form this instance
  /// writes it in.
  /// </summary>
  internal IReadOnlyList<(string Table, string Member, ProtectedStorage Form)> Written() =>
    [.. PerspectiveDocumentModels.GetRegistered()
      .Where(static m => ProtectedTypes.IsDocument(m.Model))
      .SelectMany(m => ProtectedTypes.MembersOf(m.Model).Select(member => (m.Table, member.Name, _formOf(member))))
      .Distinct()
      .OrderBy(static w => w.Table, StringComparer.Ordinal).ThenBy(static w => w.Name, StringComparer.Ordinal)];

  // The members of the perspective's table not settled, recorded in the form this instance writes: what a rebuild here
  // rewrites them into.
  private async Task<List<(string Member, short Form, int Generation)>> _unsettledAsync(
      (string Perspective, string Table, Type Model) target, CancellationToken cancellationToken) {
    var rewritten = new List<(string, short, int)>();
    await using var connection = await _setup.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT member_name, form, generation FROM {_prefix}wh_perspective_protected_forms WHERE table_name = $1 AND settled_at IS NULL",
      connection);
    command.Parameters.AddWithValue(target.Table);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var name = reader.GetString(0);
      var form = reader.GetInt16(1);
      if (ProtectedTypes.MemberOf(target.Model, name) is { } member && form == (short)_formOf(member)) {
        rewritten.Add((name, form, reader.GetInt32(2)));
      }
    }
    return rewritten;
  }

  // Queues a whole blue-green rebuild of each perspective of the table, under an id derived from the reconcile's, so a
  // second attempt to queue the same one is the same operation.
  private async Task<int> _queueAsync(string table, Guid operation, CancellationToken cancellationToken) {
    var perspectives = _setup.Perspectives().Where(t => t.Table == table).Select(static t => t.Perspective).Distinct().ToList();
    if (_setup.Enqueue is not { } enqueue || perspectives.Count == 0) {
      LogNotQueued(_logger, table);
      return 0;
    }
    var queued = 0;
    foreach (var perspective in perspectives) {
      var id = OperationIds.ForRebuild(operation, perspective);
      var request = new OperationRequest(id, perspective, RebuildMode.BlueGreen, null,
        new RebuildOrigin(operation, RebuildTrigger.Migration, OperationRequesters.PROTECTED_STORAGE));
      if (await enqueue(request, cancellationToken).ConfigureAwait(false)) {
        LogQueued(_logger, perspective, table, id);
        queued++;
      } else {
        // No queue took it: the reconcile queues it again once the retry delay has passed.
        LogNotQueued(_logger, table);
      }
    }
    return queued;
  }

  private ProtectedStorage _formOf(ProtectedMember member) => member.StorageUnder(_setup.Leases.DefaultProjectionStorage);

  private static Dictionary<string, Type> _models() {
    var models = new Dictionary<string, Type>(StringComparer.Ordinal);
    foreach (var (table, model) in PerspectiveDocumentModels.GetRegistered()) {
      models.TryAdd(table, model);
    }
    return models;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "A protected member of {Table} changed its stored form: queued a rebuild of {Perspective} to rewrite its rows (operation {OperationId}); until it finishes, the member is read opened and never filtered or ordered by the database.")]
  static partial void LogQueued(ILogger logger, string perspective, string table, Guid operationId);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "A protected member of {Table} changed its stored form, but no rebuild of it could be queued here; it is tried again after the retry delay, or rebuild its perspective to rewrite its rows. Until then the member is read opened and never filtered or ordered by the database.")]
  static partial void LogNotQueued(ILogger logger, string table);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information,
    Message = "The rebuild of {Perspective} rewrote {Table}: {Settled} of {Waiting} protected member(s) are settled in their stored form.")]
  static partial void LogSettled(ILogger logger, string perspective, string table, int settled, int waiting);
}
