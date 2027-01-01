// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Sagas;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The hand-written events of a saga another service runs, as a service that only receives its runs references them: this
/// project's generated message catalog lists them, and nothing here registers a saga for them (#3359).
/// </summary>
public static class ConsumedSagaContracts {
  /// <summary>What every saga event carries.</summary>
  public abstract class SagaEvent : IEvent {
    [StreamId]
    public Guid OnStream { get; set; }
    public string SagaName { get; set; } = "";
    public Guid EntityId { get; set; }
  }

  /// <summary>The event several sagas of the contracts open their runs with.</summary>
  public class RunOpened : SagaEvent, ISagaInitiatedEvent {
    public IReadOnlyList<string> ItemIdentifiers { get; set; } = [];
    public int TotalItems { get; set; }
    public IReadOnlyList<string>? HookNames { get; set; }
  }

  /// <summary>One saga's own opening event, derived from the shared one: its runs are of a type of their own.</summary>
  public sealed class TypedRunOpened : RunOpened;

  /// <summary>A run's completion, whichever saga it belongs to.</summary>
  public sealed class RunFinished : SagaEvent, ISagaCompletedEvent {
    public SagaStatus FinalStatus { get; set; }
    public string? CompletedByItemIdentifier { get; set; }
    public int CompletedItems { get; set; }
    public int FailedItems { get; set; }
    public int TotalItems { get; set; }
  }

  /// <summary>An item's event, stored on the item's own stream.</summary>
  public sealed class ItemBegan : SagaEvent, ISagaItemStartedEvent {
    public Guid SagaId { get; set; }
    public string ItemIdentifier { get; set; } = "";
    public string? DisplayName { get; set; }
  }
}
