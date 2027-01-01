// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>
/// First event in a saga's lifecycle. Carries the item identifiers the
/// saga will track and, optionally, the names of lifecycle hooks the
/// consumer wants the framework to bookend.
/// </summary>
public interface ISagaInitiatedEvent : ISagaEvent {

  /// <summary>Caller-supplied stable identifiers for every item this saga will track. Order is irrelevant.</summary>
  IReadOnlyList<string> ItemIdentifiers { get; }

  /// <summary>Total item count — should equal <c>ItemIdentifiers.Count</c> but is supplied separately for forward-compat with streaming/lazy dispatch.</summary>
  int TotalItems { get; }

  /// <summary>Names of lifecycle hooks the saga will run. Each name turns into a pair of bookend events when <c>TryRunHookAsync</c> fires.</summary>
  IReadOnlyList<string>? HookNames { get; }

  /// <summary>
  /// The run this one starts over, when it was started with <c>StartOverAsync</c>; <see langword="null"/> for a run
  /// started fresh.
  /// </summary>
  /// <remarks>
  /// The default is <see langword="null"/>, so an initiation event written before start-over existed needs no change.
  /// The events a <c>[Saga]</c> declaration generates carry it; a hand-written event implements it to record the link.
  /// </remarks>
  /// <docs>fundamentals/sagas/closing-the-books#starting-over</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaStartOverGeneratorTests.cs:Generator_InitiatedEvent_CarriesPredecessorSagaIdAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaStartOverTests.cs:PredecessorSagaId_EventThatDoesNotImplementIt_IsNullAsync</tests>
  Guid? PredecessorSagaId => null;
}
