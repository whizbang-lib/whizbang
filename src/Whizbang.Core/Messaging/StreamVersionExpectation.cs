// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Names the stream version an append expects, for code that read the stream some way other than
/// <see cref="Perspectives.IStreamModel{TModel}"/> (#2659). A read through the stream model needs nothing: it records
/// the version it read on its own.
/// </summary>
/// <remarks>
/// The version is carried by the open unit of work (the receptor's body, and every unit it runs inside): its first event
/// on the stream names it, and the store appends the work only if the stream is still at that version, refusing it with
/// <see cref="StreamVersionConflictException"/> otherwise. The first version the open work records for a stream, read or
/// named, is the one checked.
/// </remarks>
/// <docs>fundamentals/event-store/optimistic-concurrency#naming-a-version</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DispatchOutboxCollectorStreamVersionTests.cs</tests>
public static class StreamVersionExpectation {
  /// <summary>Has the open unit of work's next append to <paramref name="streamId"/> expect <paramref name="version"/>.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="version">The version the append expects the stream to be at: 0 for a stream that must have no events.</param>
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="version"/> is negative.</exception>
  /// <exception cref="InvalidOperationException">No unit of work is open, so nothing would carry the version to the append.</exception>
  public static void Expect(Guid streamId, long version) {
    ArgumentOutOfRangeException.ThrowIfNegative(version);
    var reads = StreamReads.Current ?? throw new InvalidOperationException(
      "StreamVersionExpectation.Expect names the version an append expects on the open unit of work (a receptor's " +
      "handling), which carries it to the append; no unit of work is open here, so nothing would carry it.");
    reads.Observe(streamId, version);
  }
}
