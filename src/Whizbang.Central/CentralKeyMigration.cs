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
  internal async ValueTask<KeyMigrationReport> StatusAsync(CancellationToken cancellationToken) {
    await directory.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
    return await _reportAsync(0, null, dryRun: true, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Re-wraps one batch of at most <paramref name="max"/> keys, starting after <paramref name="after"/>.</summary>
  internal async ValueTask<KeyMigrationReport> MigrateAsync(int max, SubjectKeyRef? after, CancellationToken cancellationToken) {
    await directory.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
    var batch = await keys.RewrapAsync(max, after, cancellationToken).ConfigureAwait(false);
    long migrated = batch.Rewrapped;
    // The pass reached the end of the keys: the signing keys, one per rotation period, go with it.
    if (batch.Next is null) {
      migrated += await directory.RewrapSigningKeysAsync(protection.Wrapper, cancellationToken).ConfigureAwait(false);
      // #3089: and the keys the vault holds, under its key's current version, so an earlier version can be disabled.
      migrated += await _rewrapVaultKeysAsync(cancellationToken).ConfigureAwait(false);
      // #3065: and the destroy audit's records, into the form the key database stores subject ids in now.
      migrated += await directory.RestoreAuditAsync(max, cancellationToken).ConfigureAwait(false);
    }
    return await _reportAsync(migrated, batch.Next, dryRun: false, cancellationToken).ConfigureAwait(false);
  }

  private async ValueTask<KeyMigrationReport> _reportAsync(long migrated, SubjectKeyRef? next, bool dryRun, CancellationToken cancellationToken) {
    var status = await keys.GetRewrapStatusAsync(cancellationToken).ConfigureAwait(false);
    var (signing, signingRemaining) = await directory.SigningKeyWrapsAsync(status.KeyEncryptionKeyId, cancellationToken).ConfigureAwait(false);
    var (audit, auditRemaining) = await directory.AuditFormsAsync(status.PepperId, cancellationToken).ConfigureAwait(false);
    // #3089: every key by the key encryption key it is under, the signing keys included.
    var byKek = new Dictionary<string, long>(status.ByKeyEncryptionKey, StringComparer.Ordinal);
    foreach (var (kekId, count) in await directory.SigningKeysByKeyEncryptionKeyAsync(cancellationToken).ConfigureAwait(false)) {
      byKek[kekId] = byKek.GetValueOrDefault(kekId) + count;
    }
    var (vaultVersion, vaultKeys, vaultRemaining) = await _vaultKeysAsync(cancellationToken).ConfigureAwait(false);
    return new KeyMigrationReport(protection.Backend, protection.Sources, status.KeyEncryptionKeyId,
      status.Keys + status.IndexKeys + signing + status.Erasures + audit + vaultKeys,
      status.KeysRemaining + status.IndexKeysRemaining + signingRemaining + status.ErasuresRemaining + auditRemaining + vaultRemaining, migrated,
      next is { } last ? KeyRefWire.From(last) : null, dryRun) {
      ByKeyEncryptionKey = byKek,
      VaultKeyVersion = vaultVersion,
      VaultKeysRemaining = vaultRemaining,
    };
  }

  // The vault key's current version, the keys the vault holds, and how many are under an earlier version (#3089).
  private async ValueTask<(string? Version, long Keys, long Remaining)> _vaultKeysAsync(CancellationToken cancellationToken) {
    if (protection.Vault is not { } vault) {
      return (null, 0, 0);
    }
    var current = await vault.GetCurrentKeyVersionAsync(cancellationToken).ConfigureAwait(false);
    var held = await protection.Catalog!.ListAsync(cancellationToken).ConfigureAwait(false);
    return (current, held.Count, held.Count(k => !string.Equals(k.Key.KeyVersion, current, StringComparison.Ordinal)));
  }

  // Re-wraps every key the vault holds that is under an earlier version of its key, under the current one (#3089). The
  // key itself is unchanged, so nothing it wraps is touched.
  private async ValueTask<long> _rewrapVaultKeysAsync(CancellationToken cancellationToken) {
    if (protection.Vault is not { } vault) {
      return 0;
    }
    var current = await vault.GetCurrentKeyVersionAsync(cancellationToken).ConfigureAwait(false);
    long rewrapped = 0;
    foreach (var (keyId, wrapped) in await protection.Catalog!.ListAsync(cancellationToken).ConfigureAwait(false)) {
      if (string.Equals(wrapped.KeyVersion, current, StringComparison.Ordinal)) {
        continue;
      }
      var material = (await vault.UnwrapKeyAsync(wrapped, cancellationToken).ConfigureAwait(false)).ToArray();
      try {
        var rewrap = await vault.WrapKeyAsync(material, cancellationToken).ConfigureAwait(false);
        rewrapped += await protection.Catalog.ReplaceAsync(keyId, wrapped, rewrap, cancellationToken).ConfigureAwait(false) ? 1 : 0;
      } finally {
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(material);
      }
    }
    return rewrapped;
  }
}

/// <summary>A migration batch's request: how many keys at most, and the subject key the previous batch stopped at.</summary>
internal sealed record KeyMigrationRequest(int? Max, KeyRefWire? After);

/// <summary>
/// Where a backend migration stands: the backend keys are wrapped under and the ones still read, how many keys there are
/// and how many are not yet under it, how many this batch re-wrapped, and where the next batch starts (none once a pass
/// reached the end).
/// </summary>
internal sealed record KeyMigrationReport(string Backend, IReadOnlyList<string> Sources, string KeyEncryptionKeyId, long Total, long Remaining,
  long Migrated, KeyRefWire? Next, bool DryRun) {
  /// <summary>How many keys each key encryption key wraps (#3089): subject keys, every version, index keys and signing keys.</summary>
  /// <tests>tests/Whizbang.Packages.Component.Tests/JsonAbsentMemberDefaultTests.cs:EveryInitOnlyMemberOfASerializedType_KeepsItsDefault_WhenTheJsonLeavesItOutAsync</tests>
  public IReadOnlyDictionary<string, long> ByKeyEncryptionKey {
    get;
    init => field = value ?? new Dictionary<string, long>(StringComparer.Ordinal);
  } = new Dictionary<string, long>(StringComparer.Ordinal);

  /// <summary>The vault key's current version, or <see langword="null"/> with no vault (#3089).</summary>
  public string? VaultKeyVersion { get; init; }

  /// <summary>The keys the vault holds that are wrapped under an earlier version of its key (#3089).</summary>
  public long VaultKeysRemaining { get; init; }
}
