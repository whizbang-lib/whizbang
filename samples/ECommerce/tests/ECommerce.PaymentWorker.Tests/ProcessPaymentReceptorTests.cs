// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.PaymentWorker.Payments;
using ECommerce.PaymentWorker.Receptors;
using Microsoft.Extensions.Logging.Abstractions;
using Whizbang.Core;

namespace ECommerce.PaymentWorker.Tests;

/// <summary>
/// Tests for <see cref="ProcessPaymentReceptor"/>: each outcome of a payment is returned as its event, once.
/// </summary>
public class ProcessPaymentReceptorTests {
  private static readonly ProcessPaymentCommand _payment = new() {
    OrderId = "order-123",
    CustomerId = "customer-456",
    Amount = 99.99m
  };

  [Test]
  public async Task ProcessPaymentReceptor_ImplementsIReceptor_CorrectlyAsync() {
    var receptor = new ProcessPaymentReceptor(new FixedGateway(PaymentAuthorization.Approve("TXN-1")), NullLogger<ProcessPaymentReceptor>.Instance);

    // One receptor answers with either outcome, so its response is the event interface
    await Assert.That(receptor).IsAssignableTo<IReceptor<ProcessPaymentCommand, IEvent>>();
  }

  [Test]
  public async Task HandleAsync_ApprovedPayment_ReturnsPaymentProcessedEventToBeCascadedAsync() {
    var gateway = new FixedGateway(PaymentAuthorization.Approve("TXN-1"));
    var receptor = new ProcessPaymentReceptor(gateway, NullLogger<ProcessPaymentReceptor>.Instance);

    var result = await receptor.HandleAsync(_payment, CancellationToken.None);

    // The returned event is the one Whizbang cascades. The receptor takes no dispatcher, so it cannot publish a
    // second copy of it.
    await Assert.That(result).IsTypeOf<PaymentProcessedEvent>();
    var processed = (PaymentProcessedEvent)result;
    await Assert.That(processed.OrderId).IsEqualTo("order-123");
    await Assert.That(processed.CustomerId).IsEqualTo("customer-456");
    await Assert.That(processed.Amount).IsEqualTo(99.99m);
    await Assert.That(processed.TransactionId).IsEqualTo("TXN-1");
    await Assert.That(gateway.Asked).IsEquivalentTo([_payment]);
  }

  [Test]
  public async Task HandleAsync_DeclinedPayment_ReturnsPaymentFailedEvent_AndDoesNotThrowAsync() {
    var receptor = new ProcessPaymentReceptor(new FixedGateway(PaymentAuthorization.Decline("Card expired")), NullLogger<ProcessPaymentReceptor>.Instance);

    var result = await receptor.HandleAsync(_payment, CancellationToken.None);

    // A declined payment is an outcome, not a fault: a throw would have the command retried, and each retry could
    // emit another outcome for the same order.
    await Assert.That(result).IsTypeOf<PaymentFailedEvent>();
    var failed = (PaymentFailedEvent)result;
    await Assert.That(failed.OrderId).IsEqualTo("order-123");
    await Assert.That(failed.CustomerId).IsEqualTo("customer-456");
    await Assert.That(failed.Reason).IsEqualTo("Card expired");
  }

  [Test]
  public async Task HandleAsync_AnswerWithNeitherATransactionNorAReason_ReturnsPaymentFailedEventAsync() {
    var receptor = new ProcessPaymentReceptor(new FixedGateway(default), NullLogger<ProcessPaymentReceptor>.Instance);

    var result = await receptor.HandleAsync(_payment, CancellationToken.None);

    await Assert.That(result).IsTypeOf<PaymentFailedEvent>();
    await Assert.That(((PaymentFailedEvent)result).Reason).IsEqualTo("Declined");
  }

  /// <summary>A gateway that gives one fixed answer and records what it was asked.</summary>
  private sealed class FixedGateway(PaymentAuthorization answer) : IPaymentGateway {
    public List<ProcessPaymentCommand> Asked { get; } = [];

    public ValueTask<PaymentAuthorization> AuthorizeAsync(ProcessPaymentCommand payment, CancellationToken cancellationToken = default) {
      Asked.Add(payment);
      return ValueTask.FromResult(answer);
    }
  }
}
