// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>
/// One deadline of a saga, as <see cref="ISagaDeadlineScheduler.SetDeadlineAsync(SagaDeadline, CancellationToken)"/>
/// arms it (#3412): which saga and deadline, when, the event that fires, whose authority it runs under and where it is
/// sent. It becomes a keyed one-shot schedule on the saga's stream.
/// </summary>
/// <docs>fundamentals/temporal/saga-deadlines</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Temporal/SagaDeadlineDescriptionTests.cs:SetDeadline_FromADescription_CarriesItsAddressAndRunAs_OnTheKeyedOneShotAsync</tests>
public sealed record SagaDeadline {
  /// <summary>The saga's stream: the schedule's stream, and with <see cref="Name"/> its key.</summary>
  public required Guid SagaStreamId { get; init; }

  /// <summary>The deadline's name within the saga. Arming the same name again moves the deadline.</summary>
  public required string Name { get; init; }

  /// <summary>When the deadline fires.</summary>
  public required DateTimeOffset At { get; init; }

  /// <summary>The type of the event that fires, as the event store names it.</summary>
  public required string EventType { get; init; }

  /// <summary>The event's payload as JSON, or <see langword="null"/> for none.</summary>
  public string? EventDataJson { get; init; }

  /// <summary>Whose authority the event runs under. See <see cref="ScheduleDefinition.RunAs"/>.</summary>
  public ScheduleRunAs RunAs { get; init; }

  /// <summary>The principal the event runs as; empty when it runs as the system.</summary>
  public Guid AuthorityPrincipalId { get; init; }

  /// <summary>A snapshot of the principal's claims as JSON, or <see langword="null"/>.</summary>
  public string? AuthorityClaimsJson { get; init; }

  /// <summary>The scope (tenant) the event carries as JSON, or <see langword="null"/>.</summary>
  public string? ScopeJson { get; init; }

  /// <summary>Where the event is sent. See <see cref="ScheduleDefinition.Destination"/>.</summary>
  public string? Destination { get; init; }

  /// <summary>The service the event is addressed to. See <see cref="ScheduleDefinition.Target"/>.</summary>
  public string? Target { get; init; }
}
