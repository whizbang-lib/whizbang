namespace TimeoutRunner;

// The shape of the hang behind #2733: a test that waits on something nothing ever completes, and a keyed test queued
// behind it that never started. Neither sets a [Timeout]; only the default can end the first.
public class Lane {
  [Test]
  [NotInParallel("lane", Order = 1)]
  public async Task NeverCompletesAsync() {
    await new TaskCompletionSource().Task;
  }

  [Test]
  [NotInParallel("lane", Order = 2)]
  public async Task QueuedBehindTheHangAsync() {
    await Task.CompletedTask;
  }
}
