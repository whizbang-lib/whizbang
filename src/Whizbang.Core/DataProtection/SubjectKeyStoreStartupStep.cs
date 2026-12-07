// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The <c>SubjectKeyStore</c> startup step (#2850, #2900): a service that reads, consumes or writes a message type with
/// <c>[Protected]</c> members and registers no subject key store fails start, naming each type and how the service uses
/// it, so it never becomes ready and then fails every protected message. A service with no protected type in any of those
/// sets skips it.
/// </summary>
/// <remarks>
/// <para>
/// The check is scoped to this service's own types, never to every protected type loaded in the process: several services
/// hosted in one process each answer for their own. A type counts when this service's perspectives read it
/// (<see cref="IEventTypeProvider"/>), when it consumes it (<see cref="IConsumerRegistry"/>: a receptor, a lifecycle
/// receptor, a perspective, the composite fan-out or the collective sink), or when its receptors write it
/// (<see cref="IAuthorRegistry"/>).
/// </para>
/// <para>
/// A write the registries cannot see, such as a message built and dispatched at runtime, or an author registry that cannot
/// say what is written, is still refused message by message (<see cref="ProtectedPayloadLeases"/>): this step checks what
/// can be known, and the refusal stays the backstop.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#registration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreStartupStepTests.cs</tests>
public sealed class SubjectKeyStoreStartupStep : IStartupStep {
  /// <summary>The step's name.</summary>
  public const string STEP_NAME = "SubjectKeyStore";

  private const string READ = "read by a perspective";
  private const string CONSUMED = "consumed";
  private const string WRITTEN = "written";

  private readonly ISubjectKeyStore? _store;
  private readonly IEventTypeProvider _eventTypes;
  private readonly IConsumerRegistry? _consumers;
  private readonly IAuthorRegistry? _authors;

  /// <summary>Creates the step over the event types this service's perspectives read only.</summary>
  /// <param name="store">The registered key store, or <see langword="null"/>.</param>
  /// <param name="eventTypes">The event types this service's perspectives read.</param>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreStartupStepTests.cs:ProtectedTypes_WithNoKeyStore_FailStart_NamingTheTypesAsync</tests>
  public SubjectKeyStoreStartupStep(ISubjectKeyStore? store, IEventTypeProvider eventTypes)
    : this(store, eventTypes, null, null) {
  }

  /// <summary>Creates the step over everything this service reads, consumes and writes.</summary>
  /// <param name="store">The registered key store, or <see langword="null"/>.</param>
  /// <param name="eventTypes">The event types this service's perspectives read.</param>
  /// <param name="consumers">The consumer registry, or <see langword="null"/> when none is registered.</param>
  /// <param name="authors">The author registry, or <see langword="null"/> when none is registered.</param>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyStoreStartupStepTests.cs:AConsumedProtectedType_WithNoKeyStore_FailsStart_NamingItAsConsumedAsync</tests>
  public SubjectKeyStoreStartupStep(
      ISubjectKeyStore? store, IEventTypeProvider eventTypes, IConsumerRegistry? consumers, IAuthorRegistry? authors) {
    _store = store;
    _eventTypes = eventTypes ?? throw new ArgumentNullException(nameof(eventTypes));
    _consumers = consumers;
    _authors = authors;
  }

  /// <inheritdoc />
  public StartupStepDescriptor Descriptor { get; } = new() { Name = STEP_NAME, Blocking = true };

  /// <inheritdoc />
  public ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) {
    var used = _protectedTypesInUse();
    if (used.Count == 0) {
      return ValueTask.FromResult(new StartupStepReport(
        StartupStepOutcome.Skipped, "No message this service reads, consumes or writes has protected members."));
    }
    if (_store is null) {
      throw new ProtectedDataException(
        $"{string.Join(", ", used.Select(static u => $"{u.Name} ({u.Roles})"))} "
        + "have protected members, but no subject key store is registered. Register one (for example "
        + "AddWhizbangSubjectKeyDatabase) so their keys can be resolved; the instance does not become ready without it.");
    }
    return ValueTask.FromResult(new StartupStepReport(StartupStepOutcome.Completed));
  }

  /// <summary>
  /// Each protected type this service reads, consumes or writes, with how it uses it, in ordinal name order. Names are
  /// compared in the one normalized wire form: a registry lists <c>Type, Assembly</c>, never the versioned name.
  /// </summary>
  private List<(string Name, string Roles)> _protectedTypesInUse() {
    var read = _eventTypes.GetEventTypes().ToHashSet();
    var written = _authors?.GetWrittenMessageTypes() is { } writes
      ? writes.Select(EventTypeMatchingHelper.NormalizeTypeName).ToHashSet(StringComparer.Ordinal)
      : [];
    List<(string Name, string Roles)> used = [];
    foreach (var type in ProtectedTypes.Types()) {
      var wireName = TypeNameFormatter.Format(type);
      List<string> roles = [];
      if (read.Contains(type)) {
        roles.Add(READ);
      }
      if (_consumers?.FindConsumedMessage(wireName) is not null) {
        roles.Add(CONSUMED);
      }
      if (written.Contains(wireName)) {
        roles.Add(WRITTEN);
      }
      if (roles.Count > 0) {
        used.Add((TypeNameFormatter.DisplayName(type), _joined(roles)));
      }
    }
    used.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
    return used;
  }

  /// <summary>"a", "a and b", "a, b and c".</summary>
  private static string _joined(List<string> roles) =>
    roles.Count == 1 ? roles[0] : $"{string.Join(", ", roles.Take(roles.Count - 1))} and {roles[^1]}";
}
