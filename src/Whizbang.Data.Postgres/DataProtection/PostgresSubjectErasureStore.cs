// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The erasure cascade's work in a service's own Postgres database (#2980), shared by both drivers: the stream locator over
/// the event store's subject index, the ledger (the cursor into the key store's erasure feed, the claim and the audit
/// tombstones, migration 1054), and the row-level steps on perspective tables and snapshots.
/// </summary>
/// <remarks>
/// The claim is a row lock on the cursor (<c>FOR UPDATE SKIP LOCKED</c>) held by an open transaction: exactly one
/// instance holds it, a second instance is answered at once, and it ends with the holder's connection, so it can never
/// outlive a crashed instance or need renewing. The tombstone and the cursor's move commit in that same transaction.
/// </remarks>
/// <param name="openConnection">Opens a connection to the service's database.</param>
/// <param name="schema">The schema, unquoted; null resolves names through the connection's search path.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive",
  Justification = "Only identifiers are formatted in: the schema prefix, quoted, and perspective table names read from the generated registry and checked as bare identifiers. Every value is a bound parameter.")]
public sealed class PostgresSubjectErasureStore(Func<CancellationToken, ValueTask<NpgsqlConnection>> openConnection, string? schema = null)
  : ISubjectStreamLocator, ISubjectErasureLedger, ISubjectErasureRows {
  private readonly Func<CancellationToken, ValueTask<NpgsqlConnection>> _open =
    openConnection ?? throw new ArgumentNullException(nameof(openConnection));
  private readonly string _prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";

  /// <inheritdoc />
  public ValueTask<IReadOnlyList<Guid>> FindStreamsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException($"{_open}{_prefix}");

  /// <inheritdoc />
  public ValueTask<long> GetCursorAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<ISubjectErasureClaim?> TryClaimAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<IReadOnlyList<Guid>> RowsAmongAsync(string table, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<int> PurgeRowsAsync(string table, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<int> ClearIndexHashesAsync(
      string table, IReadOnlyCollection<SubjectKeyRef> keys, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public ValueTask<int> InvalidateSnapshotsAsync(IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();
}
