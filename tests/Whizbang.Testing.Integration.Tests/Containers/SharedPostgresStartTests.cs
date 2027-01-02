// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// The shared PostgreSQL container is ready for every caller as soon as the server answers, whatever is left to tidy on it.
/// </summary>
/// <remarks>Each test says what starting and tidying do, so none starts a container.</remarks>
/// <code-under-test>src/Whizbang.Testing/Containers/SharedPostgresContainer.cs</code-under-test>
[Category("Integration")]
public class SharedPostgresStartTests {
  /// <summary>
  /// Dropping the databases earlier runs abandoned took longer than a caller waits for the container, and every test that
  /// had asked for it meanwhile failed at once.
  /// </summary>
  [Test]
  public async Task Start_TheSweepNeverEnds_HoldsUpNeitherTheFirstCallerNorTheNextAsync() {
    using var gate = new SemaphoreSlim(1, 1);
    var neverEnds = new TaskCompletionSource();
    var ready = false;
    var starts = 0;
    var sweeps = 0;

    Task startAsync(CancellationToken _) {
      starts++;
      ready = true;
      return Task.CompletedTask;
    }
    Task sweepAsync(CancellationToken _) {
      sweeps++;
      return neverEnds.Task;
    }

    // Every step but the sweep has ended when it is called, so a caller that is not held up has ended too.
    var first = SharedPostgresContainer.StartOnceAsync(gate, () => ready, startAsync, sweepAsync, CancellationToken.None);
    var next = SharedPostgresContainer.StartOnceAsync(gate, () => ready, startAsync, sweepAsync, CancellationToken.None);
    var ended = (First: first.IsCompletedSuccessfully, Next: next.IsCompletedSuccessfully);
    neverEnds.SetResult();
    await Task.WhenAll(first, next);

    await Assert.That(ended).IsEqualTo((true, true));
    await Assert.That(starts).IsEqualTo(1);
    await Assert.That(sweeps).IsEqualTo(1);
  }

  /// <summary>
  /// PostgreSQL keeps its statistics and its parallel queries' memory in /dev/shm, which Docker limits to 64 MB. A container
  /// kept for weeks filled it, and a query then failed with "could not resize shared memory segment".
  /// </summary>
  [Test]
  public async Task RunArguments_GiveTheServerMoreSharedMemoryThanDockerDoesAsync() =>
    await Assert.That(SharedPostgresContainer.RunArguments()).Contains(" --shm-size 1g ");
}
