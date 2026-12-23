// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core.Startup;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Reconciles the stored form of each protected perspective member at start (#3186), before the instance serves a
/// query: a member whose storage changed is recorded as converting, the rebuild that rewrites its rows is queued when
/// it is due, and the query guards learn which members to treat as ciphertext.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/PerspectiveProtectedFormsTests.cs</tests>
internal sealed class PerspectiveProtectedFormsStartupStep(Func<PerspectiveProtectedForms> forms) : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "PerspectiveProtectedForms";

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() {
    Name = STEP_NAME,
    // After the migrations, which create the ledger and its functions.
    DependsOn = [FrameworkStartupSteps.MIGRATE],
    Blocking = true,
  };

  /// <inheritdoc />
  public async ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    var outcome = await forms().ReconcileAsync(cancellationToken).ConfigureAwait(false);
    return new StartupStepReport(StartupStepOutcome.Completed, string.Format(CultureInfo.InvariantCulture,
      "{0} protected member(s) recorded; {1} converting; {2} rebuild(s) queued", outcome.Members, outcome.Unsettled, outcome.Queued));
  }
}
