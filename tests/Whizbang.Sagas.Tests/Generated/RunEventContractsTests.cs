// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;

namespace Whizbang.Sagas.Tests.Generated;

/// <summary>
/// Which saga contracts make an event a run's (#3359), against the real interfaces: this assembly's generated message
/// catalog registers a hand-written event of each. The catalog generator names the interfaces as text, so every event
/// interface of the contracts must be placed here as a run's or not, and a new one fails until it is.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
/// <code-under-test>src/Whizbang.Generators/MessageTypeCatalogGenerator.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class RunEventContractsTests {
  private static readonly Dictionary<Type, Type> _runs = new() {
    [typeof(ISagaInitiatedEvent)] = typeof(RunEventProbes.Initiated),
    [typeof(ISagaItemsDispatchedEvent)] = typeof(RunEventProbes.Dispatched),
    [typeof(ISagaCompletedEvent)] = typeof(RunEventProbes.Completed),
    [typeof(ISagaHookEvent)] = typeof(RunEventProbes.Hook),
    [typeof(ISagaHookStartedEvent)] = typeof(RunEventProbes.HookStarted),
    [typeof(ISagaHookCompletedEvent)] = typeof(RunEventProbes.HookCompleted),
    [typeof(ISagaOutcomeEvent)] = typeof(RunEventProbes.Outcome),
    [typeof(ISagaCommittedEvent)] = typeof(SagaCommittedEvent),
    [typeof(ISagaRolledBackEvent)] = typeof(SagaRolledBackEvent),
    [typeof(ISagaCompletionStalledEvent)] = typeof(SagaCompletionStalledEvent),
    [typeof(ISagaCompletionWatchdogTickEvent)] = typeof(SagaCompletionWatchdogTickEvent),
    [typeof(ISagaContinuationRequestedEvent)] = typeof(SagaContinuationRequestedEvent),
    [typeof(ISagaStreamEvent)] = typeof(RunEventProbes.StoredOnTheRun),
  };

  private static readonly Dictionary<Type, Type?> _notRuns = new() {
    [typeof(ISagaEvent)] = typeof(RunEventProbes.NamesASaga),
    [typeof(ISagaItemEvent)] = typeof(RunEventProbes.Item),
    [typeof(ISagaItemStartedEvent)] = null,
    [typeof(ISagaItemCompletedEvent)] = null,
    [typeof(ISagaItemFailedEvent)] = null,
    [typeof(ISagaResetEvent)] = typeof(RunEventProbes.Reset),
    [typeof(ISagaCompensatingEvent)] = null,
  };

  [Test]
  public async Task EveryEventInterfaceOfTheContracts_IsPlacedAsARunsOrNotAsync() {
    var declared = typeof(ISagaEvent).Assembly.GetExportedTypes().Where(t => t.IsInterface && t.IsAssignableTo(typeof(IEvent)));

    await Assert.That(declared).IsEquivalentTo(_runs.Keys.Concat(_notRuns.Keys))
      .Because("an interface nobody placed would leave its events out of what tells a run from an item");
  }

  [Test]
  public async Task TheCatalog_RegistersEveryRunsEvent_AndNoOtherAsync() {
    var events = RunStreamDeclarations.Events();

    foreach (var (contract, probe) in _runs) {
      var name = TypeNameFormatter.FormatClrTypeName(probe);
      await Assert.That(probe.IsAssignableTo(contract)).IsTrue();
      await Assert.That(events).Contains(new RunStreamEvent(contract == typeof(ISagaInitiatedEvent) ? name : null, name)).Because(contract.Name);
    }
    foreach (var probe in _notRuns.Values.OfType<Type>()) {
      await Assert.That(events.Any(e => e.EventType == TypeNameFormatter.FormatClrTypeName(probe))).IsFalse().Because(probe.Name);
    }
  }
}

/// <summary>One hand-written event per saga contract, public so that the message catalog lists it.</summary>
public static class RunEventProbes {
  public abstract class Base : IEvent {
    [StreamId]
    public Guid OnStream { get; set; }
    public string SagaName { get; set; } = "";
    public Guid EntityId { get; set; }
  }

  public class NamesASaga : Base, ISagaEvent;

  public sealed class Initiated : NamesASaga, ISagaInitiatedEvent {
    public IReadOnlyList<string> ItemIdentifiers { get; set; } = [];
    public int TotalItems { get; set; }
    public IReadOnlyList<string>? HookNames { get; set; }
  }

  public sealed class Dispatched : NamesASaga, ISagaItemsDispatchedEvent {
    public int TotalItems { get; set; }
    public int SuccessfullyDispatched { get; set; }
    public int FailedToDispatch { get; set; }
  }

  public sealed class Completed : NamesASaga, ISagaCompletedEvent {
    public SagaStatus FinalStatus { get; set; }
    public string? CompletedByItemIdentifier { get; set; }
    public int CompletedItems { get; set; }
    public int FailedItems { get; set; }
    public int TotalItems { get; set; }
  }

  public class Hook : NamesASaga, ISagaHookEvent {
    public string HookName { get; set; } = "";
    public string? DisplayName { get; set; }
  }

  public sealed class HookStarted : Hook, ISagaHookStartedEvent;

  public sealed class HookCompleted : Hook, ISagaHookCompletedEvent {
    public SagaItemState Status { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorDetails { get; set; }
  }

  public sealed class Outcome : NamesASaga, ISagaOutcomeEvent {
    public Guid StreamId { get; set; }
    SagaOutcome ISagaOutcomeEvent.Outcome => SagaOutcome.Commit;
    public SagaStatus? FinalStatus { get; set; }
    public string? Reason { get; set; }
  }

  public sealed class StoredOnTheRun : NamesASaga, ISagaStreamEvent {
    public Guid SagaId { get; set; }
  }

  public sealed class Item : Base, ISagaItemEvent {
    public Guid SagaId { get; set; }
    public string ItemIdentifier { get; set; } = "";
    public string? DisplayName { get; set; }
  }

  public sealed class Reset : NamesASaga, ISagaResetEvent {
    public string ItemIdentifier { get; set; } = "";
    public SagaItemState PreviousStatus { get; set; }
  }
}
