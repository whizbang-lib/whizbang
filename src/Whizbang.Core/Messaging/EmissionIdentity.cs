// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Derives the identity of an event a handler emits while handling an inbound message, so that a
/// retry of that handling re-derives the same ids instead of minting new ones.
/// </summary>
/// <remarks>
/// <para>
/// A retry is not a republish. When an inbox row is dispatched a second time (its first run's
/// completion never committed, or its lease lapsed and it was re-offered), the handler runs again and
/// emits again. With fresh ids per run every copy is a legitimately new message: it is appended to the
/// event store, placed in the outbox, published, and fanned out to every subscriber. With ids derived
/// from the handling itself the second run produces the same ids, and the store's primary keys turn the
/// duplicate into a counted no-op.
/// </para>
/// <para>
/// <strong>Layout:</strong> the shared derived layout (see <see cref="DerivedIdentity"/>): the source message
/// id's first 80 bits (its millisecond and monotonic counter), then the emission's ordinal, then SHA-256 over the
/// UTF-8 canonical string <c>whizbang.emission.v2\n{source}\n{service}\n{handler}\n{emittedType}\n{ordinal}</c>.
/// RFC 9562 lets a v7 id fill its non-timestamp bits with implementation-chosen data; deriving them from the handling
/// is what makes the id repeatable, and the version stays 7 so every consumer that requires a v7 id accepts a derived
/// id exactly like a minted one, and the store's indexes keep their locality.
/// </para>
/// <para>
/// <strong>An id is identity, never a stream position (#2801).</strong> A derived id keeps its source's first 80 bits
/// and replaces the source's ordinal with its own, so every level of a cascade shares its root's prefix, and ids derived
/// by different nested handlings (each counting its ordinals from zero) sort by their hash bits, which are random. Only
/// one handling's own emissions sort by their ordinal. The order of a stream is its versions: the version each event is
/// appended at in emission order where it is written, and, where it is received, its origin's commit sequence, then the
/// version its origin appended it at (#2800); the id is only the last-resort tie-break.
/// </para>
/// <para>
/// The five inputs are the ones that make an emission unique within a fleet: the source message
/// (which handling), the producing service (two services handling the same message must not collide on
/// the wire), the handler within the service (two handler rows of one message must not collide), the
/// emitted type, and the ordinal of the emission within the handling (the same type emitted twice).
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade#every-dispatch-path-derives</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EmissionIdentityTests.cs</tests>
public static class EmissionIdentity {
  private const string PREFIX = "whizbang.emission.v2";

  /// <summary>
  /// Derives a deterministic event id for the <paramref name="ordinal"/>th emission of
  /// <paramref name="emittedTypeName"/> while <paramref name="serviceName"/> handles
  /// <paramref name="sourceMessageId"/> in <paramref name="handlerName"/>.
  /// </summary>
  /// <param name="sourceMessageId">The inbound message being handled. Must not be empty.</param>
  /// <param name="serviceName">The producing service's name.</param>
  /// <param name="handlerName">The handler (inbox row) within the service, or null when the handling has no per-handler identity.</param>
  /// <param name="emittedTypeName">The emitted message type, rendered by <see cref="TypeNameFormatter"/>.</param>
  /// <param name="ordinal">Zero-based position of this emission within the handling.</param>
  /// <returns>A UUIDv7-shaped id that is identical for identical inputs.</returns>
  /// <exception cref="ArgumentException">The source message id is empty.</exception>
  /// <exception cref="ArgumentOutOfRangeException">The ordinal is negative.</exception>
  public static Guid Derive(Guid sourceMessageId, string serviceName, string? handlerName, string emittedTypeName, int ordinal) =>
    Derive(sourceMessageId, serviceName, handlerName, emittedTypeName, ordinal, out _);

  /// <summary>Derives the id <see cref="Derive(Guid, string, string?, string, int)"/> derives, and the fingerprint of its inputs (#2832).</summary>
  internal static Guid Derive(Guid sourceMessageId, string serviceName, string? handlerName, string emittedTypeName, int ordinal,
      out int fingerprint) {
    fingerprint = 0;
    if (sourceMessageId == Guid.Empty) {
      throw new ArgumentException("A deterministic emission id needs the source message it was emitted from.", nameof(sourceMessageId));
    }
    ArgumentNullException.ThrowIfNull(serviceName);
    ArgumentNullException.ThrowIfNull(emittedTypeName);
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);

    var canonical = string.Concat(
      PREFIX, "\n",
      sourceMessageId.ToString("N"), "\n",
      serviceName, "\n",
      handlerName ?? string.Empty, "\n",
      emittedTypeName, "\n",
      ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture));

    return DerivedIdentity.FromCanonical(sourceMessageId, ordinal, canonical);
  }
}

/// <summary>
/// Hands out the ordinal of each emission within one handling. Keyed by the handling's identity object
/// (the source envelope instance a receptor invoker threads through, or the initiating message context),
/// so a retry, which materializes a fresh envelope, starts again at zero and re-derives the same sequence.
/// </summary>
/// <docs>fundamentals/dispatcher/message-cascade#every-dispatch-path-derives</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EmissionIdentityTests.cs</tests>
public static class EmissionSequence {
  private static readonly ConditionalWeakTable<object, Counter> _counters = [];

  /// <summary>Returns the next zero-based ordinal for <paramref name="handlingKey"/>.</summary>
  public static int Next(object handlingKey) {
    ArgumentNullException.ThrowIfNull(handlingKey);
    var counter = _counters.GetValue(handlingKey, static _ => new Counter());
    return Interlocked.Increment(ref counter.Value) - 1;
  }

  private sealed class Counter {
    public int Value;
  }
}
