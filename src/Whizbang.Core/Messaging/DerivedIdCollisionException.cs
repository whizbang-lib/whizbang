// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Thrown when a write names a derived message id the store already holds for a different emission (#2832): the two
/// derivations' inputs differ (their fingerprints do), yet they produced the same id. Nothing of the write is stored.
/// </summary>
/// <remarks>
/// <para>
/// A derived id is repeatable on purpose: a retry of a handling derives the same ids, and the store absorbs the second
/// copy as a no-op. Two different emissions can still derive one id when their 36 hash bits collide. Before #2832 the
/// second was absorbed the same way and silently lost; now the store compares the fingerprint each copy carries and
/// refuses the second. A retry (the same fingerprint) and a copy without one (a minted id, an older producer) are still
/// silent no-ops.
/// </para>
/// <para>
/// A caller that awaits the write receives this exception. A write nobody awaits (a background flush, a delivery to the
/// inbox, the inbox's copy into the event store) dead-letters the refused message with
/// <see cref="MessageFailureReason.DerivedIdCollision"/> and stores the rest.
/// </para>
/// <para>
/// <see cref="Exception.Message"/> is the store's own wording:
/// <c>Derived id {id} is already stored for another emission: stored {type} (derivation {fingerprint}), refused {type} (derivation {fingerprint}).</c>
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DerivedIdCollisionRefusalTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionSqlTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "The exception is only meaningful with the id and the two emissions; the standard constructors would produce one without them.")]
public sealed class DerivedIdCollisionException(
  string message, Guid messageId, string? storedMessageType, string? refusedMessageType,
  int? storedFingerprint, int? refusedFingerprint, Exception? innerException = null)
    : Exception(message, innerException) {

  /// <summary>The id both emissions derived; <see cref="Guid.Empty"/> when the store's message did not carry it.</summary>
  public Guid MessageId { get; } = messageId;

  /// <summary>The type of the message the store already holds under the id, or null when the message did not carry it.</summary>
  public string? StoredMessageType { get; } = storedMessageType;

  /// <summary>The type of the refused message, or null when the store's message did not carry it.</summary>
  public string? RefusedMessageType { get; } = refusedMessageType;

  /// <summary>The fingerprint of the stored message's derivation, or null when the store's message did not carry it.</summary>
  public int? StoredFingerprint { get; } = storedFingerprint;

  /// <summary>The fingerprint of the refused message's derivation, or null when the store's message did not carry it.</summary>
  public int? RefusedFingerprint { get; } = refusedFingerprint;
}
