// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// A resource every test of a process shares (#3275): started once, on first use, and never again. A start that
/// failed surfaces once, with its cause, and every later test fails at once naming that earlier failure, instead of
/// each test paying for a start of its own or failing on a resource that was never started ("Could not find resource
/// 'AzuriteContainer'", seen in 23 tests of one run).
/// </summary>
public class SharedTestResourceTests {
  private sealed class Resource : IAsyncDisposable {
    public int Disposals { get; private set; }

    public ValueTask DisposeAsync() {
      Disposals++;
      return ValueTask.CompletedTask;
    }
  }

  [Test]
  public async Task GetAsync_StartsTheResourceOnce_AndHandsEveryCallerTheSameOneAsync() {
    var starts = 0;
    var resource = new Resource();
    await using var shared = new SharedTestResource<Resource>("emulator", _ => {
      starts++;
      return Task.FromResult(resource);
    });

    var first = await shared.GetAsync();
    var second = await shared.GetAsync();

    await Assert.That(first).IsSameReferenceAs(resource);
    await Assert.That(second).IsSameReferenceAs(resource);
    await Assert.That(starts).IsEqualTo(1);
  }

  [Test]
  public async Task Construction_StartsNothingAsync() {
    var starts = 0;
    await using var shared = new SharedTestResource<Resource>("emulator", _ => {
      starts++;
      return Task.FromResult(new Resource());
    });

    await Assert.That(starts).IsEqualTo(0)
      .Because("a test framework builds its data sources during discovery, which has a deadline of its own");
  }

  [Test]
  public async Task AFailedStart_SurfacesItsCauseToTheFirstCaller_AndIsNotStartedAgainAsync() {
    var starts = 0;
    var cause = new TimeoutException("the container did not start within 00:05:00");
    await using var shared = new SharedTestResource<Resource>("Azurite", _ => {
      starts++;
      return Task.FromException<Resource>(cause);
    });

    var first = await Assert.ThrowsAsync<TimeoutException>(async () => await shared.GetAsync());
    var later = await Assert.ThrowsAsync<InvalidOperationException>(async () => await shared.GetAsync());

    await Assert.That(first).IsSameReferenceAs(cause);
    await Assert.That(later!.InnerException).IsSameReferenceAs(cause);
    await Assert.That(later.Message).Contains("Azurite").And.Contains("earlier").And.Contains(cause.Message);
    await Assert.That(starts).IsEqualTo(1);
  }

  [Test]
  public async Task ACallerThatStopsWaiting_DoesNotCancelTheStartOthersWaitOnAsync() {
    var release = new TaskCompletionSource<Resource>(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken startToken = default;
    var resource = new Resource();
    await using var shared = new SharedTestResource<Resource>("emulator", token => {
      startToken = token;
      return release.Task;
    });
    using var impatient = new CancellationTokenSource();
    var waiting = shared.GetAsync(impatient.Token);

    await impatient.CancelAsync();
    await Assert.ThrowsAsync<TaskCanceledException>(async () => await waiting);
    release.SetResult(resource);

    await Assert.That(await shared.GetAsync()).IsSameReferenceAs(resource);
    await Assert.That(startToken.CanBeCanceled).IsFalse()
      .Because("the start has a deadline of its own; no one caller's test may cancel it for the rest");
  }

  [Test]
  public async Task DisposeAsync_DisposesAStartedResourceOnce_AndANeverStartedOneNotAtAllAsync() {
    var resource = new Resource();
    var shared = new SharedTestResource<Resource>("emulator", _ => Task.FromResult(resource));
    _ = await shared.GetAsync();

    await shared.DisposeAsync();
    await shared.DisposeAsync();

    await Assert.That(resource.Disposals).IsEqualTo(1);

    var neverStarted = new SharedTestResource<Resource>("emulator", _ => Task.FromResult(new Resource()));
    await neverStarted.DisposeAsync();
  }

  [Test]
  public async Task DisposeAsync_AfterAFailedStart_HasNothingToDisposeAsync() {
    var shared = new SharedTestResource<Resource>("emulator", _ => Task.FromException<Resource>(new InvalidOperationException("no")));
    _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => await shared.GetAsync());

    await shared.DisposeAsync();
  }

  [Test]
  public async Task ProcessExit_DisposesTheResource_SinceNoReaperRemovesItAsync() {
    var resource = new Resource();
    var shared = new SharedTestResource<Resource>("emulator", _ => Task.FromResult(resource));
    _ = await shared.GetAsync();

    shared.OnProcessExit(null, EventArgs.Empty);

    await Assert.That(resource.Disposals).IsEqualTo(1);
  }
}
