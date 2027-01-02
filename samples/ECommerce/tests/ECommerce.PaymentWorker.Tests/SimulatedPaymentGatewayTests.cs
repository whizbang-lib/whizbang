// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.PaymentWorker.Payments;

namespace ECommerce.PaymentWorker.Tests;

/// <summary>
/// Tests for <see cref="SimulatedPaymentGateway"/>: the same payment always gets the same answer.
/// </summary>
public class SimulatedPaymentGatewayTests {
  [Test]
  public async Task AuthorizeAsync_AtTheLimit_ApprovesWithAUuidV7TransactionAsync() {
    var gateway = new SimulatedPaymentGateway();

    var answer = await gateway.AuthorizeAsync(_paymentOf(SimulatedPaymentGateway.DECLINE_ABOVE));

    await Assert.That(answer.Approved).IsTrue();
    await Assert.That(answer.DeclineReason).IsNull();
    await Assert.That(answer.TransactionId!).StartsWith("TXN-");
    await Assert.That(Guid.ParseExact(answer.TransactionId!["TXN-".Length..], "N").Version).IsEqualTo(7);
  }

  [Test]
  public async Task AuthorizeAsync_AboveTheLimit_DeclinesForInsufficientFundsAsync() {
    var gateway = new SimulatedPaymentGateway();

    var answer = await gateway.AuthorizeAsync(_paymentOf(SimulatedPaymentGateway.DECLINE_ABOVE + 0.01m));

    await Assert.That(answer.Approved).IsFalse();
    await Assert.That(answer.TransactionId).IsNull();
    await Assert.That(answer.DeclineReason).IsEqualTo(SimulatedPaymentGateway.DECLINE_REASON);
  }

  private static ProcessPaymentCommand _paymentOf(decimal amount) =>
    new() { OrderId = "order-123", CustomerId = "customer-456", Amount = amount };
}
