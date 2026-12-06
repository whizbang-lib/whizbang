// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Workers;

/// <summary>
/// Configuration options for transport-level batch message collection.
/// Controls how the transport collects messages before flushing them
/// as a batch to the inbox via <c>store_inbox_messages</c>.
/// </summary>
/// <remarks>
/// <para>
/// Three flush triggers (whichever fires first):
/// <list type="bullet">
///   <item><b>Batch size</b>: <see cref="BatchSize"/> messages accumulated → immediate flush</item>
///   <item><b>Sliding window</b>: <see cref="SlideMs"/> ms since last enqueue → flush partial batch</item>
///   <item><b>Hard max</b>: <see cref="MaxWaitMs"/> ms since first message in batch → flush regardless</item>
/// </list>
/// </para>
/// </remarks>
/// <docs>messaging/transports/transport-consumer#batch-options</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_FlushesImmediatelyWhenBatchSizeReachedAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_FlushesOnSlidingWindowTimeoutAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_FlushesOnHardMaxTimeoutAsync</tests>
public sealed class TransportBatchOptions {
  /// <summary>
  /// Maximum number of messages to collect before flushing the batch.
  /// When this many messages have been enqueued, the batch flushes immediately
  /// regardless of the sliding window or hard max timers.
  /// Default: 200
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#batch-options</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_FlushesImmediatelyWhenBatchSizeReachedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_DoesNotFlushBelowBatchSizeAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_MultipleBatchesFlushIndependentlyAsync</tests>
  public int BatchSize { get; set; } = 200;

  /// <summary>
  /// Sliding window duration in milliseconds. After each new message is enqueued,
  /// the timer resets. When the timer expires (no new messages for this duration),
  /// the batch flushes with whatever messages have accumulated.
  /// Default: 20ms
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#batch-options</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_FlushesOnSlidingWindowTimeoutAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_SlidingWindowResetsOnNewMessageAsync</tests>
  public int SlideMs { get; set; } = 20;

  /// <summary>
  /// Hard maximum wait time in milliseconds. The batch flushes after this duration
  /// regardless of whether messages are still arriving. This prevents unbounded
  /// latency during sustained high-throughput periods.
  /// Default: 1000ms (1 second)
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#batch-options</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_FlushesOnHardMaxTimeoutAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorTests.cs:Enqueue_SlidingWindowResetsOnNewMessageAsync</tests>
  public int MaxWaitMs { get; set; } = 1000;

  /// <summary>
  /// Upper bound, in milliseconds, of the delay before a failed batch is retried. A batch whose flush fails is kept and
  /// retried after <see cref="SlideMs"/>, then after twice the previous delay on each consecutive failure, never longer
  /// than this. A successful flush resets the delay. Messages that arrive while a retry is scheduled wait for it, so
  /// they neither shorten the delay nor start a flush of their own.
  /// Default: 30000ms (30 seconds)
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#failed-flushes-back-off</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorFailureTests.cs:RepeatedFailures_BackOffExponentially_UpToTheCapAsync</tests>
  public int MaxRetryDelayMs { get; set; } = 30_000;

  /// <summary>
  /// How often, in milliseconds, the same flush failure is logged. Each distinct failure (its exception type, SQLSTATE
  /// and message) is logged the first time it happens and then at most once per interval, with the number of identical
  /// failures that were not logged in between.
  /// Default: 60000ms (1 minute)
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#failed-flushes-back-off</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorFailureTests.cs:TheSameFailure_IsLoggedOncePerInterval_WithTheCountNotLoggedAsync</tests>
  public int FailureLogIntervalMs { get; set; } = 60_000;
}
