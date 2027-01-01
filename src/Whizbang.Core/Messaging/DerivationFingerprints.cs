// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Keeps, for each message instance the dispatcher derived an id for, the fingerprint of that derivation's inputs (#2832),
/// so the envelope that stores or sends the message carries it without every dispatch path passing it along.
/// </summary>
/// <remarks>
/// <para>
/// The dispatcher derives an id where it decides the message's identity and builds the envelope later, on one of many
/// paths. Each derivation records (message, id, fingerprint) here, and the two places every stored or sent envelope is
/// made (<see cref="EnvelopeSerializer"/> and the dispatcher's runtime-typed outbox serialization) read it back by the
/// payload and the envelope's id. A path that builds an envelope therefore cannot forget the fingerprint, and a test over
/// every dispatch method proves each one carries it.
/// </para>
/// <para>
/// Keyed by reference, so an entry lives exactly as long as its message instance; a retry materializes a new instance
/// and records again. A message given an id some other way (minted, preset, carried by a composite) has no entry under
/// that id, and its envelope carries no fingerprint: its store deduplicates it as before. A value-type payload is boxed
/// afresh at every call, never found, and is likewise stored without one.
/// </para>
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DerivationFingerprintTests.cs</tests>
internal static class DerivationFingerprints {
  private static readonly ConditionalWeakTable<object, Entries> _table = [];

  /// <summary>Records that <paramref name="message"/> was given <paramref name="id"/>, derived with <paramref name="fingerprint"/>.</summary>
  internal static void Record(object message, Guid id, int fingerprint) =>
    _table.GetValue(message, static _ => new Entries()).Add(id, fingerprint);

  /// <summary>The fingerprint recorded for <paramref name="message"/> under <paramref name="id"/>, or null.</summary>
  internal static int? Of(object? message, Guid id) =>
    message is not null && _table.TryGetValue(message, out var entries) ? entries.Find(id) : null;

  /// <summary>The ids one message instance was derived under; almost always one.</summary>
  private sealed class Entries {
    private readonly Lock _gate = new();
    private readonly List<(Guid Id, int Fingerprint)> _entries = new(1);

    public void Add(Guid id, int fingerprint) {
      lock (_gate) {
        if (_indexOf(id) < 0) {
          _entries.Add((id, fingerprint));
        }
      }
    }

    public int? Find(Guid id) {
      lock (_gate) {
        var index = _indexOf(id);
        return index < 0 ? null : _entries[index].Fingerprint;
      }
    }

    private int _indexOf(Guid id) {
      for (var i = 0; i < _entries.Count; i++) {
        if (_entries[i].Id == id) {
          return i;
        }
      }
      return -1;
    }
  }
}
