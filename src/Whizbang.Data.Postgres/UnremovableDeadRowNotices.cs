// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>Reads how many dead rows a <c>VACUUM (FULL, VERBOSE)</c> could not remove yet from what the server reports (#3368).</summary>
/// <docs>operations/infrastructure/storage-maintenance#rewrite-held-by-an-older-transaction</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/UnremovableDeadRowNoticesTests.cs</tests>
internal static class UnremovableDeadRowNotices {
  /// <summary>The count a server message carries, or 0 when it carries none.</summary>
  internal static long Read(string? routine, string? detail) => throw new NotImplementedException();
}
