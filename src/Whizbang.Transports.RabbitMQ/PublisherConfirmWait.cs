// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Transports.RabbitMQ;

/// <summary>
/// Bounds how long the publishes of one call wait for the broker to confirm them (#3369). The limit starts again at each
/// confirm, in whatever order they come, so publishes sent together share it as "the broker confirmed nothing for this
/// long", however many of them there are and however slow one of their queues is.
/// </summary>
/// <tests>tests/Whizbang.Transports.RabbitMQ.Component.Tests/RabbitMQPublisherConfirmTests.cs:PublishAsync_NoConfirmInTime_FailsAsync</tests>
/// <tests>tests/Whizbang.Transports.RabbitMQ.Component.Tests/RabbitMQPublisherConfirmTests.cs:PublishBatchAsync_EachConfirmStartsTheWaitAgainAsync</tests>
internal sealed class PublisherConfirmWait : IDisposable {
  private readonly TimeSpan _limit;
  private readonly CancellationToken _caller;
  private readonly CancellationTokenSource _silence;
  private readonly CancellationTokenSource _either;

  /// <summary>A wait for the publishes of one call; the limit starts with the first <see cref="UntilConfirmedAsync"/>.</summary>
  /// <param name="limit">The longest silence; zero or less waits without a limit.</param>
  /// <param name="timeProvider">The clock the limit is measured on.</param>
  /// <param name="caller">The publish call's own token.</param>
  internal PublisherConfirmWait(TimeSpan limit, TimeProvider timeProvider, CancellationToken caller) {
    _limit = limit > TimeSpan.Zero ? limit : Timeout.InfiniteTimeSpan;
    _caller = caller;
    _silence = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider);
    _either = CancellationTokenSource.CreateLinkedTokenSource(caller, _silence.Token);
  }

  /// <summary>The token every publish of the call is made with; it ends the ones still unconfirmed at the limit.</summary>
  internal CancellationToken Token => _either.Token;

  /// <summary>The broker confirmed one of the call's publishes, so it is not silent: the limit starts again.</summary>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Component.Tests/RabbitMQPublisherConfirmTests.cs:PublishBatchAsync_AConfirmOutOfOrder_StartsTheWaitAgainAsync</tests>
  internal void Heard() => _silence.CancelAfter(_limit);

  /// <summary>Waits for one publish to be confirmed.</summary>
  /// <exception cref="TimeoutException">The broker confirmed nothing for the whole limit.</exception>
  internal async Task UntilConfirmedAsync(Task publish) {
    _silence.CancelAfter(_limit);
    try {
      await publish;
    } catch (OperationCanceledException ex) when (!_caller.IsCancellationRequested) {
      throw new TimeoutException($"The broker did not confirm the publish within {_limit}.", ex);
    }
  }

  /// <inheritdoc />
  public void Dispose() {
    _either.Dispose();
    _silence.Dispose();
  }
}
