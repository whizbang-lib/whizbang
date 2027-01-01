// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Operations;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Core.Component.Tests.Operations;

/// <summary>
/// The background rebuild worker's loop (#2724), over a ledger that needs no database: a failed pass is reported and the
/// next one runs, a stopped run permit ends the loop before the ledger is touched (#2045), and a retention that would keep
/// nothing stops the worker at start. Waits are on the worker's own pass signal.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#claimed-by-lease</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/RebuildBackgroundQueue.cs</code-under-test>
[Category("Component")]
public class RebuildBackgroundWorkerLoopTests {
  private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(30);

  [Test]
  public async Task AFailedPass_IsReported_AndTheNextPassStillRunsAsync() {
    var store = new FailingOnceStore();
    var queue = new RebuildBackgroundQueue(store);
    var log = new CapturingLogger();
    var worker = new RebuildBackgroundWorker(queue, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      log, Options.Create(new OperationLedgerOptions()), null, null);
    var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var passes = 0;
    worker.OnPassCompleted += _ => {
      if (Interlocked.Increment(ref passes) == 2) {
        secondPass.TrySetResult();
      }
    };

    await worker.StartAsync(CancellationToken.None);
    try {
      queue.Wake();
      await secondPass.Task.WaitAsync(_deadline);
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(log.Messages.Any(m => m.Contains("background rebuild pass failed"))).IsTrue();
    await Assert.That(store.Settles).IsGreaterThanOrEqualTo(2);
  }

  [Test]
  public async Task AStoppedRunPermit_EndsTheLoop_WithoutTouchingTheLedgerAsync() {
    // #2045: a stop is final. The loop ends on the stopped permit, with the host's stopping token still uncanceled.
    var store = new FailingOnceStore();
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Stopped, CancellationToken.None);
    var worker = new RebuildBackgroundWorker(new RebuildBackgroundQueue(store),
      new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      NullLogger<RebuildBackgroundWorker>.Instance, Options.Create(new OperationLedgerOptions()), null, permit);

    await worker.StartAsync(CancellationToken.None);
    try {
      await worker.ExecuteTask!.WaitAsync(_deadline);
      await Assert.That(worker.ExecuteTask.Status).IsEqualTo(TaskStatus.RanToCompletion);
      await Assert.That(worker.RunPermit).IsSameReferenceAs(permit);
      await Assert.That(worker.DbMechanism).IsSameReferenceAs(DbMechanism.Rebuild)
        .Because("the worker's statements, the rebuilds it runs included, are attributed to the rebuild mechanism");
      await Assert.That(store.Settles).IsEqualTo(0);
      await Assert.That(store.Claims).IsEqualTo(0);
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  public async Task AnInvalidRetention_StopsTheWorkerAtStartAsync() {
    var worker = new RebuildBackgroundWorker(new RebuildBackgroundQueue(new FailingOnceStore()),
      new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      NullLogger<RebuildBackgroundWorker>.Instance,
      Options.Create(new OperationLedgerOptions { FinishedRetention = TimeSpan.Zero }), null, null);

    await worker.StartAsync(CancellationToken.None);
    await Assert.That(async () => await worker.ExecuteTask!.WaitAsync(_deadline)).Throws<InvalidOperationException>();
  }

  /// <summary>A ledger whose first settle throws, so the first pass fails.</summary>
  private sealed class FailingOnceStore : IOperationLedgerStore {
    private int _settles;
    private int _claims;

    public int Settles => Volatile.Read(ref _settles);

    public int Claims => Volatile.Read(ref _claims);

    public Task<int> SettleRunsAsync(CancellationToken cancellationToken) =>
      Interlocked.Increment(ref _settles) == 1
        // Canceled for its own reasons, not by a stop: a failed pass like any other
        ? throw new OperationCanceledException("the statement was canceled")
        : Task.FromResult(0);

    public Task<bool> RequestAsync(OperationRequest request, OperationStart start, CancellationToken cancellationToken) => Task.FromResult(true);
    public Task<ClaimedOperation?> ClaimAsync(int maxAttempts, CancellationToken cancellationToken) {
      Interlocked.Increment(ref _claims);
      return Task.FromResult<ClaimedOperation?>(null);
    }
    public Task<bool> FinishAsync(Guid operationId, OperationState state, OperationOutcome? outcome, string? reason, TimeSpan? retryAfter,
      CancellationToken cancellationToken) => Task.FromResult(true);
    public Task<bool> ReleaseAsync(Guid operationId, CancellationToken cancellationToken) => Task.FromResult(true);
    public Task<int> ReapAsync(TimeSpan retention, int limit, CancellationToken cancellationToken) => Task.FromResult(0);
  }

  private sealed class CapturingLogger : ILogger<RebuildBackgroundWorker> {
    private readonly List<string> _messages = [];

    public IReadOnlyList<string> Messages {
      get {
        lock (_messages) {
          return [.. _messages];
        }
      }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_messages) {
        _messages.Add(formatter(state, exception));
      }
    }
  }
}
