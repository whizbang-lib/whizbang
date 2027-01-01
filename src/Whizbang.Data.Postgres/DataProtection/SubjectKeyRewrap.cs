// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// How many of the key database's keys are wrapped under its current key encryption key (#3065): what a backend migration
/// has left to re-wrap. Subject keys and index keys are counted apart.
/// </summary>
/// <param name="KeyEncryptionKeyId">The key encryption key new keys are wrapped under.</param>
/// <param name="Keys">Every subject key.</param>
/// <param name="KeysRemaining">The subject keys under another key encryption key, or with their subject id in another form (#3065).</param>
/// <param name="IndexKeys">Every index key.</param>
/// <param name="IndexKeysRemaining">The index keys under another key encryption key.</param>
/// <docs>fundamentals/security/central-service#backend-migration</docs>
/// <tests>tests/Whizbang.Central.Integration.Tests/CentralKeyMigrationTests.cs</tests>
public sealed record SubjectKeyRewrapStatus(string KeyEncryptionKeyId, long Keys, long KeysRemaining, long IndexKeys, long IndexKeysRemaining) {
  /// <summary>The pepper subject ids are stored under (#3065); <see langword="null"/> when they are stored as themselves.</summary>
  public string? PepperId { get; init; }

  /// <summary>Every entry of the erasure feed.</summary>
  public long Erasures { get; init; }

  /// <summary>The feed entries whose subject ids are in another form than <see cref="PepperId"/> gives them.</summary>
  public long ErasuresRemaining { get; init; }

  /// <summary>
  /// How many keys each key encryption key wraps (#3089): subject keys, every version of each, and index keys. A key
  /// encryption key can be retired once it is absent here.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#rotating-the-key-encryption-key</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresKeyEncryptionKeyRotationTests.cs</tests>
  public IReadOnlyDictionary<string, long> ByKeyEncryptionKey { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);
}

/// <summary>One bounded batch of a re-wrap (#3065): how many keys it re-wrapped, and where the next batch starts.</summary>
/// <param name="Rewrapped">The keys re-wrapped by this batch.</param>
/// <param name="Next">
/// The last subject key this batch read, to start the next batch after; <see langword="null"/> once the pass reached the end
/// of the subject keys (and re-wrapped the index keys).
/// </param>
/// <docs>fundamentals/security/central-service#backend-migration</docs>
/// <tests>tests/Whizbang.Central.Integration.Tests/CentralKeyMigrationTests.cs</tests>
public sealed record SubjectKeyRewrapBatch(int Rewrapped, SubjectKeyRef? Next);
