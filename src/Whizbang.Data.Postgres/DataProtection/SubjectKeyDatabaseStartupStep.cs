// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Startup;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The <c>SubjectKeyDatabase</c> startup step (#2850): before the instance is ready, refuses a key database that is the
/// service's own (<see cref="SubjectKeyDatabaseRefusedException"/>), creates <c>wh_subjects</c> in the key database, and
/// refuses one holding keys under a key encryption key no longer configured (<see cref="SubjectKeyEncryptionKeyRetiredException"/>,
/// #3089). A
/// service whose own database is not reachable through <see cref="PostgresArchiveConnection"/> is not compared.
/// </summary>
/// <param name="store">The key store.</param>
/// <param name="serviceDatabase">The service's own database, or <see langword="null"/> when the host registers none.</param>
/// <docs>fundamentals/security/subject-data-protection#the-key-database</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/PostgresSubjectKeyStoreTests.cs</tests>
public sealed class SubjectKeyDatabaseStartupStep(PostgresSubjectKeyStore store, PostgresArchiveConnection? serviceDatabase) : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "SubjectKeyDatabase";

  private readonly PostgresSubjectKeyStore _store = store;
  private readonly PostgresArchiveConnection? _serviceDatabase = serviceDatabase;

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() { Name = STEP_NAME, Blocking = true };

  /// <inheritdoc />
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    if (_serviceDatabase is not null) {
      await _store.VerifySeparateFromAsync(_serviceDatabase.Open, cancellationToken).ConfigureAwait(false);
    }
    await _store.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
    // #3089: a key encryption key retired while keys are still under it would leave them unreadable: refuse to start.
    await _store.VerifyKeyEncryptionKeysAsync(cancellationToken).ConfigureAwait(false);
    return new StartupStepReport(StartupStepOutcome.Completed);
  }
}
