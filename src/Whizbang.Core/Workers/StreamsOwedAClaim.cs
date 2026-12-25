// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Workers;

/// <summary>
/// The streams of one drain lane that a doorbell's claim passed over because their drain was in flight (#3314): each is
/// owed a claim once its drain ends.
/// </summary>
/// <remarks>
/// <para>
/// A claim does not re-offer a stream whose drain is in flight (#3194). The drain may have read the stream before the work
/// the doorbell announced was visible: a fenced perspective event is fetched while still unstamped, found to be nothing, and
/// its drain ends with nothing to complete, so no completion wakes the claim loop either. Without this the doorbell was
/// lost until the drain linger or the backstop poll ran a claim.
/// </para>
/// <para>
/// Race-free by construction: the drain's end and the claim that names the stream may land in either order. Both sides
/// remove the stream from the owed set, and only the side that removes it wakes the loop, so the owed claim is asked for
/// exactly once. The claim side checks the drain after recording the stream; the drain side clears its marker before it
/// reports the end, so whichever runs second sees what the first did.
/// </para>
/// </remarks>
/// <param name="isInFlight">Whether the lane's drain of a stream is in flight now.</param>
/// <param name="wake">Wakes the claim loop.</param>
internal sealed class StreamsOwedAClaim(Func<Guid, bool> isInFlight, Action wake) {
  private readonly ConcurrentDictionary<Guid, byte> _owed = new();

  /// <summary>How many streams are owed a claim now.</summary>
  internal int Count => _owed.Count;

  /// <summary>Records the streams a doorbell's claim passed over; one whose drain has already ended is answered at once.</summary>
  /// <param name="passedOver">The streams the claim was told were in flight on this lane; null when there were none.</param>
  internal void Owe(List<Guid>? passedOver) {
    if (passedOver is null) {
      return;
    }
    foreach (var streamId in passedOver) {
      _owed[streamId] = 0;
      if (!isInFlight(streamId)) {
        // The drain ended after the claim named the stream and before it was recorded here: its end found nothing owed.
        Answer(streamId);
      }
    }
  }

  /// <summary>A stream's drain has ended: wakes the claim loop when a doorbell's claim passed the stream over.</summary>
  /// <param name="streamId">The stream whose drain ended.</param>
  internal void Answer(Guid streamId) {
    if (_owed.TryRemove(streamId, out _)) {
      wake();
    }
  }
}
