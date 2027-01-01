// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>The longest a pg_squeeze rewrite waits for the locks it needs beside pg_squeeze's own (#3442).</summary>
/// <param name="Guard">For the brief exclusive lock that makes the table safe to squeeze, once per table.</param>
/// <param name="Rebuild">For each lock the rebuild of an index the squeeze damaged needs.</param>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PgSqueezeTableRewriterTests.cs</tests>
public sealed record SqueezeLockTimeouts(TimeSpan Guard, TimeSpan Rebuild) {
  /// <summary>Two seconds for the exclusive lock, and <see cref="QueueIndexRebuild.DefaultLockTimeout"/> for a rebuild.</summary>
  public static readonly SqueezeLockTimeouts Default = new(TimeSpan.FromSeconds(2), QueueIndexRebuild.DefaultLockTimeout);
}

/// <summary>
/// An index on a framework table that a rewrite may have left with blank entries (#3442): it was written anew since it was
/// created, and it reads a column whose default PostgreSQL never wrote into the older rows. A lookup by the full key misses
/// a row whose entry is blank, and an upsert stores a second row beside it.
/// </summary>
/// <param name="TableName">The table, unqualified.</param>
/// <param name="IndexName">The index, unqualified.</param>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DamagedIndexRepairStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/UnwrittenDefaultIndexTests.cs</tests>
public sealed record DamagedIndex(string TableName, string IndexName) {
  /// <summary>
  /// The entries that hold nothing where the column is required, which a sound index never has; null when that cannot be
  /// told by reading the index, which is then rebuilt once as a precaution.
  /// </summary>
  public long? BlankEntries { get; init; }

  /// <summary>The keys of a unique index that two or more rows hold. The index cannot be rebuilt until each key has one row.</summary>
  public long DuplicateKeys { get; init; }

  /// <summary>Whether the key holds the row's stream (<c>id</c>), so rows with one key are copies of one record.</summary>
  public bool KeyedByStream { get; init; }

  /// <summary>Whether damage was found, rather than only not ruled out.</summary>
  public bool Proven => BlankEntries is not null || DuplicateKeys > 0;
}
