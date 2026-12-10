// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>RED stub (#3007).</summary>
/// <typeparam name="T">The queued item.</typeparam>
internal sealed class FairShareDispatchQueue<T> {
  public FairShareDispatchQueue(int slots, double minimumShare, Func<T, Guid> streamOf, Func<T, bool> isRetaken) {
    _ = (slots, minimumShare, streamOf, isRetaken);
  }

  public int Reserved => throw new NotImplementedException();
  public int Running => throw new NotImplementedException();
  public int RunningRetaken => throw new NotImplementedException();
  public bool HasQueued => throw new NotImplementedException();
  public void Enqueue(T item) => throw new NotImplementedException();
  public bool TryTake(out T item) => throw new NotImplementedException();
  public void Complete(T item) => throw new NotImplementedException();
}
