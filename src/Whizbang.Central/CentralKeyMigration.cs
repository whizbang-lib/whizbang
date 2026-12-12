// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// A backend migration (#3065): re-wraps every key the key database holds under another backend's key encryption key, in
/// bounded batches, under the backend <see cref="WhizbangCentralOptions.KeyBackend"/> names. Subject keys, index keys and the
/// central service's own signing keys move; no key's id, version, material or age changes, so no data is touched. While it
/// runs, reads go to the target first and then to the source; a destroy removes the key's one row, so it is gone from both
/// backends and the feed records it once; a key created meanwhile is wrapped under the target already. A wrap is its own
/// progress, so a migration stopped anywhere resumes with what is left.
/// </summary>
internal sealed class CentralKeyMigration(PostgresSubjectKeyStore keys, PostgresCentralDirectory directory, CentralKeyProtection protection) {
  /// <summary>The batch a request that names none re-wraps.</summary>
  internal const int DEFAULT_BATCH = 1000;

  /// <summary>The largest batch one request re-wraps, whatever it asks.</summary>
  internal const int MAX_BATCH = 10_000;

  /// <summary>The dry run: what is left to re-wrap, changing nothing.</summary>
  internal ValueTask<KeyMigrationReport> StatusAsync(CancellationToken cancellationToken) =>
    throw new NotImplementedException($"{keys}{directory}{protection}");

  /// <summary>Re-wraps one batch of at most <paramref name="max"/> keys, starting after <paramref name="after"/>.</summary>
  internal ValueTask<KeyMigrationReport> MigrateAsync(int max, SubjectKeyRef? after, CancellationToken cancellationToken) =>
    throw new NotImplementedException($"{keys}");
}

/// <summary>A migration batch's request: how many keys at most, and the subject key the previous batch stopped at.</summary>
internal sealed record KeyMigrationRequest(int? Max, KeyRefWire? After);

/// <summary>
/// Where a backend migration stands: the backend keys are wrapped under and the ones still read, how many keys there are
/// and how many are not yet under it, how many this batch re-wrapped, and where the next batch starts (none once a pass
/// reached the end).
/// </summary>
internal sealed record KeyMigrationReport(string Backend, IReadOnlyList<string> Sources, string KeyEncryptionKeyId, long Total, long Remaining,
  long Migrated, KeyRefWire? Next, bool DryRun);
