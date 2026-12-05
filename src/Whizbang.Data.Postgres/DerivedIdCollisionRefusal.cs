// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Globalization;
using Npgsql;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Turns the store's derived-id collision (SQLSTATE <c>WHD01</c>, raised by <c>store_outbox_messages</c> for an awaited
/// write whose derived id the outbox or the event store holds for another emission, migration 927) into
/// <see cref="DerivedIdCollisionException"/>, naming the id and both emissions, and counts it on
/// <see cref="COLLISIONS_INSTRUMENT_NAME"/> (#2832).
/// </summary>
/// <remarks>
/// The store's message is kept as the exception's message, and the fields are read back from it; the message detail is
/// not used, because Npgsql redacts it unless the connection string opts in. A refusal nobody awaits is dead-lettered
/// in the store instead (reason <see cref="MessageFailureReason.DerivedIdCollision"/>), where the dead-letter tooling
/// shows it.
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DerivedIdCollisionRefusalTests.cs</tests>
internal static class DerivedIdCollisionRefusal {
  /// <summary>The SQLSTATE the outbox store raises for a derived id another emission holds (migration 927).</summary>
  internal const string SQL_STATE = "WHD01";

  /// <summary>The meter the collision counter is on.</summary>
  internal const string METER_NAME = "Whizbang.DerivedIds";

  /// <summary>The counter of refused collisions an awaiting caller was told about.</summary>
  internal const string COLLISIONS_INSTRUMENT_NAME = "whizbang.derived_ids.collisions";

  private const string ID_MARKER = "Derived id ";
  private const string STORED_MARKER = " is already stored for another emission: stored ";
  private const string FINGERPRINT_MARKER = " (derivation ";
  private const string REFUSED_MARKER = "), refused ";
  private const string END_MARKER = ").";
  private const int GUID_LENGTH = 36;

  /// <summary>
  /// The meter the collision counter is on. It lives as long as the process, as <see cref="StrongIdDocumentGate"/>'s does:
  /// the refusal is raised inside a store call, where no meter factory is at hand.
  /// </summary>
  internal static Meter Meter { get; } = new(METER_NAME);

  private static readonly Counter<long> _collisions = Meter.CreateCounter<long>(
    COLLISIONS_INSTRUMENT_NAME,
    description: "Writes refused because their derived message id is already stored for a different emission (#2832)");

  /// <summary>
  /// Runs a store, rethrowing the derived-id collision as <see cref="DerivedIdCollisionException"/> and counting it. Every
  /// other failure propagates unchanged.
  /// </summary>
  /// <param name="store">The store call.</param>
  /// <returns>A task that completes when the store does.</returns>
  /// <exception cref="DerivedIdCollisionException">The write named a derived id another emission holds.</exception>
  internal static async Task RunAsync(Func<Task> store) {
    try {
      await store().ConfigureAwait(false);
    } catch (PostgresException ex) when (ex.SqlState == SQL_STATE) {
      _collisions.Add(1);
      throw ToException(ex);
    }
  }

  /// <summary>Builds the typed exception from the store's refusal.</summary>
  /// <param name="refusal">The refusal the store raised.</param>
  /// <returns>The exception, carrying the store's message and the refusal as its inner exception.</returns>
  internal static DerivedIdCollisionException ToException(PostgresException refusal) {
    var text = refusal.MessageText;
    var id = _id(text);
    var storedStart = text.IndexOf(STORED_MARKER, StringComparison.Ordinal);
    var refusedStart = storedStart < 0 ? -1 : text.IndexOf(REFUSED_MARKER, storedStart, StringComparison.Ordinal);
    if (refusedStart < 0) {
      // A store older or newer than this reader: the message is kept, the fields it does not carry are left empty.
      return new DerivedIdCollisionException(text, id, null, null, null, null, refusal);
    }
    var (storedType, storedFingerprint) = _emission(text[(storedStart + STORED_MARKER.Length)..refusedStart]);
    var refusedHalf = text[(refusedStart + REFUSED_MARKER.Length)..];
    var (refusedType, refusedFingerprint) = _emission(
      refusedHalf.EndsWith(END_MARKER, StringComparison.Ordinal) ? refusedHalf[..^END_MARKER.Length] : refusedHalf);
    return new DerivedIdCollisionException(text, id, storedType, refusedType, storedFingerprint, refusedFingerprint, refusal);
  }

  /// <summary>One emission's half of the wording, "{type} (derivation {fingerprint}", without its closing parenthesis.</summary>
  private static (string Type, int? Fingerprint) _emission(string half) {
    var fingerprintStart = half.LastIndexOf(FINGERPRINT_MARKER, StringComparison.Ordinal);
    if (fingerprintStart < 0) {
      return (half, null);
    }
    var fingerprint = int.TryParse(half[(fingerprintStart + FINGERPRINT_MARKER.Length)..], NumberStyles.Integer,
      CultureInfo.InvariantCulture, out var value) ? value : (int?)null;
    return (half[..fingerprintStart], fingerprint);
  }

  private static Guid _id(string text) =>
    text.StartsWith(ID_MARKER, StringComparison.Ordinal)
      && text.Length >= ID_MARKER.Length + GUID_LENGTH
      && Guid.TryParse(text.AsSpan(ID_MARKER.Length, GUID_LENGTH), out var id)
      ? id
      : Guid.Empty;
}
