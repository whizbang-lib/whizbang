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
