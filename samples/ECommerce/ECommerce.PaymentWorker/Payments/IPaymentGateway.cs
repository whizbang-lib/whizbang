// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;

namespace ECommerce.PaymentWorker.Payments;

/// <summary>
/// Takes a payment. A real service would call its payment provider here; the sample uses
/// <see cref="SimulatedPaymentGateway"/>.
/// </summary>
public interface IPaymentGateway {
  /// <summary>Asks for the payment and says whether it went through.</summary>
  /// <param name="payment">The payment to take.</param>
  /// <param name="cancellationToken">Cancels the request.</param>
  /// <returns>The transaction when the payment went through, or why it was declined.</returns>
  ValueTask<PaymentAuthorization> AuthorizeAsync(ProcessPaymentCommand payment, CancellationToken cancellationToken = default);
}

/// <summary>The answer to a payment: the transaction that took it, or the reason it was declined.</summary>
/// <param name="TransactionId">The transaction, when the payment went through.</param>
/// <param name="DeclineReason">Why the payment was declined, when it was.</param>
public readonly record struct PaymentAuthorization(string? TransactionId, string? DeclineReason) {
  /// <summary>Whether the payment went through.</summary>
  public bool Approved => TransactionId is not null;

  /// <summary>The payment went through as <paramref name="transactionId"/>.</summary>
  public static PaymentAuthorization Approve(string transactionId) => new(transactionId, null);

  /// <summary>The payment was declined for <paramref name="reason"/>.</summary>
  public static PaymentAuthorization Decline(string reason) => new(null, reason);
}
