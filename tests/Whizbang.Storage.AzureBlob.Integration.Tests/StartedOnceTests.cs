// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Storage.AzureBlob.Integration.Tests;

/// <summary>
/// The Azurite container is started by whichever test needs it first. A start that fails must fail that test only: kept
/// anyway, the container that never started failed every later test with "Could not find resource 'AzuriteContainer'".
/// </summary>
/// <code-under-test>tests/Whizbang.Storage.AzureBlob.Integration.Tests/StartedOnce.cs</code-under-test>
public class StartedOnceTests {
  [Test]
  public async Task AStartThatFails_FailsThatCaller_DisposesWhatItBuilt_AndTheNextCallerStartsAnotherAsync() {
    var built = new List<Resource>();
    using var once = new StartedOnce<Resource>(
      () => {
        var resource = new Resource(failsToStart: built.Count == 0);
        built.Add(resource);
        return resource;
      },
      static (resource, _) => resource.StartAsync());

    await Assert.That(async () => await once.GetAsync(CancellationToken.None)).Throws<InvalidOperationException>()
      .Because("the caller whose start failed sees why");
    var next = await once.GetAsync(CancellationToken.None);

    await Assert.That(next.Started).IsTrue().Because("a resource that never started is not handed to the next caller");
    await Assert.That(built).Count().IsEqualTo(2);
    await Assert.That(built[0].Disposed).IsTrue().Because("the one that failed to start is not left behind");
    await Assert.That(next.Disposed).IsFalse();
  }

  [Test]
  public async Task AStartedResource_IsHandedToEveryLaterCallerAsync() {
    var builds = 0;
    using var once = new StartedOnce<Resource>(
      () => {
        builds++;
        return new Resource(failsToStart: false);
      },
      static (resource, _) => resource.StartAsync());

    var first = await once.GetAsync(CancellationToken.None);
    var second = await once.GetAsync(CancellationToken.None);

    await Assert.That(second).IsSameReferenceAs(first);
    await Assert.That(builds).IsEqualTo(1);
  }

  private sealed class Resource(bool failsToStart) : IAsyncDisposable {
    public bool Started { get; private set; }

    public bool Disposed { get; private set; }

    public Task StartAsync() {
      if (failsToStart) {
        throw new InvalidOperationException("The container could not be started.");
      }
      Started = true;
      return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() {
      Disposed = true;
      return ValueTask.CompletedTask;
    }
  }
}
