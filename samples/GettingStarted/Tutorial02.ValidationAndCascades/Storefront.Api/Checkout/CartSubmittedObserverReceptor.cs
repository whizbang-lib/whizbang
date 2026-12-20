// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Storefront.Api.Contracts;
using Whizbang.Core;
using Whizbang.Core.Messaging;

namespace Storefront.Api.Checkout;

/// <summary>
/// In-memory audit log used by the API and tests to observe guard stops, cascaded notifications, and receptor order.
/// </summary>
public sealed class CartCheckoutLog {
  public ConcurrentQueue<Guid> ExecutedCheckouts { get; } = new();
  public ConcurrentQueue<CartSubmittedEvent> CascadedNotifications { get; } = new();
  public ConcurrentQueue<string> ExecutionTrace { get; } = new();

  public void RecordCheckoutExecution(Guid cartId) => ExecutedCheckouts.Enqueue(cartId);

  public void RecordNotification(string listener, CartSubmittedEvent evt) {
    CascadedNotifications.Enqueue(evt);
    ExecutionTrace.Enqueue(listener);
  }
}

/// <summary>
/// Default-priority observer that reacts immediately when <see cref="CartSubmittedEvent"/> cascades.
/// </summary>
public sealed class CartSubmittedObserverReceptor(CartCheckoutLog log) : IReceptor<CartSubmittedEvent> {
  public ValueTask HandleAsync(
      CartSubmittedEvent message,
      CancellationToken cancellationToken = default) {
    log.RecordNotification("observer", message);
    return ValueTask.CompletedTask;
  }
}

/// <summary>
/// Audit observer ordered with <see cref="ReceptorPriority.LAST"/> so it always runs after primary listeners.
/// </summary>
[ReceptorPriority(ReceptorPriority.LAST)]
public sealed class CheckoutAuditReceptor(CartCheckoutLog log) : IReceptor<CartSubmittedEvent> {
  public ValueTask HandleAsync(
      CartSubmittedEvent message,
      CancellationToken cancellationToken = default) {
    log.RecordNotification("audit", message);
    return ValueTask.CompletedTask;
  }
}
