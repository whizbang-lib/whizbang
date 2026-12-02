// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>
/// An event about one instance's operating state (#2713), emitted by every service on every transition, including the
/// resolution at start, and published on <see cref="OperatingModeControlTopic"/>. No event carries a message payload or
/// personal data; the actor is the identifier the requester supplied.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeEventTests.cs</tests>
public interface IOperatingModeEvent : IEvent, IOperatingModeControlMessage {
  /// <summary>The service the event is about.</summary>
  string Service { get; }

  /// <summary>The instance the event is about.</summary>
  Guid Instance { get; }

  /// <summary>When it happened.</summary>
  DateTimeOffset OccurredAt { get; }
}

/// <summary>The stream every operating-mode event of one service is on.</summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeEventTests.cs:StreamOf_IsOneStreamPerService_WhateverTheCaseAsync</tests>
public static class OperatingModeEventStreams {
  private static readonly Guid _namespace = Guid.Parse("9b2f5c1e-4d83-4a6f-a0c7-3e18d6b4f952");

  /// <summary>The stream of <paramref name="service"/>'s operating-mode events: one per service, named by it.</summary>
  /// <param name="service">The service name.</param>
  /// <returns>The stream id.</returns>
  public static Guid For(string service) {
    ArgumentException.ThrowIfNullOrWhiteSpace(service);
    return NameBasedGuid.V5(_namespace, service.ToLowerInvariant());
  }
}

/// <summary>A fleet request was received by a service it is for, before authorization.</summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs:RequestFleetAsync_TightensEveryService_AndEachEmitsOperatingModeChangedAsync</tests>
[PinnedId("2c7e9a14-5b36-4d80-9f1e-8a43c6d2b507")]
public sealed record OperatingModeChangeRequested : IOperatingModeEvent {
  /// <summary>The service's stream (<see cref="OperatingModeEventStreams.For"/>).</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Service { get; init; }

  /// <inheritdoc />
  public required Guid Instance { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <summary>The request.</summary>
  public required Guid RequestId { get; init; }

  /// <summary>The mode it asks for.</summary>
  public required string TargetMode { get; init; }

  /// <summary>Who asked.</summary>
  public required string Actor { get; init; }

  /// <summary>Why.</summary>
  public required string Reason { get; init; }

  /// <summary>Its fencing token.</summary>
  public required long FleetSequence { get; init; }

  /// <summary>The services it is for; null for every service.</summary>
  public IReadOnlyList<string>? Services { get; init; }
}

/// <summary>
/// The effective operating state of one instance changed, or was reported: at start (<see cref="From"/> is null), on
/// every transition, and on every fleet request it applied even when its effective mode stayed the same, so the request
/// is never waiting on it.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeEventTests.cs:EveryTransition_IncludingStartup_EmitsOperatingModeChangedAsync</tests>
[PinnedId("e4a81f37-9d20-4c6b-8b5a-1f6d3c9e7a02")]
public sealed record OperatingModeChanged : IOperatingModeEvent {
  /// <summary>The service's stream (<see cref="OperatingModeEventStreams.For"/>).</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Service { get; init; }

  /// <inheritdoc />
  public required Guid Instance { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <summary>The effective mode before; null for the report at start.</summary>
  public string? From { get; init; }

  /// <summary>The effective mode after.</summary>
  public required string To { get; init; }

  /// <summary>The source whose change caused it.</summary>
  public required OperatingStateSource Source { get; init; }

  /// <summary>Why.</summary>
  public required string Reason { get; init; }

  /// <summary>Who asked; the source's own name when nobody did.</summary>
  public required string Actor { get; init; }

  /// <summary>The runtime or fleet request that caused it; null when none did.</summary>
  public Guid? RequestId { get; init; }

  /// <summary>The highest fleet sequence this instance has applied; 0 when none.</summary>
  public long FleetSequence { get; init; }

  /// <summary>Every capability's outcome after the change, by capability name.</summary>
  public required IReadOnlyList<EffectiveCapability> EffectiveCapabilities { get; init; }
}

/// <summary>One capability's outcome, as an <see cref="OperatingModeChanged"/> reports it.</summary>
/// <param name="Capability">The capability.</param>
/// <param name="Outcome">Its outcome.</param>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeEventTests.cs:EveryTransition_IncludingStartup_EmitsOperatingModeChangedAsync</tests>
public sealed record EffectiveCapability(string Capability, CapabilityOutcome Outcome);

/// <summary>Why a fleet request was refused.</summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs</tests>
public enum OperatingModeRejectionKind {
  /// <summary>The authorizer refused it.</summary>
  Unauthorized = 0,

  /// <summary>It would loosen past configuration or the environment fence, which a fleet request does not own.</summary>
  LoosensPastASourceItDoesNotOwn = 1,

  /// <summary>Its fleet sequence is not higher than the last one the service applied.</summary>
  Stale = 2,

  /// <summary>The mode it names does not exist here, or is reserved.</summary>
  UnknownMode = 3,

  /// <summary>A participant vetoed the loosening.</summary>
  Vetoed = 4,
}

/// <summary>A fleet request was refused; nothing changed.</summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeFleetTests.cs:UnauthorizedRequest_EmitsChangeRejected_AndChangesNothingAsync</tests>
[PinnedId("71b4d0c9-2e6f-4a35-8c81-5d97e3a0f6b2")]
public sealed record OperatingModeChangeRejected : IOperatingModeEvent {
  /// <summary>The service's stream (<see cref="OperatingModeEventStreams.For"/>).</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Service { get; init; }

  /// <inheritdoc />
  public required Guid Instance { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <summary>The refused request.</summary>
  public required Guid RequestId { get; init; }

  /// <summary>Its fencing token.</summary>
  public required long FleetSequence { get; init; }

  /// <summary>Why, as a kind.</summary>
  public required OperatingModeRejectionKind Kind { get; init; }

  /// <summary>Why, in words.</summary>
  public required string Reason { get; init; }
}

/// <summary>The environment fence found a restored or moved database, or a broker another environment owns.</summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeEventTests.cs:FenceDetection_EmitsEnvironmentRestoreDetectedAsync</tests>
[PinnedId("c3e56b28-7a91-4f0d-9d4e-0b8a2f71c6e5")]
public sealed record EnvironmentRestoreDetected : IOperatingModeEvent {
  /// <summary>The service's stream (<see cref="OperatingModeEventStreams.For"/>).</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Service { get; init; }

  /// <inheritdoc />
  public required Guid Instance { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <summary>The recorded binding's id.</summary>
  public required Guid RecordedBindingId { get; init; }

  /// <summary>Where the database was bound: its host, its name and the environment id.</summary>
  public required string Recorded { get; init; }

  /// <summary>Where it runs now.</summary>
  public required string Current { get; init; }

  /// <summary>The fence's verdict.</summary>
  public required EnvironmentFenceVerdict Outcome { get; init; }
}

/// <summary>The environment was rebound (<see cref="IOperatingModeController.RebindEnvironmentAsync"/>).</summary>
/// <docs>operations/operating-mode/system-commands-and-events#events</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingModeEventTests.cs:Rebind_EmitsEnvironmentReboundAsync</tests>
[PinnedId("58d0a7e3-1f4b-4c92-a6e8-9c2b5d7f0a31")]
public sealed record EnvironmentRebound : IOperatingModeEvent {
  /// <summary>The service's stream (<see cref="OperatingModeEventStreams.For"/>).</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string Service { get; init; }

  /// <inheritdoc />
  public required Guid Instance { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <summary>The binding before.</summary>
  public required Guid FromBinding { get; init; }

  /// <summary>The binding after.</summary>
  public required Guid ToBinding { get; init; }

  /// <summary>Who rebound it.</summary>
  public required string Actor { get; init; }

  /// <summary>Why.</summary>
  public required string Reason { get; init; }
}
