// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Gives a context back its own command timeout after schema initialization raised it for the schema pass (#3199). Called
/// by the generated <c>EnsureWhizbangDatabaseInitializedAsync</c> and <c>CreateWhizbangReadModelSchemaAsync</c> from their
/// <c>finally</c> blocks, so it never throws over the outcome the pass already has.
/// </summary>
/// <docs>data/turnkey-initialization#multi-instance</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/SchemaContextCommandTimeoutTests.cs</tests>
public static class SchemaContextCommandTimeout {
  /// <summary>
  /// Clears the context's command timeout, so its next command uses the connection's own. A failure is logged with what
  /// failed (#3220), never thrown.
  /// </summary>
  /// <param name="database">The context's database facade.</param>
  /// <param name="logger">The initialization's logger, if any.</param>
  /// <param name="schema">The schema being initialized, for the log.</param>
  public static void Reset(DatabaseFacade database, ILogger? logger, string schema) {
    try {
      database.SetCommandTimeout(null);
    } catch (Exception ex) {
      // Best effort, from a finally: the pass already has its outcome. The context keeps the schema budget as its timeout.
      if (logger is not null) {
        SchemaInitializationLog.FailedToResetCommandTimeout(logger, ex, schema);
      }
    }
  }
}
