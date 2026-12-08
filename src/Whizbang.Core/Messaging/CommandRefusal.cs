// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The one classifier for a receptor's refusal of a command (#2653). Every dispatch path asks it whether a receptor's
/// exception is a refusal, so a refusal ends the same way wherever it is raised: the command completes, nothing is
/// retried or dead-lettered, and the refusal event tells the sender.
/// </summary>
/// <docs>fundamentals/receptors/command-refusal#one-classifier</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CommandRefusalTests.cs</tests>
internal static class CommandRefusal {
  private static readonly ConditionalWeakTable<IMessageEnvelope, CommandRefusedException> _refused = [];
  private static readonly AsyncLocal<List<OutboxMessage>?> _capture = new();

  /// <summary>
  /// The refusal outbox a dispatch step opened on this flow (<see cref="BeginCapture"/>), or null. A refusal raised while
  /// it is open writes its refusal event here instead of through the outbox, so the step commits it with its own
  /// completion: the inbox's PreInbox stage puts it on the row's completion, with no write of its own.
  /// </summary>
  internal static List<OutboxMessage>? Capture => _capture.Value;

  /// <summary>
  /// Opens a refusal outbox on this flow until the returned scope is disposed. Opened only around an inline stage, after
  /// any detached stage was started, so a detached refusal never writes into a commit already built.
  /// </summary>
  /// <returns>The scope, whose <see cref="CaptureScope.Messages"/> holds what a refusal wrote.</returns>
  internal static CaptureScope BeginCapture() {
    var previous = _capture.Value;
    var messages = new List<OutboxMessage>();
    _capture.Value = messages;
    return new CaptureScope(messages, previous);
  }

  /// <summary>An open refusal outbox; disposing it restores the one before it. The default scope captures nothing.</summary>
  internal readonly struct CaptureScope : IDisposable {
    private readonly List<OutboxMessage>? _previous;

    internal CaptureScope(List<OutboxMessage> messages, List<OutboxMessage>? previous) {
      Messages = messages;
      _previous = previous;
    }

    /// <summary>What a refusal wrote while the scope was open; null for the default scope.</summary>
    public List<OutboxMessage>? Messages { get; }

    /// <inheritdoc />
    public void Dispose() {
      if (Messages is not null) {
        _capture.Value = _previous;
      }
    }
  }

  /// <summary>
  /// The refusal in <paramref name="ex"/>: the exception itself, an inner exception, or one inside an
  /// <see cref="AggregateException"/>; null when the exception is any other failure.
  /// </summary>
  /// <param name="ex">The exception a receptor raised, possibly wrapped.</param>
  /// <returns>The refusal, or null.</returns>
  internal static CommandRefusedException? Find(Exception ex) {
    for (Exception? current = ex; current is not null; current = current.InnerException) {
      if (current is CommandRefusedException refused) {
        return refused;
      }
      if (current is AggregateException aggregate) {
        foreach (var inner in aggregate.InnerExceptions) {
          if (Find(inner) is { } found) {
            return found;
          }
        }
        return null;
      }
    }
    return null;
  }

  /// <summary>
  /// The event a refusal sends: the app's own refusal when the exception carries one, otherwise the framework's
  /// <see cref="CommandRefused"/> naming the refused command.
  /// </summary>
  /// <param name="refused">The refusal.</param>
  /// <param name="command">The refused message.</param>
  /// <param name="envelope">The refused message's envelope.</param>
  /// <returns>The refusal event.</returns>
  internal static IRefusal EventFor(CommandRefusedException refused, object command, IMessageEnvelope envelope) =>
    refused.Refusal ?? new CommandRefused {
      Code = refused.Code,
      Reason = refused.Reason,
      CommandType = TypeNameFormatter.Format(command.GetType()),
      CommandId = envelope.MessageId.Value,
    };

  /// <summary>
  /// Runs a receptor's body with the outbox writes it makes held back until it returns (#2653), so a refusal can drop
  /// them. On success, and on any failure that is not a refusal, the held writes go where the dispatcher would have put
  /// them: into the unit of work an outer step opened, or to <paramref name="releaseToOutbox"/>. On a refusal they are
  /// dropped and the refusal propagates. The one implementation behind every dispatch path that runs a receptor body.
  /// </summary>
  /// <typeparam name="TState">What the body and the release need, passed without a closure.</typeparam>
  /// <typeparam name="TResult">The body's result.</typeparam>
  /// <param name="state">The state.</param>
  /// <param name="body">The receptor body.</param>
  /// <param name="releaseToOutbox">Queues and flushes held writes when no outer unit of work is open.</param>
  /// <param name="handling">
  /// The handling the body runs in, and the watch its hold is measured on (#2782): released writes are reported against it,
  /// and the unit of work is named after its receptor, so whatever asks what the work holds, or a write made after the
  /// release (#2944), can say whose it is. Null when there is no handling to report against.
  /// </param>
  /// <returns>The body's result.</returns>
  /// <remarks>
  /// The body's collector is released when the body returns (#2944): work the body started that outlives it still
  /// carries the collector, and a write it makes later goes to the nearest unit still open around it, or through the
  /// outbox, never into the released list. What is released is a snapshot, so a racing write never changes it.
  /// </remarks>
  /// <docs>fundamentals/receptors/command-refusal#what-the-receptor-queued-is-dropped</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerRefusalTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeldWritesWarningTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeldWritesAfterReleaseTests.cs</tests>
  internal static async ValueTask<TResult> HoldingWritesAsync<TState, TResult>(
      TState state, Func<TState, ValueTask<TResult>> body, Func<TState, IReadOnlyList<OutboxMessage>, ValueTask> releaseToOutbox,
      HeldHandling? handling = null) {
    // #2659: the body's reads, joined with the handling's when one is open, so its writes name the versions it read
    using var reads = StreamReads.Begin();
    var outer = DispatchOutboxCollector.Current;
    IReadOnlyList<OutboxMessage> held;
    DispatchOutboxCollector collector;
    TResult result = default!;
    ExceptionDispatchInfo? failure = null;
    var startedAt = handling?.Watch.Start() ?? 0L;
    using (var holding = DispatchOutboxCollector.BeginCollecting(handling?.ReceptorId, handling?.MessageType)) {
      collector = holding.Collector;
      collector.ReceptorId = handling?.ReceptorId;
      try {
        result = await body(state).ConfigureAwait(false);
      } catch (Exception ex) when (Find(ex) is null) {
        // Any failure but a refusal sends what the body queued, as it did before the writes were held
        failure = ExceptionDispatchInfo.Capture(ex);
      }
      held = holding.Release();
    }
    // #2782: measured once per handling, at release; a refusal dropped the writes and never reaches here
    if (handling is { } watched) {
      watched.Watch.Released(startedAt, held.Count, collector.ReceptorId, watched.MessageType, watched.MessageId);
    }
    if (held.Count > 0) {
      // A unit around the body that ended while it ran (the body runs in work that outlived its starter) takes nothing
      var unheld = outer is null ? held : outer.HoldAll(held);
      if (unheld.Count > 0) {
        await releaseToOutbox(state, unheld).ConfigureAwait(false);
      }
    }
    failure?.Throw();
    return result;
  }

  /// <summary>Queues held writes on <paramref name="strategy"/> and flushes it, as the dispatcher's outbox seam does.</summary>
  /// <param name="strategy">The outbox strategy.</param>
  /// <param name="held">The held writes.</param>
  /// <param name="cancellationToken">Cancels the queueing and the flush.</param>
  /// <returns>A task that completes once they are queued and the flush was asked for.</returns>
  internal static async ValueTask QueueAndFlushAsync(IWorkCoordinatorStrategy strategy, IReadOnlyList<OutboxMessage> held, CancellationToken cancellationToken) {
    foreach (var message in held) {
      await strategy.QueueOutboxMessageAsync(message, cancellationToken).ConfigureAwait(false);
    }
    await strategy.FlushAsync(WorkBatchOptions.SkipInboxClaiming, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Records that a receptor refused the message <paramref name="envelope"/> carries, so the stages after the refusal,
  /// which the dispatch paths hand the same envelope, do not handle it. Held only as long as the envelope is.
  /// </summary>
  /// <param name="envelope">The refused message's envelope.</param>
  /// <param name="refused">The refusal.</param>
  internal static void MarkRefused(IMessageEnvelope envelope, CommandRefusedException refused) =>
    _refused.AddOrUpdate(envelope, refused);

  /// <summary>Whether a receptor already refused the message <paramref name="envelope"/> carries.</summary>
  /// <param name="envelope">The message's envelope.</param>
  /// <returns><see langword="true"/> when it was refused.</returns>
  internal static bool IsRefused(IMessageEnvelope envelope) => _refused.TryGetValue(envelope, out _);
}
