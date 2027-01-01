// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using Whizbang.Core.Addressing;

namespace Whizbang.Core.Serialization;

/// <summary>
/// Whether a renamed member is also written under the names it had (#3375). A service not deployed since the rename reads the
/// old name, and would take the message for one without the value. Both names hold the same value, so either reader is right.
/// </summary>
/// <remarks>
/// Only while a message's payload is written to be sent or stored as an event, which is where a reader can be older than the
/// writer. The same types are written elsewhere too: into a read model's document, which has no old readers, and into an
/// answer to a client, where a field hidden by its name must not show under another.
/// </remarks>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/FormerMemberNameWriteTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class FormerNameWriting {
  [ThreadStatic]
  private static int _payloads;

  private static readonly AsyncLocal<bool?> _forTest = new();

  // One for each host of the process. What one of them sends can't be told from the others' here, so all have to agree.
  private static WeakReference<ConsumerDirectory>[] _directories = [];
  private static readonly Lock _gate = new();

  /// <summary>Generated code's answer for a former name: whether it is written now. Null is left out, as under the member's own name.</summary>
  /// <param name="_">The object being written.</param>
  /// <param name="value">The member's value.</param>
  public static bool IsWritten(object _, object? value) => _payloads > 0 && value is not null;

  /// <summary>Whether any service may still read a former name. Not known to be otherwise, it may.</summary>
  internal static bool IsNeeded => _forTest.Value ?? IsNeededBy([.. _alive()]);

  /// <summary>Whether a service known to one of these, or to none yet, may be behind.</summary>
  /// <param name="directories">The directory of each host in the process.</param>
  internal static bool IsNeededBy(IReadOnlyCollection<ConsumerDirectory> directories) =>
    directories.Count == 0 || directories.Any(static directory => directory.MayAReaderBeBehind);

  /// <summary>
  /// Writes former names until disposed, on this thread, which is the one a payload is written on. A process without a renamed
  /// member, or whose readers have all caught up, gets <paramref name="inner"/> back.
  /// </summary>
  /// <param name="inner">The scope the payload is written in, disposed with this one.</param>
  internal static IDisposable WithPayload(IDisposable inner) => FormerMemberNames.IsAny && IsNeeded ? new Payload(inner) : inner;

  /// <summary>
  /// <see cref="WithPayload"/> for a writer that resolves no keys: one that writes an envelope whole, whatever its payload is.
  /// </summary>
  /// <returns>Dispose it right after the serializer call, with no await in between.</returns>
  public static IDisposable ForPayload() => WithPayload(DataProtection.NoScope.Instance);

  /// <summary>Lets a host's directory say when every service it sends to has caught up.</summary>
  internal static void Follow(ConsumerDirectory directory) {
    lock (_gate) {
      Volatile.Write(ref _directories, [.. _directories.Where(static d => d.TryGetTarget(out _)), new(directory)]);
    }
  }

  /// <summary>Decides for what this test does, and no other: two hosts can share a process, and tests run side by side.</summary>
  internal static IDisposable DecideForTesting(bool isNeeded) {
    var before = _forTest.Value;
    _forTest.Value = isNeeded;
    return new Decision(before);
  }

  private static IEnumerable<ConsumerDirectory> _alive() =>
    Volatile.Read(ref _directories).Select(static d => d.TryGetTarget(out var directory) ? directory : null).OfType<ConsumerDirectory>();

  private sealed class Payload : IDisposable {
    private readonly IDisposable _inner;

    public Payload(IDisposable inner) {
      _inner = inner;
      _count(1);
    }

    public void Dispose() {
      _count(-1);
      _inner.Dispose();
    }

    private static void _count(int by) => _payloads += by;
  }

  private sealed class Decision(bool? before) : IDisposable {
    public void Dispose() => _forTest.Value = before;
  }
}
