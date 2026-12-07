// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Startup;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The <c>SubjectKeyStore</c> startup step (#2850): a service whose perspectives read events with <c>[Protected]</c>
/// members and that registers no subject key store fails start, naming the types, so it never becomes ready and then fails
/// every protected row of every drain. A service that reads no protected event skips it; a protected write in a service
/// with no key store is refused message by message (<see cref="ProtectedPayloadLeases"/>).
/// </summary>
/// <remarks>
/// The check is scoped to the event types this service reads (<see cref="Messaging.IEventTypeProvider"/>), not to every
/// protected type loaded in the process: several services hosted in one process each answer for their own reads.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#registration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreStartupStepTests.cs</tests>
public sealed class SubjectKeyStoreStartupStep : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "SubjectKeyStore";

  private readonly ISubjectKeyStore? _store;
  private readonly Messaging.IEventTypeProvider _eventTypes;

  /// <summary>Creates the step over the event types this service's perspectives read.</summary>
  /// <param name="store">The registered key store, or <see langword="null"/>.</param>
  /// <param name="eventTypes">The event types this service's perspectives read.</param>
  public SubjectKeyStoreStartupStep(ISubjectKeyStore? store, Messaging.IEventTypeProvider eventTypes)
    : this(store, eventTypes, null, null) {
  }

  /// <summary>Stub (#2900).</summary>
  public SubjectKeyStoreStartupStep(
      ISubjectKeyStore? store, Messaging.IEventTypeProvider eventTypes,
      Messaging.IConsumerRegistry? consumers, Messaging.IAuthorRegistry? authors) {
    _store = store;
    _eventTypes = eventTypes ?? throw new ArgumentNullException(nameof(eventTypes));
    _ = consumers;
    _ = authors;
  }

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() { Name = STEP_NAME, Blocking = true };

  /// <inheritdoc />
  public ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    List<Type> protectedTypes = [.. _eventTypes.GetEventTypes().Where(ProtectedTypes.IsProtected)];
    if (protectedTypes.Count == 0) {
      return ValueTask.FromResult(new StartupStepReport(StartupStepOutcome.Skipped, "No event this service reads has protected members."));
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
