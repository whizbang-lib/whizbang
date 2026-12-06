// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A batch whose flush fails (#2871): the failure is logged with what failed, rate-limited per distinct error, counted,
/// and the kept batch is retried with a bounded exponential backoff instead of every sliding window.
/// </summary>
/// <remarks>
/// Seen in a consumer's CI: an in-process transport subscription whose handler stored each message in the inbox failed
/// on one message and retried the same batch every 20 ms sliding window, about 40 times a second for the rest of the run
/// (60,000 failed stores per host), and nothing said why: the collector caught the failure and dropped it.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/TransportBatchCollector.cs</code-under-test>
[Category("Workers")]
public class TransportBatchCollectorFailureTests {

  private const int SLIDE_MS = 20;
  private const int FAR_AWAY_MS = 600_000;
  private static readonly TimeSpan _slide = TimeSpan.FromMilliseconds(SLIDE_MS);

  private static TransportBatchOptions _options(int batchSize = 1, int maxRetryDelayMs = 30_000, int failureLogIntervalMs = 60_000) =>
    new() {
      BatchSize = batchSize,
      SlideMs = SLIDE_MS,
      MaxWaitMs = FAR_AWAY_MS,
      MaxRetryDelayMs = maxRetryDelayMs,
      FailureLogIntervalMs = failureLogIntervalMs,
    };

  [Test]
  [Timeout(30000)]
  public async Task FailedFlush_LogsTheErrorTypeSqlStateMessageAndBatchSizeAsync(CancellationToken cancellationToken) {
    var logger = new RecordingLogger();
    var clock = new ArmingClock();
    var root = new TransportBatchFlushTestException("null value in column \"partition_number\" violates not-null constraint", "23502");
    var thrown = new InvalidOperationException("An error occurred while executing the command.", root);
    var collector = new TransportBatchCollector<int>(
      _options(batchSize: 3), _ => Task.FromException(thrown), clock, logger, metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);

    collector.Enqueue(1);
    collector.Enqueue(2);
    collector.Enqueue(3);

    var entry = await logger.NextAsync(cancellationToken);
    await Assert.That(entry.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(entry.Exception).IsSameReferenceAs(thrown)
      .Because("the whole exception, inner ones included, reaches the log so its text is never lost");
    await Assert.That(entry.Message).Contains(nameof(TransportBatchFlushTestException))
      .Because("the root failure's type names what failed, not the wrapper's");
    await Assert.That(entry.Message).Contains("23502");
    await Assert.That(entry.Message).Contains("violates not-null constraint");
    await Assert.That(entry.Message).Contains("3 message(s)");
  }

  [Test]
  [Timeout(30000)]
  public async Task FailedFlush_WithoutASqlState_LogsTheInnermostFailureAsync(CancellationToken cancellationToken) {
    var logger = new RecordingLogger();
    var clock = new ArmingClock();
    var thrown = new InvalidOperationException("wrapper", new TimeoutException("the store did not answer"));
    var collector = new TransportBatchCollector<int>(
      _options(), _ => Task.FromException(thrown), clock, logger, metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);

    collector.Enqueue(1);

    var entry = await logger.NextAsync(cancellationToken);
    await Assert.That(entry.Message).Contains(nameof(TimeoutException));
    await Assert.That(entry.Message).Contains("the store did not answer");
    await Assert.That(entry.Message).Contains("SQLSTATE none");
  }

  [Test]
  [Timeout(30000)]
  public async Task TheSameFailure_IsLoggedOncePerInterval_WithTheCountNotLoggedAsync(CancellationToken cancellationToken) {
    var logger = new RecordingLogger();
    var clock = new ArmingClock();
    var collector = new TransportBatchCollector<int>(
      _options(failureLogIntervalMs: 1_000),
      _ => Task.FromException(new TransportBatchFlushTestException("duplicate key", "23505")),
      clock, logger, metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);

    collector.Enqueue(1);
    // Failure 1 at 0 ms is logged; failures 2 to 6 (at 20, 60, 140, 300 and 620 ms) are inside the interval.
    foreach (var delay in new[] { 20, 40, 80, 160, 320 }) {
      var due = TimeSpan.FromMilliseconds(delay);
      await clock.WaitForArmedAsync(due, cancellationToken);
      clock.Advance(due);
    }
    // The retry after failure 6 is armed only after failure 6 was reported, so the log is settled here.
    await clock.WaitForArmedAsync(TimeSpan.FromMilliseconds(640), cancellationToken);
    await Assert.That(logger.Count).IsEqualTo(1)
      .Because("an identical failure inside the interval is counted, not logged again");

    // Failure 7 at 1260 ms is past the interval: logged again, naming the five that were not.
    clock.Advance(TimeSpan.FromMilliseconds(640));
    _ = await logger.NextAsync(cancellationToken);
    var second = await logger.NextAsync(cancellationToken);
    await Assert.That(second.Message).Contains("5 identical failure(s)");
  }

  [Test]
  [Timeout(30000)]
  public async Task DistinctFailures_AreEachLoggedAsync(CancellationToken cancellationToken) {
    var logger = new RecordingLogger();
    var clock = new ArmingClock();
    var attempts = 0;
    var collector = new TransportBatchCollector<int>(
      _options(),
      _ => Task.FromException(Interlocked.Increment(ref attempts) == 1
        ? new TransportBatchFlushTestException("duplicate key", "23505")
        : new TransportBatchFlushTestException("deadlock detected", "40P01")),
      clock, logger, metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);

    collector.Enqueue(1);
    await clock.WaitForArmedAsync(_slide, cancellationToken);
    clock.Advance(_slide);

    var first = await logger.NextAsync(cancellationToken);
    var second = await logger.NextAsync(cancellationToken);
    await Assert.That(first.Message).Contains("23505");
    await Assert.That(second.Message).Contains("40P01")
      .Because("a different error is a different fact and is logged the first time it happens");
  }

  [Test]
  [Timeout(30000)]
  public async Task RepeatedFailures_BackOffExponentially_UpToTheCapAsync(CancellationToken cancellationToken) {
    var clock = new ArmingClock();
    var attempts = 0;
    var collector = new TransportBatchCollector<int>(
      _options(maxRetryDelayMs: 100),
      _ => {
        Interlocked.Increment(ref attempts);
        return Task.FromException(new TransportBatchFlushTestException("duplicate key", "23505"));
      },
      clock, new RecordingLogger(), metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);

    collector.Enqueue(1);

    // Each retry is armed only by the failure before it, so reaching the next expected delay proves the one before.
    foreach (var delay in new[] { 20, 40, 80, 100, 100 }) {
      var due = TimeSpan.FromMilliseconds(delay);
      await clock.WaitForArmedAsync(due, cancellationToken);
      clock.Advance(due);
    }
    await clock.WaitForArmedAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
    await Assert.That(Volatile.Read(ref attempts)).IsEqualTo(6)
      .Because("the first attempt and five retries, each after twice the previous delay, never past the cap");
  }

  [Test]
  [Timeout(30000)]
  public async Task ASuccessfulFlush_ResetsTheBackoffAsync(CancellationToken cancellationToken) {
    var clock = new ArmingClock();
    var attempts = 0;
    var delivered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var collector = new TransportBatchCollector<int>(
      _options(),
      batch => Interlocked.Increment(ref attempts) is 1 or 2 or 4
        ? Task.FromException(new TransportBatchFlushTestException("duplicate key", "23505"))
        : Task.CompletedTask,
      clock, new RecordingLogger(), metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);
    collector.OnBatchFlushed += count => delivered.TrySetResult(count);

    collector.Enqueue(1);
    await clock.WaitForArmedAsync(_slide, cancellationToken);
    clock.Advance(_slide);
    await clock.WaitForArmedAsync(TimeSpan.FromMilliseconds(40), cancellationToken);
    clock.Advance(TimeSpan.FromMilliseconds(40));
    await delivered.Task.WaitAsync(cancellationToken);

    // The next failure starts again from the sliding window rather than from where the backoff had reached.
    collector.Enqueue(2);
    await clock.WaitForArmedAsync(_slide, cancellationToken);
    await Assert.That(Volatile.Read(ref attempts)).IsEqualTo(4);
  }

  [Test]
  [Timeout(30000)]
  public async Task AnArrivalDuringTheBackoff_NeitherShortensTheRetryNorFlushesOnItsOwnAsync(CancellationToken cancellationToken) {
    var clock = new ArmingClock();
    var attempts = 0;
    var delivered = new List<int>();
    var flushed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var collector = new TransportBatchCollector<int>(
      _options(batchSize: 10),
      batch => {
        if (Interlocked.Increment(ref attempts) == 1) {
          return Task.FromException(new TransportBatchFlushTestException("duplicate key", "23505"));
        }
        lock (delivered) { delivered.AddRange(batch); }
        return Task.CompletedTask;
      },
      clock, new RecordingLogger(), metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);
    collector.OnBatchFlushed += count => flushed.TrySetResult(count);

    collector.Enqueue(1);
    _ = clock.DrainArmed();  // the hard max and the sliding window this arrival armed
    clock.Advance(_slide);  // the sliding window closes; the flush fails and the retry is armed
    await clock.WaitForArmedAsync(_slide, cancellationToken);

    collector.Enqueue(2);
    await Assert.That(clock.DrainArmed()).IsEmpty()
      .Because("an arrival while a retry is scheduled waits for it instead of re-arming the sliding window");

    clock.Advance(_slide);
    await Assert.That(await flushed.Task.WaitAsync(cancellationToken)).IsEqualTo(2);
    List<int> observed;
    lock (delivered) { observed = [.. delivered]; }
    await Assert.That(observed).IsEquivalentTo([1, 2])
      .Because("the retry delivers the kept batch and what arrived behind it, in order");
  }

  [Test]
  [Timeout(30000)]
  public async Task ArrivalsWhileTheRetryRuns_AreFlushedAfterItSucceedsAsync(CancellationToken cancellationToken) {
    var clock = new ArmingClock();
    var attempts = 0;
    var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var batches = Channel.CreateUnbounded<int[]>();
    var collector = new TransportBatchCollector<int>(
      _options(),
      async batch => {
        switch (Interlocked.Increment(ref attempts)) {
          case 1:
            throw new TransportBatchFlushTestException("duplicate key", "23505");
          case 2:
            retryStarted.TrySetResult();
            await releaseRetry.Task;
            break;
        }
        batches.Writer.TryWrite([.. batch]);
      },
      clock, new RecordingLogger(), metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);

    collector.Enqueue(1);
    await clock.WaitForArmedAsync(_slide, cancellationToken);
    clock.Advance(_slide);
    await retryStarted.Task.WaitAsync(cancellationToken);

    collector.Enqueue(2);  // the retry is still running, so this waits behind it
    releaseRetry.TrySetResult();
    await Assert.That(await batches.Reader.ReadAsync(cancellationToken)).IsEquivalentTo([1]);

    // The retry succeeded with an arrival behind it: the sliding window is armed for that arrival.
    await clock.WaitForArmedAsync(_slide, cancellationToken);
    clock.Advance(_slide);
    await Assert.That(await batches.Reader.ReadAsync(cancellationToken)).IsEquivalentTo([2]);
  }

  [Test]
  public async Task AFailureAtDispose_GoesToTheDisposer_AndIsNotLoggedAsARetryAsync() {
    var logger = new RecordingLogger();
    var collector = new TransportBatchCollector<int>(
      _options(batchSize: 10), _ => Task.FromException(new TransportBatchFlushTestException("duplicate key", "23505")),
      new ArmingClock(), logger, metrics: null);

    collector.Enqueue(1);

    await Assert.That(async () => await collector.DisposeAsync()).Throws<TransportBatchFlushTestException>();
    await Assert.That(logger.Count).IsEqualTo(0)
      .Because("with the timers gone nothing is retried, and the disposer, not a retry log line, owns the failure");
  }

  [Test]
  [Timeout(30000)]
  public async Task FailedFlush_IsCountedByErrorTypeAsync(CancellationToken cancellationToken) {
    var metrics = new TransportMetrics(new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    var clock = new ArmingClock();
    var collector = new TransportBatchCollector<int>(
      _options(), _ => Task.FromException(new TransportBatchFlushTestException("duplicate key", "23505")),
      clock, logger: null, metrics);
    await using var disposal = new DisposingFailingCollector(collector);

    collector.Enqueue(1);
    await clock.WaitForArmedAsync(_slide, cancellationToken);

    await Assert.That(metrics.InboxBatchFlushFailures.Total).IsEqualTo(1L);
  }

  [Test]
  [Timeout(30000)]
  public async Task ManyDistinctFailures_KeepABoundedRecordAsync(CancellationToken cancellationToken) {
    var clock = new ArmingClock();
    var attempts = 0;
    var collector = new TransportBatchCollector<int>(
      _options(maxRetryDelayMs: SLIDE_MS),
      _ => Task.FromException(new TransportBatchFlushTestException($"failure {Interlocked.Increment(ref attempts)}", "XX000")),
      clock, new RecordingLogger(), metrics: null);
    await using var disposal = new DisposingFailingCollector(collector);

    collector.Enqueue(1);
    for (var i = 0; i < 40; i++) {
      await clock.WaitForArmedAsync(_slide, cancellationToken);
      clock.Advance(_slide);
    }
    await clock.WaitForArmedAsync(_slide, cancellationToken);

    await Assert.That(collector.DistinctFailuresTracked).IsGreaterThan(0);
    await Assert.That(collector.DistinctFailuresTracked).IsLessThanOrEqualTo(32)
      .Because("a failure whose text changes every attempt must not grow the rate limiter without bound");
  }

  [Test]
  [Timeout(30000)]
  public async Task InProcessTransport_HandlerThatKeepsFailing_IsLoggedAndBacksOffAsync(CancellationToken cancellationToken) {
    var clock = new ArmingClock();
    var logger = new RecordingLogger<InProcessTransport>();
    var transport = new InProcessTransport(clock, logger, metrics: null);
    var attempts = 0;
    var subscription = await transport.SubscribeBatchAsync(
      (_, _) => {
        Interlocked.Increment(ref attempts);
        throw new TransportBatchFlushTestException("the inbox store refused the message", "P0001");
      },
      new TransportDestination("inbox"),
      new TransportBatchOptions { BatchSize = 1, SlideMs = SLIDE_MS, MaxWaitMs = FAR_AWAY_MS },
      cancellationToken);

    await transport.PublishAsync(
      new MessageEnvelope<string> {
        MessageId = MessageId.New(),
        Payload = "payload",
        Hops = [
          new MessageHop {
            Type = HopType.Current,
            Timestamp = DateTimeOffset.UtcNow,
            ServiceInstance = ServiceInstanceInfo.Unknown
          }
        ],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
      },
      new TransportDestination("inbox"),
      "System.String",
      cancellationToken: cancellationToken);

    var entry = await logger.NextAsync(cancellationToken);
    await Assert.That(entry.Message).Contains("the inbox store refused the message");
    await Assert.That(entry.Message).Contains("P0001");
    await clock.WaitForArmedAsync(_slide, cancellationToken);
    clock.Advance(_slide);
    await clock.WaitForArmedAsync(TimeSpan.FromMilliseconds(40), cancellationToken);
    await Assert.That(Volatile.Read(ref attempts)).IsEqualTo(2)
      .Because("the second failure waits twice as long, instead of retrying every sliding window");

    // Unsubscribing flushes the still-failing batch once more, and that failure goes to the caller.
    await Assert.That(subscription.Dispose).Throws<TransportBatchFlushTestException>();
  }

  /// <summary>
  /// Disposes a collector whose batch is still failing at the end of a test. Its final flush hands the failure to the
  /// disposer by design (see <c>AFailureAtDispose_GoesToTheDisposer_AndIsNotLoggedAsARetryAsync</c>), which here is
  /// the expected end state, not a test failure.
  /// </summary>
  private sealed class DisposingFailingCollector(TransportBatchCollector<int> collector) : IAsyncDisposable {
    public async ValueTask DisposeAsync() {
      try {
        await collector.DisposeAsync();
      } catch (TransportBatchFlushTestException) {
        // The batch the test left failing.
      } catch (InvalidOperationException) {
        // The wrapped failure the logging tests throw.
      }
    }
  }

  internal readonly record struct LogEntry(LogLevel Level, string Message, Exception? Exception);

  /// <summary>Records every entry and hands them out in order, so a test waits on the log line itself.</summary>
  private class RecordingLogger : ILogger {
    private readonly Channel<LogEntry> _entries = Channel.CreateUnbounded<LogEntry>();
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public Task<LogEntry> NextAsync(CancellationToken cancellationToken) =>
      _entries.Reader.ReadAsync(cancellationToken).AsTask();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      Interlocked.Increment(ref _count);
      _entries.Writer.TryWrite(new LogEntry(logLevel, formatter(state, exception), exception));
    }
  }

  private sealed class RecordingLogger<TCategory> : RecordingLogger, ILogger<TCategory>;
}

/// <summary>An exception that carries a SQLSTATE the way the PostgreSQL provider publishes it, in <see cref="Exception.Data"/>.</summary>
public sealed class TransportBatchFlushTestException : Exception {
  public TransportBatchFlushTestException() { }

  public TransportBatchFlushTestException(string message) : base(message) { }

  public TransportBatchFlushTestException(string message, Exception innerException) : base(message, innerException) { }

  public TransportBatchFlushTestException(string message, string sqlState) : base(message) {
    Data["SqlState"] = sqlState;
  }
}
