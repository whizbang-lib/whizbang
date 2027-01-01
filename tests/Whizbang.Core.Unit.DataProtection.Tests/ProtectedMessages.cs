// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Core.Unit.DataProtection.Tests;

/// <summary>A protected event this service consumes with a receptor and no perspective.</summary>
public sealed record PatientAdmitted([DataSubjectId, StreamId] Guid PatientId, [Protected(DataClass.PersonalData)] string FullName) : IEvent;

/// <summary>An ordinary command whose receptor writes a protected event.</summary>
public sealed record IssueInvoice([StreamId] Guid CustomerId) : ICommand;

/// <summary>A protected event this service only writes, as its receptor's response.</summary>
public sealed record InvoiceIssued([DataSubjectId, StreamId] Guid CustomerId, [Protected(DataClass.Financial)] string BillingAddress) : IEvent;

/// <summary>Consumes <see cref="PatientAdmitted"/>: the service reads a protected event with no perspective.</summary>
public sealed class PatientAdmittedReceptor : IReceptor<PatientAdmitted> {
  /// <inheritdoc />
  public ValueTask HandleAsync(PatientAdmitted message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

/// <summary>Writes <see cref="InvoiceIssued"/>, routed, as the cascade of an ordinary command.</summary>
public sealed class IssueInvoiceReceptor : IReceptor<IssueInvoice, Whizbang.Core.Dispatch.Routed<InvoiceIssued>> {
  /// <inheritdoc />
  public ValueTask<Whizbang.Core.Dispatch.Routed<InvoiceIssued>> HandleAsync(IssueInvoice message, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(Whizbang.Core.Dispatch.Route.Local(new InvoiceIssued(message.CustomerId, "1 Main Street")));
}
