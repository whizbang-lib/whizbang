// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>Saves with no messages, for a test that seeds or checks positions and ids alone.</summary>
internal static class StorageChangeLedgerTestExtensions {
  public static Task<StorageChangeSaveResult> SaveAsync(
      this IStorageChangeLedger ledger, string source, string? read, string? next, DateTimeOffset at, params string[] ids) =>
    ledger.SaveAsync(new StorageChangeSave { Source = source, ReadPosition = read, NextPosition = next, ProviderEventIds = ids, DispatchedAt = at },
      static _ => Task.CompletedTask, CancellationToken.None);
}
