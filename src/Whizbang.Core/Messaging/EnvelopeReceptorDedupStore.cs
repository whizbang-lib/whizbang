// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Default <see cref="IReceptorDedupStore"/>. Reads and writes
/// <see cref="IMessageEnvelope.ReceptorInvocations"/> directly — no external state, no
/// DB traffic, records ride along with the message.
/// </summary>
/// <remarks>
/// <para>
/// Thread-safety: one envelope's invocations are read and appended from more than one flow
/// of control, because a Detached lifecycle stage runs its receptors on a task of its own
/// while the pipeline goes on to the next stage against the same envelope (#2769). A plain
/// <see cref="System.Collections.Generic.List{T}"/> counts a slot before it writes it, so an
/// unsynchronized reader could see a null record. The store therefore reads and appends only
/// while it holds the list itself: the list, not the envelope, is the shared state, since an
/// envelope view built for a retyped payload shares its source's list.
/// </para>
/// <para>
/// Recovery boundary: records only become durable when the envelope next hits a durable
/// write (outbox row, inbox row, or event-store append). An invocation recorded in-memory
/// on the pre-outbox path is lost on process crash — an explicit, documented tradeoff of
/// the "no hot-path DB writes" design.
/// </para>
/// </remarks>
/// <docs>fundamentals/receptors/exactly-once-firing</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeReceptorDedupStoreTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Messaging/EnvelopeReceptorDedupStoreConcurrencyTests.cs:TryGetPriorInvocation_WhileAnAppendIsWritingItsSlot_WaitsForTheRecordAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Messaging/EnvelopeReceptorDedupStoreConcurrencyTests.cs:RecordInvocation_WhileAReaderIsWalkingTheList_WaitsForTheReaderAsync</tests>
public sealed class EnvelopeReceptorDedupStore : IReceptorDedupStore {
  /// <inheritdoc />
  public ValueTask<ReceptorInvocationRecord?> TryGetPriorInvocationAsync(
    IMessageEnvelope envelope,
    string receptorId,
    CancellationToken cancellationToken) =>
    TryGetPriorInvocationAsync(envelope, receptorId, serviceName: null, cancellationToken);

  /// <inheritdoc />
  public ValueTask<ReceptorInvocationRecord?> TryGetPriorInvocationAsync(
    IMessageEnvelope envelope,
    string receptorId,
    string? serviceName,
    CancellationToken cancellationToken) {
    var list = envelope.ReceptorInvocations;
    if (list is null) {
      return ValueTask.FromResult<ReceptorInvocationRecord?>(null);
    }
    lock (list) {
      for (int i = 0; i < list.Count; i++) {
        if (string.Equals(list[i].ReceptorId, receptorId, StringComparison.Ordinal) && _countsFor(list[i], serviceName)) {
          return ValueTask.FromResult<ReceptorInvocationRecord?>(list[i]);
        }
      }
    }
    return ValueTask.FromResult<ReceptorInvocationRecord?>(null);
  }

  /// <summary>
  /// Whether a record stops the receptor in <paramref name="serviceName"/>: any record does when no
  /// service is named, and a record naming no service does everywhere, since it cannot be placed.
  /// </summary>
  private static bool _countsFor(ReceptorInvocationRecord record, string? serviceName) =>
    serviceName is null
    || string.IsNullOrEmpty(record.ServiceName)
    || string.Equals(record.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase);

  /// <inheritdoc />
  public ValueTask RecordInvocationAsync(
    IMessageEnvelope envelope,
    ReceptorInvocationRecord record,
    CancellationToken cancellationToken) {
    var list = envelope.GetOrCreateReceptorInvocations();
    lock (list) {
      list.Add(record);
    }
    return ValueTask.CompletedTask;
  }
}
