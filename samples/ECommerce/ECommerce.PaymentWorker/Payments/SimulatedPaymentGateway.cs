// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;

namespace ECommerce.PaymentWorker.Payments;

/// <summary>
/// The sample's stand-in for a payment provider. It approves every payment up to <see cref="DECLINE_ABOVE"/> and
/// declines a larger one, so both outcomes of the order flow can be seen on demand: order more than that amount to
/// see a declined payment.
/// </summary>
public sealed class SimulatedPaymentGateway : IPaymentGateway {
  /// <summary>A payment above this amount is declined.</summary>
  public const decimal DECLINE_ABOVE = 1000m;

  /// <summary>The reason given for a declined payment.</summary>
  public const string DECLINE_REASON = "Insufficient funds";

  /// <inheritdoc />
  public ValueTask<PaymentAuthorization> AuthorizeAsync(ProcessPaymentCommand payment, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(payment.Amount > DECLINE_ABOVE
      ? PaymentAuthorization.Decline(DECLINE_REASON)
      : PaymentAuthorization.Approve($"TXN-{Guid.CreateVersion7():N}"));
}
