// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>One instance as the fleet-state view last heard of it.</summary>
/// <param name="Service">The service.</param>
/// <param name="InstanceId">The instance.</param>
/// <param name="Mode">Its effective mode.</param>
/// <param name="Source">The source of its last change.</param>
/// <param name="Since">When its mode last changed.</param>
/// <param name="LastRequestId">The last runtime or fleet request it reported; null when none.</param>
/// <param name="FleetSequence">The highest fleet sequence it reported applying; 0 when none.</param>
/// <param name="ReportedAt">When it last reported.</param>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingFleetStateTests.cs</tests>
public sealed record OperatingFleetInstance(
    string Service, Guid InstanceId, string Mode, OperatingStateSource Source, DateTimeOffset Since, Guid? LastRequestId,
    long FleetSequence, DateTimeOffset ReportedAt);

/// <summary>Every instance the fleet-state view has heard of.</summary>
/// <param name="Instances">The instances, by service then instance.</param>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingFleetStateTests.cs</tests>
public sealed record OperatingFleetSnapshot(IReadOnlyList<OperatingFleetInstance> Instances);

/// <summary>A fleet request as the view heard of it, and every answer to it.</summary>
/// <param name="RequestId">The request.</param>
/// <param name="FleetSequence">Its fencing token.</param>
/// <param name="TargetMode">The mode it asked for.</param>
/// <param name="Services">The services it is for; null for every service.</param>
/// <param name="Answers">Every answer reported so far.</param>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingFleetStateTests.cs</tests>
public sealed record OperatingFleetRequest(
    Guid RequestId, long FleetSequence, string TargetMode, IReadOnlyList<string>? Services, IReadOnlyList<OperatingFleetAnswer> Answers);

/// <summary>One instance's answer to a fleet request.</summary>
/// <param name="Service">The service.</param>
/// <param name="InstanceId">The instance.</param>
/// <param name="Rejected">Whether it refused the request (for its whole service, which shares one database).</param>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingFleetStateTests.cs</tests>
public sealed record OperatingFleetAnswer(string Service, Guid InstanceId, bool Rejected);

/// <summary>
/// The fleet's operating state (#2713): every service and instance, its mode, the source and time of its last change,
/// and which instances have not yet reported a given request. Built from the events every service publishes on the
/// control topic, so it answers from what the fleet already said: a query to each service would fail exactly when the
/// fleet is in trouble, and an instance that has not reported is itself the answer.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingFleetStateTests.cs</tests>
public interface IOperatingFleetState {
  /// <summary>Every instance the view has heard of.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The fleet.</returns>
  Task<OperatingFleetSnapshot> GetAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// The instances that have not answered <paramref name="requestId"/>: in its scope, with no change or rejection
  /// reported for it (a rejection answers for every instance of its service), and no newer fleet request applied. Every
  /// instance, when no service has reported the request at all.
  /// </summary>
  /// <param name="requestId">The request.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The stragglers.</returns>
  Task<IReadOnlyList<OperatingFleetInstance>> StragglersAsync(Guid requestId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Where the fleet-state view is kept. The Postgres drivers register one, shared by every instance of the service;
/// without one each instance keeps its own (<see cref="InMemoryOperatingFleetStore"/>).
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingFleetStateTests.cs</tests>
public interface IOperatingFleetStore {
  /// <summary>
  /// Records an event: a change updates its instance (an older report never overwrites a newer one) and answers its
  /// request; a request is recorded once; a rejection answers its request. Fence events change nothing in the view.
  /// </summary>
  /// <param name="operatingModeEvent">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when it is recorded.</returns>
  Task RecordAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken);

  /// <summary>Every instance.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The instances, by service then instance.</returns>
  Task<IReadOnlyList<OperatingFleetInstance>> ReadInstancesAsync(CancellationToken cancellationToken);

  /// <summary>A request and its answers, or null when no service reported it.</summary>
  /// <param name="requestId">The request.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The request, or null.</returns>
  Task<OperatingFleetRequest?> ReadRequestAsync(Guid requestId, CancellationToken cancellationToken);
}

/// <summary>The fleet-state view over its store.</summary>
/// <param name="store">Where the view is kept.</param>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingFleetStateTests.cs</tests>
public sealed class OperatingFleetState(IOperatingFleetStore store) : IOperatingFleetState, IOperatingModeEventSink {
  private readonly IOperatingFleetStore _store = store ?? throw new ArgumentNullException(nameof(store));

  /// <inheritdoc />
  public async Task<OperatingFleetSnapshot> GetAsync(CancellationToken cancellationToken = default) =>
    new(await _store.ReadInstancesAsync(cancellationToken).ConfigureAwait(false));

  /// <inheritdoc />
  public async Task<IReadOnlyList<OperatingFleetInstance>> StragglersAsync(Guid requestId, CancellationToken cancellationToken = default) {
    var instances = await _store.ReadInstancesAsync(cancellationToken).ConfigureAwait(false);
    if (await _store.ReadRequestAsync(requestId, cancellationToken).ConfigureAwait(false) is not { } request) {
      return instances;
    }
    var scope = new OperatingModeScope(request.Services);
    return [.. instances.Where(instance =>
      scope.Includes(instance.Service)
      && instance.FleetSequence < request.FleetSequence
      && !request.Answers.Any(answer => _same(answer.Service, instance.Service)
        && (answer.Rejected || answer.InstanceId == instance.InstanceId)))];
  }

  /// <summary>Records this instance's own events, so the view holds it with or without a broker.</summary>
  /// <param name="operatingModeEvent">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when it is recorded.</returns>
  public ValueTask OnEventAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) =>
    new(_store.RecordAsync(operatingModeEvent, cancellationToken));

  private static bool _same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Receives every operating-mode event this instance emits (#2713).</summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeEventTests.cs</tests>
public interface IOperatingModeEventSink {
  /// <summary>Receives an event. A failure is logged and does not stop the transition.</summary>
  /// <param name="operatingModeEvent">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the sink has it.</returns>
  ValueTask OnEventAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken);
}

/// <summary>Sends a fleet request on the control topic (#2713). The transport registration provides it.</summary>
/// <docs>operations/operating-mode/system-commands-and-events#request-operating-mode-change</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/OperatingMode/Fleet/OperatingModeControlChannelTests.cs</tests>
public interface IOperatingModeControlChannel {
  /// <summary>Publishes <paramref name="request"/> on the control topic.</summary>
  /// <param name="request">The request.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the broker has it.</returns>
  Task PublishAsync(RequestOperatingModeChange request, CancellationToken cancellationToken);
}

/// <summary>The service and instance this process runs as, for the events it emits.</summary>
/// <param name="Service">The service name.</param>
/// <param name="Instance">The instance id.</param>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeEventTests.cs</tests>
public sealed record OperatingModeIdentity(string Service, Guid Instance);
