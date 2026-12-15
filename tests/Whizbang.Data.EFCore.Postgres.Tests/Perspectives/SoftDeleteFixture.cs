// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;

namespace Whizbang.Data.EFCore.Postgres.Tests;

// In the root test namespace like the other fixture contexts (see KeyedPerspectiveFixture). Framework-owned soft delete
// (#3063) in a context of its own, so the table, its (id, deleted_id) key, the EF Core key, the store registration and
// the generated runners are all the generated ones. See SoftDeleteStoreSqlTests and the soft-delete convergence scenarios.

/// <summary>An order whose stream can be deleted, undeleted, started over and purged.</summary>
public sealed record LivesOrder {
  /// <summary>The order: the stream.</summary>
  [StreamId] public Guid OrderId { get; init; }

  /// <summary>The order's name.</summary>
  public string Name { get; init; } = "";

  /// <summary>How many events changed this life of the order.</summary>
  public int Changes { get; init; }
}

/// <summary>An order created.</summary>
public sealed record LivesOrderCreated([property: StreamId] Guid OrderId, string Name) : IEvent;

/// <summary>An order renamed, written as create-or-update.</summary>
public sealed record LivesOrderRenamed([property: StreamId] Guid OrderId, string Name) : IEvent;

/// <summary>An order canceled: soft-deleted with its current state.</summary>
public sealed record LivesOrderCanceled([property: StreamId] Guid OrderId) : IEvent;

/// <summary>A canceled order reinstated: undeleted, continuing from its state.</summary>
public sealed record LivesOrderReinstated([property: StreamId] Guid OrderId) : IEvent;

/// <summary>A canceled order placed again: a new life.</summary>
public sealed record LivesOrderReopened([property: StreamId] Guid OrderId, string Name) : IEvent;

/// <summary>An order erased: every life purged.</summary>
public sealed record LivesOrderErased([property: StreamId] Guid OrderId) : IEvent;

/// <summary>The perspective over <see cref="LivesOrder"/>.</summary>
[WhizbangPerspective("lives")]
public sealed class LivesOrders :
    IPerspectiveFor<LivesOrder, LivesOrderCreated>,
    IPerspectiveFor<LivesOrder, LivesOrderRenamed>,
    IPerspectiveWithActionsFor<LivesOrder, LivesOrderCanceled>,
    IPerspectiveWithActionsFor<LivesOrder, LivesOrderReinstated>,
    IPerspectiveWithActionsFor<LivesOrder, LivesOrderReopened>,
    IPerspectiveWithActionsFor<LivesOrder, LivesOrderErased> {
  /// <inheritdoc />
  public LivesOrder Apply(LivesOrder current, LivesOrderCreated eventData) =>
    new() { OrderId = eventData.OrderId, Name = eventData.Name, Changes = 1 };

  /// <inheritdoc />
  public LivesOrder Apply(LivesOrder current, LivesOrderRenamed eventData) =>
    current with { OrderId = eventData.OrderId, Name = eventData.Name, Changes = current.Changes + 1 };

  /// <inheritdoc />
  public ApplyResult<LivesOrder> Apply(LivesOrder current, LivesOrderCanceled eventData) => ModelAction.Delete;

  /// <inheritdoc />
  public ApplyResult<LivesOrder> Apply(LivesOrder current, LivesOrderReinstated eventData) => ApplyResult<LivesOrder>.Undelete();

  /// <inheritdoc />
  public ApplyResult<LivesOrder> Apply(LivesOrder current, LivesOrderReopened eventData) =>
    ApplyResult<LivesOrder>.Resurrect(new LivesOrder { OrderId = eventData.OrderId, Name = eventData.Name, Changes = 100 });

  /// <inheritdoc />
  public ApplyResult<LivesOrder> Apply(LivesOrder current, LivesOrderErased eventData) => ModelAction.Purge;
}

/// <summary>
/// A ticket written before framework soft delete: its own <see cref="ClosedAt"/> marked it deleted, which
/// <see cref="SoftDeleteMarkerAttribute"/> maps to framework state once, for the rows closed before the upgrade.
/// </summary>
public sealed record LivesTicket {
  /// <summary>The ticket: the stream.</summary>
  [StreamId] public Guid TicketId { get; init; }

  /// <summary>The ticket's title.</summary>
  public string Title { get; init; } = "";

  /// <summary>When the ticket was closed; the pre-upgrade deletion marker.</summary>
  [SoftDeleteMarker] public DateTimeOffset? ClosedAt { get; init; }
}

/// <summary>A ticket opened.</summary>
public sealed record LivesTicketOpened([property: StreamId] Guid TicketId, string Title) : IEvent;

/// <summary>A ticket closed at a time of its own.</summary>
public sealed record LivesTicketClosed([property: StreamId] Guid TicketId, DateTimeOffset At) : IEvent;

/// <summary>The perspective over <see cref="LivesTicket"/> as it is after the upgrade: a close is a soft delete.</summary>
[WhizbangPerspective("lives")]
public sealed class LivesTickets :
    IPerspectiveFor<LivesTicket, LivesTicketOpened>,
    IPerspectiveWithActionsFor<LivesTicket, LivesTicketClosed> {
  /// <inheritdoc />
  public LivesTicket Apply(LivesTicket current, LivesTicketOpened eventData) =>
    new() { TicketId = eventData.TicketId, Title = eventData.Title };

  /// <inheritdoc />
  public ApplyResult<LivesTicket> Apply(LivesTicket current, LivesTicketClosed eventData) =>
    (current with { ClosedAt = eventData.At }, ModelAction.Delete);
}

/// <summary>The context that holds the soft-delete models and nothing else.</summary>
[WhizbangDbContext("lives", Schema = "public")]
public partial class LivesDbContext(DbContextOptions<LivesDbContext> options) : DbContext(options) {
}
