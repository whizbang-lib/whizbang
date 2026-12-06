// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Startup;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The <c>SubjectKeyStore</c> startup step (#2850): a service whose messages have <c>[Protected]</c> members and that
/// registers no subject key store fails start, naming the types, so it never becomes ready and then fails each protected
/// write one at a time. A service with no protected types skips it.
/// </summary>
/// <param name="store">The registered key store, or <see langword="null"/>.</param>
/// <docs>fundamentals/security/subject-data-protection#registration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreStartupStepTests.cs</tests>
public sealed class SubjectKeyStoreStartupStep(ISubjectKeyStore? store) : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "SubjectKeyStore";

  private readonly ISubjectKeyStore? _store = store;
  private readonly Func<IReadOnlyList<Type>> _protectedTypes = ProtectedTypes.Types;

  /// <summary>Creates the step over a given set of protected types.</summary>
  internal SubjectKeyStoreStartupStep(ISubjectKeyStore? store, Func<IReadOnlyList<Type>> protectedTypes) : this(store) {
    _protectedTypes = protectedTypes;
  }

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() { Name = STEP_NAME, Blocking = true };

  /// <inheritdoc />
  public ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    var protectedTypes = _protectedTypes();
    if (protectedTypes.Count == 0) {
      return ValueTask.FromResult(new StartupStepReport(StartupStepOutcome.Skipped, "No message type has protected members."));
    }
    if (_store is null) {
      throw new ProtectedDataException(
        $"{string.Join(", ", protectedTypes.Select(TypeNameFormatter.DisplayName))} "
        + "have protected members, but no subject key store is registered. Register one (for example "
        + "AddWhizbangSubjectKeyDatabase) so their keys can be resolved; the instance does not become ready without it.");
    }
    return ValueTask.FromResult(new StartupStepReport(StartupStepOutcome.Completed));
  }
}
