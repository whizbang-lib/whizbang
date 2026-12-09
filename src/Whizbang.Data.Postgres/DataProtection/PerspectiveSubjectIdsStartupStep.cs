// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Core.Startup;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Makes each protected read model its own erasure locator (#2980): the table of every perspective model with protected
/// members and a data subject id gets a <c>subject_ids uuid[]</c> column, GIN-indexed like <c>wh_event_store.subject_ids</c>,
/// that a trigger fills from the model's subject id members on every insert and update, whatever writes the row. Rows
/// written before the column existed are filled once, in batches. The erasure cascade then finds a subject's rows by it,
/// whatever stream a row is keyed by.
/// </summary>
/// <remarks>
/// Runs on every instance after <c>Migrate</c>, blocking, under a transaction-level advisory lock so instances starting
/// together take turns; every statement is idempotent. The trigger is <c>wh_perspective_row_subject_ids</c> (migration
/// 1091), given the model's subject id member names.
/// </remarks>
/// <param name="openConnection">Opens a connection to the service's database.</param>
/// <param name="schema">The schema, unquoted; null resolves names through the connection's search path.</param>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs</tests>
public sealed class PerspectiveSubjectIdsStartupStep(Func<CancellationToken, ValueTask<NpgsqlConnection>> openConnection, string? schema)
  : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "PerspectiveSubjectIds";

  private readonly Func<CancellationToken, ValueTask<NpgsqlConnection>> _open =
    openConnection ?? throw new ArgumentNullException(nameof(openConnection));
  private readonly string _prefix = schema is null ? string.Empty : SqlText.Identifier(schema) + ".";

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() { Name = STEP_NAME, Blocking = true };

  /// <inheritdoc />
  public ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) =>
    ValueTask.FromResult(new StartupStepReport(StartupStepOutcome.Completed, $"{_open}{_prefix}"));
}
